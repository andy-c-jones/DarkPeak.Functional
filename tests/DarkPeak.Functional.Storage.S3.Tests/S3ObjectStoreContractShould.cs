using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>
/// The shared object store contract, and the checks of <see cref="S3ServiceContract"/>, against
/// <see cref="S3ObjectStore"/> over the real AWS SDK client and the in-process <see cref="FakeS3"/>. This is the run
/// that needs nothing: every case uses production part sizes, so multipart uploads use 8 MiB parts.
/// </summary>
[InheritsTests]
public sealed class S3ObjectStoreContractShould : S3ServiceContract
{
    private readonly FakeS3 _fake = new();
    private Amazon.S3.AmazonS3Client? _client;
    private S3Target? _target;

    // The fake is created per test, so each test has the whole bucket to itself.
    protected override StorageContractProfile Profile => base.Profile with { IsolatedRoot = true };

    internal override ValueTask<S3Target?> GetTargetAsync()
    {
        if (_target is null)
        {
            _client = _fake.CreateClient();
            _target = new S3Target(_client, _fake.Bucket);
        }

        return ValueTask.FromResult<S3Target?>(_target);
    }

    [After(Test)]
    public void DisposeClient() => _client?.Dispose();
}
