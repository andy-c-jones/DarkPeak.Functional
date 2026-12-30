using System.Net;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

public sealed class S3ListShould
{
    private static void Seed(FakeS3 fake, string prefix, int count)
    {
        for (var i = 0; i < count; i++)
        {
            fake.Seed($"{prefix}{i:D2}", [(byte)i]);
        }
    }

    [Test]
    public async Task Walk_every_page_and_ask_for_the_whole_subtree_in_pages_of_the_configured_size()
    {
        using var h = new S3Harness(o => o.ListPageSize = 3);
        Seed(h.Fake, "logs/", 8);
        h.Fake.Seed("other/x", [1]);

        var items = await h.Store.ListAsync(S3Harness.Prefix("logs/")).ToResultsAsync();

        await Assert.That(items.KeysOf().Count()).IsEqualTo(8);
        await Assert.That(items.All(i => i is Success<ObjectInfo, Error>)).IsTrue();
        var requests = h.Fake.Of(FakeOperation.ListObjects);
        await Assert.That(requests.Count).IsEqualTo(3);
        await Assert.That(requests.All(r => r.Param("max-keys") == "3")).IsTrue();
        await Assert.That(requests.All(r => r.Param("prefix") == "logs/")).IsTrue();
        await Assert.That(requests.All(r => r.Param("delimiter") is null)).IsTrue();
        await Assert.That(requests.All(r => r.Param("encoding-type") == "url")).IsTrue();
        await Assert.That(requests[0].Param("continuation-token")).IsNull();
        await Assert.That(requests[1].Param("continuation-token")).IsNotNull();
        await Assert.That(requests[2].Param("continuation-token")).IsNotNull();
    }

