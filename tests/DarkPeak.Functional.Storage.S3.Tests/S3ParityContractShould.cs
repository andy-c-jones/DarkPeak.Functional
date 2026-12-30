using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>
/// The shared contract against a real S3 bucket. It runs only when <c>DARKPEAK_STORAGE_PARITY</c> is on, then needs
/// <c>DARKPEAK_S3_PARITY_BUCKET</c> and credentials from the SDK's default chain with permission to list, read, write
/// and delete objects and to abort multipart uploads under <c>parity/&lt;run id&gt;/</c>. Everything is written under that
/// prefix and deleted afterwards. Nothing here creates a bucket.
/// </summary>
[InheritsTests]
public sealed class S3ParityContractShould : S3ServiceContract
{
    private static readonly Lazy<S3Target> Target = new(S3TestEnvironment.CreateParityTarget);

    internal override ValueTask<S3Target?> GetTargetAsync() =>
        ValueTask.FromResult<S3Target?>(StorageParity.IsEnabled ? Target.Value : null);

    [After(Class)]
    public static async Task CleanUpAsync()
    {
        if (StorageParity.IsEnabled && Target.IsValueCreated)
        {
            await Target.Value.CleanUpAsync($"{StorageParity.Prefix.Value}contract/");
            Target.Value.Client.Dispose();
        }
    }
}

/// <summary>
/// What a principal without <c>s3:ListBucket</c> sees: S3 answers 403 instead of 404 for a key that is not there, and
/// <see cref="IObjectStore.FindAsync"/> reports that as <see cref="ForbiddenError"/> rather than <c>None</c>. It runs
/// only with the parity run and <c>DARKPEAK_S3_PARITY_NOLIST_ACCESS_KEY</c> (and its secret) set to a principal that may
/// read, write and delete under <c>parity/&lt;run id&gt;/nolist/</c> but not list the bucket.
/// </summary>
public sealed class S3ParityWithoutListPermissionShould
{
    private static readonly Lazy<S3Target> Full = new(S3TestEnvironment.CreateParityTarget);
    private static readonly Lazy<S3Target?> NoList = new(S3TestEnvironment.CreateParityNoListTarget);

    private static string Root => $"{StorageParity.Prefix.Value}nolist/";

    private static (S3Target Full, S3Target NoList) Arrange()
    {
        if (!StorageParity.IsEnabled)
        {
            Skip.Test($"Set {StorageParity.EnableVariable} to run the parity tests.");
        }

        return (Full.Value, NoList.Value ?? SkipWithoutNoListPrincipal());
    }

    private static S3Target SkipWithoutNoListPrincipal()
    {
        Skip.Test($"Set {S3TestEnvironment.ParityNoListAccessKeyVariable} to run the checks for a principal without list permission.");
        throw new InvalidOperationException("Unreachable: the test was skipped.");
    }

    private static StorageKey NewKey() => StorageKey.Parse($"{Root}{Guid.NewGuid():N}").GetValueOrThrow();

    [Test]
    public async Task Report_forbidden_when_finding_or_opening_a_missing_key()
    {
        var (_, noList) = Arrange();
        var store = noList.CreateStore();
        var key = NewKey();

        var found = await store.FindAsync(key).Fails<Option<ObjectInfo>, ForbiddenError>();
        var opened = await store.OpenReadAsync(key).Fails<ObjectContent, ForbiddenError>();

        await Assert.That(found.Code).IsNotNull();
        await Assert.That(opened.Code).IsNotNull();
    }

    [Test]
    public async Task Find_and_open_an_existing_key_without_listing()
    {
        var (full, noList) = Arrange();
        var key = NewKey();
        var data = ContractStreams.Bytes(321);
        await full.CreateStore().PutAsync(key, new MemoryStream(data), WriteMode.CreateOnly).Ok();
        var store = noList.CreateStore();

        var found = await store.FindAsync(key).Ok();
        await using var content = await store.OpenReadAsync(key).Ok();

        await Assert.That(found.GetValueOrThrow().Length).IsEqualTo(321L);
        await Assert.That(await ContractStreams.ReadAllAsync(content.Stream)).IsEquivalentTo(data);
    }

    [After(Class)]
    public static async Task CleanUpAsync()
    {
        if (StorageParity.IsEnabled && Full.IsValueCreated)
        {
            await Full.Value.CleanUpAsync(Root);
            Full.Value.Client.Dispose();
        }

        if (NoList.IsValueCreated)
        {
            NoList.Value?.Client.Dispose();
        }
    }
}
