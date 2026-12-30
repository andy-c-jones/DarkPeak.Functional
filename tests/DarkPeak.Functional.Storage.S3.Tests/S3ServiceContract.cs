using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>
/// The shared contract, plus the checks that only a real S3 API can answer, against a bucket that is shared with other
/// runs. The two concrete suites (an emulator and a real account) differ only in where the bucket is.
/// </summary>
[InheritsTests]
public abstract class S3ServiceContract : ObjectStoreContract
{
    private const int Mebibyte = 1024 * 1024;

    /// <summary>The bucket to test against, or <c>null</c> to skip: the gate that opts in is off.</summary>
    internal abstract ValueTask<S3Target?> GetTargetAsync();

    protected override StorageContractProfile Profile => new()
    {
        HonorsCreateOnly = true,
        EnforcesPrefixConflict = false,
        IsolatedRoot = false,
    };

    protected override async ValueTask<IObjectStore> GetStoreAsync() =>
        (await RequireTargetAsync()).CreateStore();

    private async ValueTask<S3Target> RequireTargetAsync() =>
        await GetTargetAsync() ?? throw SkipBecauseNotEnabled();

    private static Exception SkipBecauseNotEnabled()
    {
        Skip.Test("This run is not enabled: set its gate variable to run it.");
        return new InvalidOperationException("Unreachable: the test was skipped.");
    }

    [Test]
    public async Task Leave_no_multipart_upload_behind_when_a_large_write_fails()
    {
        var target = await RequireTargetAsync();
        var store = target.CreateStore(o => o.PartSize = S3ObjectStoreOptions.MinimumPartSizeBytes);
        var key = Key("abort/object");
        var failure = new InvalidOperationException("the source broke");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(key, new FailingStream(12L * Mebibyte, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        var uploads = await target.Client.ListMultipartUploadsAsync(new Amazon.S3.Model.ListMultipartUploadsRequest
        {
            BucketName = target.Bucket,
            Prefix = key.Value,
        });
        await Assert.That(uploads.MultipartUploads ?? []).IsEmpty();
        await Assert.That((await store.FindAsync(key).Ok()).IsNone).IsTrue();
    }

    [Test]
    public async Task Leave_the_existing_object_and_no_upload_when_a_large_create_only_write_loses_the_race()
    {
        var target = await RequireTargetAsync();
        var store = target.CreateStore(o => o.PartSize = S3ObjectStoreOptions.MinimumPartSizeBytes);
        var key = Key("race/object");
        var original = ContractStreams.Bytes(100);
        await store.PutAsync(key, new MemoryStream(original), WriteMode.CreateOnly).Ok();

        var conflict = await store.PutAsync(key, new PatternStream(12L * Mebibyte), WriteMode.CreateOnly).Fails<Unit, ConflictError>();

        await Assert.That(conflict.ConflictingResource).IsEqualTo(key.Value);
        await using var content = await store.OpenReadAsync(key).Ok();
        await Assert.That(await ContractStreams.ReadAllAsync(content.Stream)).IsEquivalentTo(original);
        var uploads = await target.Client.ListMultipartUploadsAsync(new Amazon.S3.Model.ListMultipartUploadsRequest
        {
            BucketName = target.Bucket,
            Prefix = key.Value,
        });
        await Assert.That(uploads.MultipartUploads ?? []).IsEmpty();
    }

    [Test]
    public async Task List_keys_that_the_service_has_to_url_encode()
    {
        var store = (await RequireTargetAsync()).CreateStore();
        var names = new[] { "enc/with space.txt", "enc/plus+sign.txt", "enc/percent%20.txt", "enc/ünï/ç.txt", "enc/a&b=c.txt" };
        foreach (var name in names)
        {
            await store.PutAsync(Key(name), new MemoryStream([1]), WriteMode.CreateOnly).Ok();
        }

        var listed = await store.ListAsync(StoragePrefix.Parse(TestPrefix.Value + "enc/").GetValueOrThrow()).ToResultsAsync();

        await Assert.That(listed.KeysOf().Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(names.Select(n => TestPrefix.Value + n).Order(StringComparer.Ordinal).ToArray());
    }
}
