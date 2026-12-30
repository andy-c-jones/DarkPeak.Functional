using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>
/// The shared contract against an S3-compatible emulator that is already running, for example MinIO or LocalStack.
/// It runs only when <c>DARKPEAK_S3_EMULATOR_ENDPOINT</c> is set; see <see cref="S3TestEnvironment"/> for the rest.
/// The emulator needs to support multipart uploads and <c>If-None-Match: *</c> on <c>PutObject</c> and
/// <c>CompleteMultipartUpload</c>. Everything is written under <c>parity/&lt;run id&gt;/contract/</c> and deleted afterwards.
/// </summary>
[InheritsTests]
public sealed class S3EmulatorContractShould : S3ServiceContract
{
    private static readonly Lazy<Task<S3Target>> Target = new(S3TestEnvironment.CreateEmulatorTargetAsync);

    protected override StorageContractProfile Profile => base.Profile with
    {
        EnforcesPrefixConflict = StorageParity.Optional(S3TestEnvironment.EmulatorPrefixConflictVariable) is "1" or "true",
    };

    internal override async ValueTask<S3Target?> GetTargetAsync() =>
        S3TestEnvironment.EmulatorEnabled ? await Target.Value : null;

    [After(Class)]
    public static async Task CleanUpAsync()
    {
        if (S3TestEnvironment.EmulatorEnabled && Target.IsValueCreated)
        {
            var target = await Target.Value;
            await target.CleanUpAsync(StorageParity.Prefix.Value);
            target.Client.Dispose();
        }
    }
}
