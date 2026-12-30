using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// Extension methods for registering object stores as keyed services.
/// </summary>
public static class ObjectStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers a store as a keyed singleton <see cref="IObjectStore"/>, wrapped with
    /// <see cref="ObjectStoreTelemetryExtensions.WithTelemetry"/>. Provider packages build their own
    /// <c>Add…ObjectStore</c> helpers on this.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The key to resolve the store by, for example with <c>GetRequiredKeyedService&lt;IObjectStore&gt;</c> or <c>[FromKeyedServices]</c>.</param>
    /// <param name="provider">The provider name recorded by telemetry.</param>
    /// <param name="factory">Creates the store. It is called once, when the service is first resolved.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddObjectStore(
        this IServiceCollection services,
        object serviceKey,
        string provider,
        Func<IServiceProvider, IObjectStore> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(factory);

        services.AddKeyedSingleton<IObjectStore>(serviceKey, (sp, _) => factory(sp).WithTelemetry(provider));
        return services;
    }
}
