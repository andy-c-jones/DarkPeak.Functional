using Azure.Storage.Blobs;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// Runs the whole contract against the Azurite emulator. It runs only when
/// <see cref="ConnectionStringVariable"/> is set, so a plain <c>dotnet test</c> skips it with a recorded reason and
/// never starts anything. The emulator has to be running already (for example
/// <c>azurite --blobHost 127.0.0.1 --skipApiVersionCheck</c> with <c>UseDevelopmentStorage=true</c>).
/// </summary>
[InheritsTests]
public sealed class AzureBlobEmulatorContractShould : AzureBlobContract
{
    /// <summary>The variable that holds the emulator's connection string. Setting it opts in to this suite.</summary>
    public const string ConnectionStringVariable = "DARKPEAK_AZURITE_BLOB_CONNECTION_STRING";

    private static readonly Lazy<Task<BlobContainerClient>> Container = new(CreateContainerAsync);

    protected override bool IsolatedContainer => true;

    protected override async ValueTask<BlobContainerClient> GetContainerAsync()
    {
        if (ConnectionString() is null)
        {
            Skip.Test($"Set {ConnectionStringVariable} (for example UseDevelopmentStorage=true) to run against Azurite.");
        }

        return await Container.Value;
    }

    protected override ValueTask<BlobContainerClient?> GetMissingContainerAsync() =>
        ConnectionString() is { } connection
            ? ValueTask.FromResult<BlobContainerClient?>(
                new BlobServiceClient(connection).GetBlobContainerClient($"darkpeak-missing-{Guid.NewGuid():N}"))
            : ValueTask.FromResult<BlobContainerClient?>(null);

    [After(HookType.Class)]
    public static async Task DeleteTheContainerAsync()
    {
        if (Container.IsValueCreated)
        {
            await (await Container.Value).DeleteIfExistsAsync();
        }
    }

    private static string? ConnectionString() =>
        Environment.GetEnvironmentVariable(ConnectionStringVariable) is { Length: > 0 } value ? value : null;

    private static async Task<BlobContainerClient> CreateContainerAsync()
    {
        var container = new BlobServiceClient(ConnectionString()).GetBlobContainerClient($"darkpeak-contract-{Guid.NewGuid():N}");
        await container.CreateAsync();
        return container;
    }
}
