using Amazon.S3;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage.S3;

/// <summary>
/// Extension methods for registering <see cref="S3ObjectStore"/> as a keyed service.
/// </summary>
public static class S3ObjectStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers an <see cref="S3ObjectStore"/> as a keyed singleton <see cref="IObjectStore"/>, wrapped with
    /// <see cref="ObjectStoreTelemetryExtensions.WithTelemetry"/> under the provider name <c>s3</c>. The store is
    /// created when it is first resolved.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The key to resolve the store by, for example with <c>GetRequiredKeyedService&lt;IObjectStore&gt;</c> or <c>[FromKeyedServices]</c>.</param>
    /// <param name="configure">
    /// Sets the bucket and anything else. Set <see cref="S3ObjectStoreOptions.Client"/> too, or register an
    /// <see cref="IAmazonS3"/> (not keyed) to be used when it is left unset. The container never disposes the client
    /// on the store's behalf, and the store does not either.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// services.AddSingleton&lt;IAmazonS3&gt;(new AmazonS3Client());
    /// services.AddS3ObjectStore("exports", options =&gt;
    /// {
    ///     options.Bucket = "acme-exports";
    ///     options.BasePrefix = StoragePrefix.Parse("v1/").GetValueOrThrow();
    /// });
    /// </code>
    /// </example>
    public static IServiceCollection AddS3ObjectStore(
        this IServiceCollection services,
        object serviceKey,
        Action<S3ObjectStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return services.AddS3ObjectStore(serviceKey, (_, options) => configure(options));
    }

    /// <summary>
    /// Registers an <see cref="S3ObjectStore"/> as a keyed singleton <see cref="IObjectStore"/>, like
    /// <see cref="AddS3ObjectStore(IServiceCollection, object, Action{S3ObjectStoreOptions})"/>, with the service
    /// provider available to resolve the client, for example a keyed one.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The key to resolve the store by.</param>
    /// <param name="configure">Sets the client, the bucket and anything else.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// services.AddS3ObjectStore("exports", (sp, options) =&gt;
    /// {
    ///     options.Client = sp.GetRequiredKeyedService&lt;IAmazonS3&gt;("exports");
    ///     options.Bucket = "acme-exports";
    /// });
    /// </code>
    /// </example>
    public static IServiceCollection AddS3ObjectStore(
        this IServiceCollection services,
        object serviceKey,
        Action<IServiceProvider, S3ObjectStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configure);

        return services.AddObjectStore(serviceKey, S3ObjectStore.ProviderName, sp =>
        {
            var options = new S3ObjectStoreOptions();
            configure(sp, options);
            options.Client ??= sp.GetService<IAmazonS3>();
            return new S3ObjectStore(options);
        });
    }
}