    [Test]
    public async Task List_nothing_for_an_empty_prefix_with_one_request()
    {
        using var h = new S3Harness();

        var items = await h.Store.ListAsync(S3Harness.Prefix("empty/")).ToResultsAsync();

        await Assert.That(items).IsEmpty();
        await Assert.That(h.Fake.Of(FakeOperation.ListObjects).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Report_length_and_modification_time_and_strip_the_base_prefix()
    {
        using var h = new S3Harness(o => o.BasePrefix = S3Harness.Prefix("tenant/"));
        h.Fake.Seed("tenant/a/b.bin", ContractStreams.Bytes(77));
        h.Fake.Seed("elsewhere/c", [1]);

        var items = await h.Store.ListAsync(S3Harness.Prefix("a/")).ToResultsAsync();

        var info = ((Success<ObjectInfo, Error>)items.Single()).Value;
        await Assert.That(info.Key.Value).IsEqualTo("a/b.bin");
        await Assert.That(info.Length).IsEqualTo(77L);
        await Assert.That(info.LastModified.Offset).IsEqualTo(TimeSpan.Zero);
        await Assert.That(h.Fake.Of(FakeOperation.ListObjects).Single().Param("prefix")).IsEqualTo("tenant/a/");
    }

    [Test]
    public async Task List_the_whole_base_prefix_for_the_root()
    {
        using var h = new S3Harness(o => o.BasePrefix = S3Harness.Prefix("tenant/"));
        h.Fake.Seed("tenant/one", [1]);
        h.Fake.Seed("tenant/two/three", [1]);
        h.Fake.Seed("elsewhere/four", [1]);

        var items = await h.Store.ListAsync(StoragePrefix.Root).ToResultsAsync();

        await Assert.That(items.KeysOf().Order().ToArray()).IsEquivalentTo(new[] { "one", "two/three" });
    }

    [Test]
    public async Task Decode_keys_that_the_service_url_encodes()
    {
        using var h = new S3Harness();
        h.Fake.Seed("p/with space.txt", [1]);
        h.Fake.Seed("p/plus+sign.txt", [1]);
        h.Fake.Seed("p/ünï/ç.txt", [1]);

        var items = await h.Store.ListAsync(S3Harness.Prefix("p/")).ToResultsAsync();

        await Assert.That(items.KeysOf().Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(new[] { "p/plus+sign.txt", "p/with space.txt", "p/ünï/ç.txt" });
    }

    [Test]
    public async Task Not_decode_keys_when_the_service_ignored_the_request_for_encoding()
    {
        using var h = new S3Harness(configureFake: fake => fake.HonorsEncodingType = false);
        h.Fake.Seed("p/plus+sign.txt", [1]);
        h.Fake.Seed("p/100%.txt", [1]);

        var items = await h.Store.ListAsync(S3Harness.Prefix("p/")).ToResultsAsync();

        await Assert.That(items.KeysOf().Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(new[] { "p/100%.txt", "p/plus+sign.txt" });
    }

    [Test]
    public async Task Report_a_folder_marker_and_carry_on_by_default()
    {
        using var h = new S3Harness();
        h.Fake.Seed("d/", []);
        h.Fake.Seed("d/file", [1]);

        var items = await h.Store.ListAsync(S3Harness.Prefix("d/")).ToResultsAsync();

        await Assert.That(items.KeysOf().ToArray()).IsEquivalentTo(new[] { "d/file" });
        var failure = items.OfType<Failure<ObjectInfo, Error>>().Single().Error;
        await Assert.That(failure).IsTypeOf<ValidationError>();
        await Assert.That(failure.Code).IsEqualTo(StorageErrors.UnrepresentableKeyCode);
    }

    [Test]
    public async Task Skip_only_zero_length_folder_markers_when_told_to_ignore_them()
    {
        using var h = new S3Harness(o => o.FolderMarkers = FolderMarkerHandling.Ignore);
        h.Fake.Seed("d/", []);
        h.Fake.Seed("d/sub/", []);
        h.Fake.Seed("d/file", [1]);
        h.Fake.Seed("d/a:b", [1]);

        var items = await h.Store.ListAsync(S3Harness.Prefix("d/")).ToResultsAsync();

        await Assert.That(items.KeysOf().ToArray()).IsEquivalentTo(new[] { "d/file" });
        var failure = items.OfType<Failure<ObjectInfo, Error>>().Single().Error;
        await Assert.That(failure.Code).IsEqualTo(StorageErrors.UnrepresentableKeyCode);
    }

    [Test]
    public async Task End_the_stream_with_the_failure_when_a_later_page_fails()
    {
        using var h = new S3Harness(o => o.ListPageSize = 3);
        Seed(h.Fake, "p/", 8);
        var calls = 0;
        h.Fake.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Operation == FakeOperation.ListObjects && Interlocked.Increment(ref calls) == 2
                ? FakeS3.ErrorResponse(HttpStatusCode.ServiceUnavailable, "SlowDown")
                : null);

        var items = await h.Store.ListAsync(S3Harness.Prefix("p/")).ToResultsAsync();

        await Assert.That(items.Count).IsEqualTo(4);
        await Assert.That(items.Take(3).All(i => i is Success<ObjectInfo, Error>)).IsTrue();
        var last = ((Failure<ObjectInfo, Error>)items[^1]).Error;
        await Assert.That(((StorageError)last).IsTransient).IsTrue();
        await Assert.That(h.Fake.Of(FakeOperation.ListObjects).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Report_a_missing_bucket_as_the_only_element()
    {
        using var h = new S3Harness(o => o.Bucket = "other-bucket");

        var items = await h.Store.ListAsync(StoragePrefix.Root).ToResultsAsync();

        var error = (NotFoundError)((Failure<ObjectInfo, Error>)items.Single()).Error;
        await Assert.That(error.ResourceType).IsEqualTo("bucket");
    }

    [Test]
    public async Task Fail_instead_of_looping_when_the_service_says_truncated_without_a_token()
    {
        using var h = new S3Harness();
        h.Fake.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Operation == FakeOperation.ListObjects
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">"
                        + "<Name>fake-bucket</Name><Prefix></Prefix><KeyCount>0</KeyCount><MaxKeys>1000</MaxKeys><IsTruncated>true</IsTruncated></ListBucketResult>",
                        System.Text.Encoding.UTF8,
                        "application/xml"),
                }
                : null);

        var items = await h.Store.ListAsync(StoragePrefix.Root).ToResultsAsync();

        await Assert.That(items.Count).IsEqualTo(1);
        await Assert.That(((Failure<ObjectInfo, Error>)items[0]).Error).IsTypeOf<StorageError>();
        await Assert.That(h.Fake.Of(FakeOperation.ListObjects).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Stop_listing_with_an_exception_when_the_caller_cancels_between_pages()
    {
        using var h = new S3Harness(o => o.ListPageSize = 2);
        Seed(h.Fake, "p/", 10);
        using var cts = new CancellationTokenSource();
        var seen = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in h.Store.ListAsync(S3Harness.Prefix("p/"), cts.Token))
            {
                if (++seen == 3)
                {
                    await cts.CancelAsync();
                }
            }
        });

        await Assert.That(seen).IsLessThanOrEqualTo(4);
        await Assert.That(h.Fake.Of(FakeOperation.ListObjects).Count).IsLessThanOrEqualTo(3);
    }
}
