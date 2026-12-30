using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage.Local;

/// <summary>
/// Extension methods for registering a <see cref="LocalObjectStore"/>.
/// </summary>
public static class LocalObjectStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers a <see cref="LocalObjectStore"/> as a keyed singleton <see cref="IObjectStore"/>, wrapped with telemetry.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The key to resolve the store by.</param>
    /// <param name="configure">Sets <see cref="LocalObjectStoreOptions.RootPath"/> and the other options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// services.AddLocalObjectStore("uploads", options => options.RootPath = "/var/lib/app/uploads");
    /// </code>
    /// </example>
    public static IServiceCollection AddLocalObjectStore(
        this IServiceCollection services,
        object serviceKey,
        Action<LocalObjectStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return services.AddObjectStore(serviceKey, LocalObjectStore.ProviderName, _ =>
        {
            var options = new LocalObjectStoreOptions();
            configure(options);
            return new LocalObjectStore(options);
        });
    }
}
