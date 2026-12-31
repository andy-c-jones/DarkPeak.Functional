using DarkPeak.Functional;
using DarkPeak.Functional.DependencyInjection;
using DarkPeak.Functional.Http;
using DarkPeak.Functional.Redis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Examples.DependencyInjection;

public sealed record Product(int Id, string Name);

public interface IProductCatalog
{
    Task<Product> FindAsync(int id);
    Task<Result<Product, Error>> FindResultAsync(int id);
}

public sealed class MemoizedProductCatalog : IProductCatalog
{
    private readonly IProductCatalog _inner;
    private readonly Func<int, Task<Product>> _find;

    public MemoizedProductCatalog(IProductCatalog inner)
    {
        _inner = inner;
        _find = Memoize.FuncAsync<int, Product>(
            inner.FindAsync,
            options => options.WithExpiration(TimeSpan.FromMinutes(5)));
    }

    public Task<Product> FindAsync(int id) => _find(id);

    public Task<Result<Product, Error>> FindResultAsync(int id) => _inner.FindResultAsync(id);
}

public interface IOrderGateway
{
    Task<HttpResponseMessage> GetAsync(CancellationToken cancellationToken);
}

public sealed class OrderGatewayClient(HttpClient client) : IOrderGateway
{
    public Task<HttpResponseMessage> GetAsync(CancellationToken cancellationToken) =>
        client.GetAsync("orders", cancellationToken);
}

public static class DependencyInjectionExamples
{
    public static IServiceCollection ConfigurePolicies(IServiceCollection services)
    {
        services.AddDarkPeakFunctional(options =>
        {
            options.AddRetryPolicy("outbound", retry => retry.MaxAttempts = 3);
            options.AddCircuitBreaker("payments", breaker => breaker.FailureThreshold = 5);
            options.AddResiliencePolicy("payment-client", policy =>
            {
                policy.RetryPolicy = "outbound";
                policy.CircuitBreaker = "payments";
            });
        });

        return services;
    }

    public static IServiceCollection BindPolicies(IServiceCollection services, IConfiguration configuration) =>
        services.AddDarkPeakFunctional(configuration);

    public static IServiceCollection AddOrderClient(IServiceCollection services)
    {
        services.AddFunctionalHttpClient<IOrderGateway, OrderGatewayClient>(
                "orders",
                retryPolicyName: "outbound",
                circuitBreakerName: "payments")
            .ConfigureHttpClient(client => client.BaseAddress = new Uri("https://orders.example"));
        return services;
    }

    public static IServiceCollection AddRedis(IServiceCollection services, IConfiguration configuration) =>
        services.AddFunctionalRedisCache(configuration);

    public static IServiceCollection AddMemoizedProductLookup(IServiceCollection services) =>
        services.AddMemoizedFunction<int, Product>(
            "product-by-id",
            provider =>
            {
                var catalog = provider.GetRequiredService<IProductCatalog>();
                return id => catalog.FindAsync(id);
            },
            options => options.WithExpiration(TimeSpan.FromMinutes(5)));

    public static IServiceCollection AddMemoizedProductLookupWithProvider(IServiceCollection services) =>
        services.AddMemoizedFunction<int, Product>(
            "product-by-id-redis",
            provider =>
            {
                var catalog = provider.GetRequiredService<IProductCatalog>();
                return id => catalog.FindAsync(id);
            },
            (provider, options) => options
                .WithCacheProvider(provider.GetRequiredService<ICacheProvider<int, Product>>())
                .WithExpiration(TimeSpan.FromMinutes(5)));

    public static IServiceCollection AddMemoizedProductCatalogDecorator(IServiceCollection services) =>
        services.AddMemoizedDecorator<IProductCatalog, MemoizedProductCatalog>(
            (_, inner) => new MemoizedProductCatalog(inner));

    public static IServiceCollection AddMemoizedProductResultLookup(IServiceCollection services) =>
        services.AddMemoizedResultFunction<int, Product>(
            "product-result-by-id",
            provider =>
            {
                var catalog = provider.GetRequiredService<IProductCatalog>();
                return id => catalog.FindResultAsync(id);
            });
}
