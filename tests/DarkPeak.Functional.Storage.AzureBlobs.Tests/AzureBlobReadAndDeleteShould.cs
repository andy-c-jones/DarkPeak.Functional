using System.Net;
using Azure.Storage.Blobs;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// What the store sends and does when it reads, looks up and deletes, seen through the real SDK against a fake
/// service.
/// </summary>
public class AzureBlobReadAndDeleteShould
{
    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    [Test]
    public async Task Stream_an_object_from_one_download_request()
    {
        var service = new FakeBlobService();
        var data = ContractStreams.Bytes(50_000);
        service.Seed("a/object", data);
        var store = Fake.Store(service);

        var bytes = await Expect.Ok(store.ReadAsync(Fake.Key("a/object"), async content =>
            Result.Success<byte[], Error>(await ReadAllAsync(content.Stream))));

        await Assert.That(bytes).IsEquivalentTo(data);
        var request = await Assert.That(service.Requests).HasSingleItem();
        await Assert.That(request!.Operation).IsEqualTo("GetBlob");
        await Assert.That(request.Header("x-ms-range")).IsNull();
    }

    [Test]
    public async Task Report_the_length_and_modified_time_of_an_opened_object()
    {
        var service = new FakeBlobService();
        service.Seed("a/object", ContractStreams.Bytes(1234));
        var store = Fake.Store(service);

        var content = await Expect.Ok(store.OpenReadAsync(Fake.Key("a/object")));
        await using (content)
        {
            await Assert.That(content.Info.Key.Value).IsEqualTo("a/object");
            await Assert.That(content.Info.Length).IsEqualTo(1234L);
            await Assert.That(content.Info.LastModified).IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
        }
    }

    [Test]
    public async Task Surface_a_failure_after_the_open_as_a_storage_stream_exception()
    {
        var service = RefusingResumes(new FakeBlobService { FailNextDownloadAfterBytes = 1000 });
        service.Seed("a/object", ContractStreams.Bytes(5000));
        var store = Fake.Store(service);

        var content = await Expect.Ok(store.OpenReadAsync(Fake.Key("a/object")));
        await using (content)
        {
            var thrown = await Assert.ThrowsAsync<StorageStreamException>(async () => await ReadAllAsync(content.Stream));

            await Assert.That(thrown!.Error.Provider).IsEqualTo(AzureBlobObjectStore.ProviderName);
            await Assert.That(thrown.Error.Code).IsEqualTo("ServerBusy");
            await Assert.That(thrown.Error.StatusCode).IsEqualTo(503);
            await Assert.That(thrown.Error.IsTransient).IsTrue();
        }
    }

    [Test]
    public async Task Turn_a_failure_after_the_open_into_a_failed_result_with_read_async()
    {
        var service = RefusingResumes(new FakeBlobService { FailNextDownloadAfterBytes = 1000 });
        service.Seed("a/object", ContractStreams.Bytes(5000));
        var store = Fake.Store(service);

        var error = await Expect.Fails<byte[], StorageError>(store.ReadAsync(Fake.Key("a/object"), async content =>
            Result.Success<byte[], Error>(await ReadAllAsync(content.Stream))));

        await Assert.That(error.Provider).IsEqualTo("azure-blob");
        await Assert.That(error.IsTransient).IsTrue();
    }

    // The SDK resumes an interrupted read by itself, so a failure only reaches the caller once the resume fails too.
    private static FakeBlobService RefusingResumes(FakeBlobService service)
    {
        service.Interceptor = request =>
            request is { Operation: "GetBlob" } && request.Header("x-ms-range") is not null
                ? FakeBlobService.Error(HttpStatusCode.ServiceUnavailable, "ServerBusy", "The server is busy.")
                : null;
        return service;
    }

    [Test]
    public async Task Resume_an_interrupted_read_from_its_offset_pinned_to_the_etag_the_sdk_saw_at_open()
    {
        var service = new FakeBlobService { FailNextDownloadAfterBytes = 1000 };
        var data = ContractStreams.Bytes(5000);
        service.Seed("a/object", data);
        var store = Fake.Store(service, maxRetries: 2);

        var bytes = await Expect.Ok(store.ReadAsync(Fake.Key("a/object"), async content =>
            Result.Success<byte[], Error>(await ReadAllAsync(content.Stream))));

        await Assert.That(bytes).IsEquivalentTo(data);
        var downloads = service.Requests.Where(r => r.Operation == "GetBlob").ToList();
        await Assert.That(downloads.Count).IsEqualTo(2);
        await Assert.That(downloads[1].Header("x-ms-range")).StartsWith("bytes=1000-");
        await Assert.That(downloads[1].Header("If-Match")).IsNotNull();
    }

