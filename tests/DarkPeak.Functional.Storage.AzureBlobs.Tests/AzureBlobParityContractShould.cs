using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// Runs the whole contract against a real Azure Blob Storage container, so the emulator and the fake service are
/// checked against the real thing. It does nothing unless <see cref="StorageParity.IsEnabled"/> is true, and it only
/// writes under <see cref="StorageParity.Prefix"/>, which it deletes afterwards (snapshots included).
/// </summary>
/// <remarks>
/// <see cref="ContainerUrlVariable"/> names an existing container, for example
/// <c>https://account.blob.core.windows.net/parity</c>. A URL with a SAS token is used as it is; any other URL is
/// used with <see cref="DefaultAzureCredential"/>, which picks up an OIDC login or a developer sign-in. The identity
/// needs to read, write, list and delete blobs in the container.
/// </remarks>
[InheritsTests]
public sealed class AzureBlobParityContractShould : AzureBlobContract
{
    /// <summary>The variable that holds the URL of the container to test against.</summary>
    public const string ContainerUrlVariable = "DARKPEAK_AZURE_BLOB_CONTAINER_URL";

    private static readonly Lazy<BlobContainerClient> Container = new(CreateContainer);

    protected override ValueTask<BlobContainerClient> GetContainerAsync()
    {
        if (!StorageParity.IsEnabled)
        {
            Skip.Test($"Set {StorageParity.EnableVariable}=1 and {ContainerUrlVariable} to run against a real account.");
        }

        return ValueTask.FromResult(Container.Value);
    }

    [After(HookType.Class)]
    public static async Task DeleteWhatTheRunWroteAsync()
    {
        if (!StorageParity.IsEnabled || !Container.IsValueCreated)
        {
            return;
        }

        var container = Container.Value;
        await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.Snapshots, StorageParity.Prefix.Value, default))
        {
            var blob = container.GetBlobClient(item.Name);
            if (item.Snapshot is { } snapshot)
            {
                await blob.WithSnapshot(snapshot).DeleteIfExistsAsync();
            }
            else
            {
                await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
            }
        }
    }

    private static BlobContainerClient CreateContainer()
    {
        var url = new Uri(StorageParity.Require(ContainerUrlVariable));
        return url.Query.Contains("sig=", StringComparison.Ordinal)
            ? new BlobContainerClient(url)
            : new BlobContainerClient(url, new DefaultAzureCredential());
    }
}
