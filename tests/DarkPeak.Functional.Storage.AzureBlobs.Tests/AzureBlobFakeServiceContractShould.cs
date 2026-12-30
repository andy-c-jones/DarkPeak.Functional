using Azure.Storage.Blobs;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// Runs the whole contract through the real SDK against the in-memory <see cref="FakeBlobService"/>. Deterministic,
/// needs nothing installed, and runs on every <c>dotnet test</c>.
/// </summary>
[InheritsTests]
public sealed class AzureBlobFakeServiceContractShould : AzureBlobContract
{
    private readonly FakeBlobService _service = new();

    protected override bool IsolatedContainer => true;

    protected override ValueTask<BlobContainerClient> GetContainerAsync() => ValueTask.FromResult(Fake.Container(_service));

    protected override ValueTask<BlobContainerClient?> GetMissingContainerAsync() =>
        ValueTask.FromResult<BlobContainerClient?>(Fake.Container(new FakeBlobService { ContainerExists = false }));
}
