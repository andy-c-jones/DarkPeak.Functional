using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage.AzureBlobs;

/// <summary>
/// Extension methods for registering an <see cref="AzureBlobObjectStore"/> as a keyed service.
/// </summary>
public static class AzureBlobObjectStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers an Azure Blob Storage store as a keyed singleton <see cref="IObjectStore"/>, wrapped with
    /// <see cref="ObjectStoreTelemetryExtensions.WithTelemetry"/> under the provider name
    /// <see cref="AzureBlobObjectStore.ProviderName"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The key to resolve the store by, for example with <c>GetRequiredKeyedService&lt;IObjectStore&gt;</c> or <c>[FromKeyedServices]</c>.</param>
    /// <param name="containerFactory">
    /// Returns the container to store objects in, usually a <see cref="BlobContainerClient"/> registered elsewhere
    /// with its own credential and retry settings. The package contains no credential code and never disposes the
    /// client it is given. Called once, when the store is first resolved.
    /// </param>
    /// <param name="configure">Changes the store's <see cref="AzureBlobObjectStoreOptions"/>, for example its base prefix.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// services.AddAzureBlobObjectStore("archive", sp => sp.GetRequiredKeyedService&lt;BlobContainerClient&gt;("archive"));
    /// </code>
    /// </example>
    public static IServiceCollection AddAzureBlobObjectStore(
        this IServiceCollection services,
        object serviceKey,
        Func<IServiceProvider, BlobContainerClient> containerFactory,
        Action<AzureBlobObjectStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(containerFactory);

        return services.AddObjectStore(serviceKey, AzureBlobObjectStore.ProviderName, serviceProvider =>
        {
            var options = new AzureBlobObjectStoreOptions();
            configure?.Invoke(options);
            return new AzureBlobObjectStore(containerFactory(serviceProvider), options);
        });
    }
}
