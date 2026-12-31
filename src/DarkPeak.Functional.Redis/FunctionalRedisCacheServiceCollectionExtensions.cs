using DarkPeak.Functional;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace DarkPeak.Functional.Redis;

/// <summary>Registers a shared Redis connection and open-generic cache providers for memoization.</summary>
public static class FunctionalRedisCacheServiceCollectionExtensions
{
    /// <summary>Registers Redis-backed cache providers from code-based settings.</summary>
    public static IServiceCollection AddFunctionalRedisCache(
        this IServiceCollection services,
        Action<FunctionalRedisCacheOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new FunctionalRedisCacheOptions();
        configure(options);
        return Register(services, options);
    }

    /// <summary>Registers Redis-backed cache providers from a configuration section.</summary>
    public static IServiceCollection AddFunctionalRedisCache(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = "DarkPeakFunctional:Redis")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
        var options = new FunctionalRedisCacheOptions();
        configuration.GetSection(sectionName).Bind(options);
        return Register(services, options);
    }

    private static IServiceCollection Register(IServiceCollection services, FunctionalRedisCacheOptions settings)
    {
        services.AddOptions<FunctionalRedisCacheOptions>()
            .Configure(options =>
            {
                options.ConnectionString = settings.ConnectionString;
                options.KeyPrefix = settings.KeyPrefix;
                options.DefaultTtl = settings.DefaultTtl;
            })
            .Validate(options => !string.IsNullOrWhiteSpace(options.ConnectionString),
                "Redis ConnectionString must not be empty.")
            .Validate(options => options.DefaultTtl is null || options.DefaultTtl > TimeSpan.Zero,
                "Redis DefaultTtl must be greater than zero.")
            .ValidateOnStart();
        services.AddSingleton<IHostedService, RedisOptionsStartupCheck>();
        services.AddSingleton<IConnectionMultiplexer>(provider =>
            ConnectionMultiplexer.Connect(provider.GetRequiredService<IOptions<FunctionalRedisCacheOptions>>().Value.ConnectionString));
        services.AddSingleton(typeof(ICacheProvider<,>), typeof(FunctionalRedisCacheProvider<,>));
        return services;
    }
}

internal sealed class FunctionalRedisCacheProvider<TKey, TValue> : ICacheProvider<TKey, TValue>
    where TKey : notnull
{
    private readonly RedisCacheProvider<TKey, TValue> _provider;

    public FunctionalRedisCacheProvider(
        IConnectionMultiplexer connection,
        IOptions<FunctionalRedisCacheOptions> options)
    {
        var configured = options.Value;
        _provider = new RedisCacheProvider<TKey, TValue>(
            connection.GetDatabase(), configured.KeyPrefix, jsonOptions: null, defaultTtl: configured.DefaultTtl);
    }

    public Option<TValue> Get(TKey key) => _provider.Get(key);

    public Task<Option<TValue>> GetAsync(TKey key) => _provider.GetAsync(key);

    public void Set(TKey key, TValue value, TimeSpan? expiration) => _provider.Set(key, value, expiration);

    public Task SetAsync(TKey key, TValue value, TimeSpan? expiration) => _provider.SetAsync(key, value, expiration);

    public void Remove(TKey key) => _provider.Remove(key);

    public Task RemoveAsync(TKey key) => _provider.RemoveAsync(key);
}

internal sealed class RedisOptionsStartupCheck(IOptions<FunctionalRedisCacheOptions> options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = options.Value;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
