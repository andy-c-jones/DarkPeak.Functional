using System.Net;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// Listing through the real SDK against a fake service: paging, the base prefix, folder markers, keys the syntax
/// cannot represent, and a service failure part way.
/// </summary>
public class AzureBlobListShould
{
    private static void SeedMany(FakeBlobService service, string prefix, int count)
    {
        for (var i = 0; i < count; i++)
        {
            service.Seed($"{prefix}{i:D3}", [1]);
        }
    }

    [Test]
    public async Task Page_with_the_configured_size_and_hide_the_paging()
    {
        var service = new FakeBlobService();
        SeedMany(service, "many/", 8);
        var store = Fake.Store(service, o => o.ListPageSize = 3);

        var listed = await Expect.Listed(store, Fake.Prefix("many"));

        await Assert.That(Expect.Keys(listed).Length).IsEqualTo(8);
        var requests = service.Requests.Where(r => r.Operation == "ListBlobs").ToList();
        await Assert.That(requests.Count).IsEqualTo(3);
        await Assert.That(requests.All(r => r.Query["maxresults"] == "3")).IsTrue();
        await Assert.That(requests.Skip(1).All(r => !string.IsNullOrEmpty(r.Query["marker"]))).IsTrue();
    }

    [Test]
    public async Task Leave_the_page_size_to_the_service_by_default()
    {
        var service = new FakeBlobService();
        SeedMany(service, "many/", 4);
        var store = Fake.Store(service);

        await Expect.Listed(store, StoragePrefix.Root);

        await Assert.That(service.Requests.Single().Query.ContainsKey("maxresults")).IsFalse();
    }

    [Test]
    public async Task Ask_for_current_blobs_only()
    {
        var service = new FakeBlobService();
        service.Seed("a/one", [1]);
        var store = Fake.Store(service);

        await Expect.Listed(store, StoragePrefix.Root);

        var include = service.Requests.Single().Query.GetValueOrDefault("include") ?? string.Empty;
        await Assert.That(include).DoesNotContain("snapshots");
        await Assert.That(include).DoesNotContain("versions");
        await Assert.That(include).DoesNotContain("deleted");
    }

    [Test]
    public async Task Send_a_whole_segment_prefix_under_the_base_prefix_and_return_keys_without_it()
    {
        var service = new FakeBlobService();
        service.Seed("tenant-1/reports/a", [1]);
        service.Seed("tenant-1/reports-old/b", [1]);
        service.Seed("tenant-2/reports/c", [1]);
        var store = Fake.Store(service, o => o.BasePrefix = Fake.Prefix("tenant-1"));

        var listed = await Expect.Listed(store, Fake.Prefix("reports"));

        await Assert.That(service.Requests.Single().Query["prefix"]).IsEqualTo("tenant-1/reports/");
        await Assert.That(Expect.Keys(listed)).IsEquivalentTo(new[] { "reports/a" });
    }

    [Test]
    public async Task Never_show_one_store_the_keys_of_another_that_shares_the_container()
    {
        var service = new FakeBlobService();
        var first = Fake.Store(service, o => o.BasePrefix = Fake.Prefix("one"));
        var second = Fake.Store(service, o => o.BasePrefix = Fake.Prefix("one-two"));
        await Expect.Ok(first.PutAsync(Fake.Key("x"), new MemoryStream([1]), WriteMode.CreateOnly));
        await Expect.Ok(second.PutAsync(Fake.Key("y"), new MemoryStream([1]), WriteMode.CreateOnly));

        var listed = await Expect.Listed(first, StoragePrefix.Root);

        await Assert.That(Expect.Keys(listed)).IsEquivalentTo(new[] { "x" });
    }

    [Test]
    public async Task Report_folder_markers_by_default_without_losing_the_other_keys()
    {
        var service = new FakeBlobService();
        service.Seed("dir/", []);
        service.Seed("dir/file", [1, 2]);
        var store = Fake.Store(service);

        var listed = await Expect.Listed(store, StoragePrefix.Root);

        await Assert.That(Expect.Keys(listed)).IsEquivalentTo(new[] { "dir/file" });
        var marker = await Assert.That(listed.OfType<Failure<ObjectInfo, Error>>()).HasSingleItem();
        var error = (ValidationError)marker!.Error;
        await Assert.That(error.Code).IsEqualTo(StorageErrors.UnrepresentableKeyCode);
        await Assert.That(error.Metadata!["providerKey"]).IsEqualTo("dir/");
    }

    [Test]
    public async Task Skip_only_zero_length_folder_markers_when_told_to()
    {
        var service = new FakeBlobService();
        service.Seed("dir/", []);
        service.Seed("full/", [1]);
        service.Seed("bad:name", [1]);
        service.Seed("dir/file", [1, 2]);
        var store = Fake.Store(service, o => o.FolderMarkers = FolderMarkerHandling.Ignore);

        var listed = await Expect.Listed(store, StoragePrefix.Root);

        await Assert.That(Expect.Keys(listed)).IsEquivalentTo(new[] { "dir/file" });
        var reported = listed.OfType<Failure<ObjectInfo, Error>>().Select(f => ((ValidationError)f.Error).Metadata!["providerKey"]).Order().ToArray();
        await Assert.That(reported).IsEquivalentTo(new object[] { "bad:name", "full/" });
    }

    [Test]
    public async Task End_the_stream_with_a_failure_when_the_service_fails_part_way()
    {
        var service = new FakeBlobService();
        SeedMany(service, "many/", 6);
        var pages = 0;
        service.Interceptor = request =>
            request.Operation == "ListBlobs" && ++pages == 2
                ? FakeBlobService.Error(HttpStatusCode.ServiceUnavailable, "ServerBusy", "The server is busy.")
                : null;
        var store = Fake.Store(service, o => o.ListPageSize = 3);

        var listed = await Expect.Listed(store, StoragePrefix.Root);

        await Assert.That(listed.Count).IsEqualTo(4);
        await Assert.That(listed.Take(3).All(r => r is Success<ObjectInfo, Error>)).IsTrue();
        var last = (Failure<ObjectInfo, Error>)listed[^1];
        var error = (StorageError)last.Error;
        await Assert.That(error.IsTransient).IsTrue();
        await Assert.That(error.Code).IsEqualTo("ServerBusy");
    }

    [Test]
    public async Task Stop_between_pages_when_cancelled()
    {
        var service = new FakeBlobService();
        SeedMany(service, "many/", 9);
        var store = Fake.Store(service, o => o.ListPageSize = 3);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in store.ListAsync(StoragePrefix.Root, cts.Token))
            {
                await cts.CancelAsync();
            }
        });

        await Assert.That(service.Requests.Count(r => r.Operation == "ListBlobs")).IsEqualTo(1);
    }

    [Test]
    public async Task Return_nothing_for_a_prefix_with_no_blobs()
    {
        var service = new FakeBlobService();
        service.Seed("other/x", [1]);
        var store = Fake.Store(service);

        var listed = await Expect.Listed(store, Fake.Prefix("empty"));

        await Assert.That(listed).IsEmpty();
    }

    [Test]
    public async Task Report_each_blob_with_its_length_and_modified_time()
    {
        var service = new FakeBlobService();
        service.Seed("a/one", ContractStreams.Bytes(321));
        var store = Fake.Store(service);

        var info = (await Expect.Listed(store, StoragePrefix.Root)).OfType<Success<ObjectInfo, Error>>().Single().Value;

        await Assert.That(info.Length).IsEqualTo(321L);
        await Assert.That(info.LastModified).IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
    }
}