    [Test]
    public async Task Fail_the_read_when_the_object_was_replaced_while_the_sdk_resumes()
    {
        var service = new FakeBlobService { FailNextDownloadAfterBytes = 1000 };
        service.Seed("a/object", ContractStreams.Bytes(5000, seed: 1));
        var store = Fake.Store(service, maxRetries: 2);

        var content = await Expect.Ok(store.OpenReadAsync(Fake.Key("a/object")));
        await using (content)
        {
            var buffer = new byte[1000];
            await content.Stream.ReadExactlyAsync(buffer);
            service.Seed("a/object", ContractStreams.Bytes(5000, seed: 2));

            var thrown = await Assert.ThrowsAsync<StorageStreamException>(async () => await ReadAllAsync(content.Stream));

            await Assert.That(thrown!.Error.Code).IsEqualTo("ConditionNotMet");
            await Assert.That(thrown.Error.StatusCode).IsEqualTo(412);
        }
    }

    [Test]
    public async Task Dispose_the_stream_and_the_response_with_the_content()
    {
        var service = new FakeBlobService();
        service.Seed("a/object", ContractStreams.Bytes(100));
        var store = Fake.Store(service);

        var content = await Expect.Ok(store.OpenReadAsync(Fake.Key("a/object")));
        await content.DisposeAsync();

        await Assert.That(content.Stream.CanRead).IsFalse();
    }

    [Test]
    public async Task Find_with_a_properties_request_and_treat_a_missing_blob_as_none()
    {
        var service = new FakeBlobService();
        service.Seed("a/here", ContractStreams.Bytes(10));
        var store = Fake.Store(service);

        var found = await Expect.Ok(store.FindAsync(Fake.Key("a/here")));
        var missing = await Expect.Ok(store.FindAsync(Fake.Key("a/gone")));

        await Assert.That(found.IsSome).IsTrue();
        await Assert.That(found.GetValueOrThrow().Length).IsEqualTo(10L);
        await Assert.That(missing.IsNone).IsTrue();
        await Assert.That(service.Requests.All(r => r.Operation == "GetProperties" && r.Method == "HEAD")).IsTrue();
    }

    [Test]
    public async Task Send_no_snapshot_option_with_a_delete()
    {
        var service = new FakeBlobService();
        service.Seed("a/object", ContractStreams.Bytes(10));
        var store = Fake.Store(service);

        await Expect.Ok(store.DeleteAsync(Fake.Key("a/object")));

        var delete = await Assert.That(service.Requests).HasSingleItem();
        await Assert.That(delete!.Method).IsEqualTo("DELETE");
        await Assert.That(delete.Header("x-ms-delete-snapshots")).IsNull();
        await Assert.That(service.Names()).IsEmpty();
    }

    [Test]
    public async Task Succeed_when_deleting_a_blob_that_is_not_there()
    {
        var store = Fake.Store(new FakeBlobService());

        await Expect.Ok(store.DeleteAsync(Fake.Key("a/never-existed")));
    }

    [Test]
    public async Task Refuse_a_name_that_is_too_long_before_sending_anything()
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service, o => o.BasePrefix = Fake.Prefix(string.Join('/', Enumerable.Repeat(new string('p', 200), 5))));
        var key = Fake.Key(new string('k', 100));

        var error = await Expect.Fails<Unit, ValidationError>(store.PutAsync(key, new MemoryStream([1]), WriteMode.CreateOnly));
        var read = await Expect.Fails<ObjectContent, ValidationError>(store.OpenReadAsync(key));

        await Assert.That(error.Code).IsEqualTo(StorageErrors.KeyBudgetExceededCode);
        await Assert.That(read.Code).IsEqualTo(StorageErrors.KeyBudgetExceededCode);
        await Assert.That(service.Requests).IsEmpty();
    }

    [Test]
    public async Task Refuse_a_name_with_more_path_segments_than_azure_allows()
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service);
        var tooDeep = Fake.Key(string.Join('/', Enumerable.Repeat("s", 255)));
        var deepEnough = Fake.Key(string.Join('/', Enumerable.Repeat("s", 254)));

        var error = await Expect.Fails<Unit, ValidationError>(store.PutAsync(tooDeep, new MemoryStream([1]), WriteMode.CreateOnly));
        await Expect.Ok(store.PutAsync(deepEnough, new MemoryStream([1]), WriteMode.CreateOnly));

        await Assert.That(error.Code).IsEqualTo(StorageErrors.KeyBudgetExceededCode);
        await Assert.That(service.Names().Count).IsEqualTo(1);
    }
}
