using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;

namespace Examples.Caching;

public sealed record Product(string Sku, string Name, decimal Price);

public sealed record Settings(string Region, decimal TaxRate);

// Memoize caches whatever the function returns, so use it for pure functions that cannot fail in expected ways.
public static class PureCaches
{
    public static Func<Settings> LoadOnce(Func<Settings> load) =>
        Memoize.Func(load);

    public static Func<string, decimal> TaxRateFor(Func<string, decimal> lookup) =>
        Memoize.Func<string, decimal>(
            lookup,
            options => options.WithExpiration(TimeSpan.FromHours(1)).WithMaxSize(200));

    // Two arguments are cached under a (T1, T2) tuple key.
    public static Func<string, int, decimal> ShippingFor(Func<string, int, decimal> quote) =>
        Memoize.Func<string, int, decimal>(quote);

    // Concurrent callers for the same key share one in-flight Task.
    public static Func<string, Task<Settings>> RegionSettings(Func<string, Task<Settings>> load) =>
        Memoize.FuncAsync<string, Settings>(
            load,
            options => options.WithExpiration(TimeSpan.FromMinutes(1)));
}

// MemoizeResult caches only Success values; a Failure passes through and the next call runs the function again.
public static class ProductCaches
{
    public static Func<string, Task<Result<Product, Error>>> Cached(
        Func<string, Task<Result<Product, Error>>> load) =>
        MemoizeResult.FuncAsync<string, Product, Error>(
            load,
            options => options.WithExpiration(TimeSpan.FromMinutes(5)).WithMaxSize(1_000));

    public static Func<string, Result<Product, Error>> CachedSync(
        Func<string, Result<Product, Error>> find) =>
        MemoizeResult.Func<string, Product, Error>(find);

    // Retry goes inside the cache: a hit never retries and only a miss pays for the retries.
    public static Func<string, Task<Result<Product, Error>>> CachedWithRetry(
        RetryPolicy retry, Func<string, Task<Result<Product, Error>>> fetch) =>
        MemoizeResult.FuncAsync<string, Product, Error>(
            sku => retry.ExecuteAsync(() => fetch(sku)),
            options => options.WithExpiration(TimeSpan.FromMinutes(5)));

    // The provider is typed by the key and the success value, not by the Result.
    public static Func<string, Task<Result<Product, Error>>> Shared(
        Func<string, Task<Result<Product, Error>>> load,
        ICacheProvider<string, Product> provider) =>
        MemoizeResult.FuncAsync<string, Product, Error>(
            load,
            options => options
                .WithMaxSize(500)
                .WithExpiration(TimeSpan.FromMinutes(10))
                .WithCacheProvider(provider));

    // Name the cache and count its events. Handlers run after the cache lock is released and never see keys or values.
    public static Func<string, Task<Result<Product, Error>>> Observed(
        Func<string, Task<Result<Product, Error>>> load,
        Action<CacheEventKind> count) =>
        MemoizeResult.FuncAsync<string, Product, Error>(
            load,
            options => options
                .WithName("products")
                .WithMaxSize(500)
                .WithExpiration(TimeSpan.FromMinutes(10))
                .OnCacheEvent(cacheEvent => count(cacheEvent.Kind)));
}

public static class Baskets
{
    public static Task<Result<decimal, Error>> TotalAsync(
        Func<string, Task<Result<Product, Error>>> loadProduct, IEnumerable<string> skus) =>
        skus.TraverseAsync(loadProduct)
            .Map(products => products.Sum(product => product.Price));

    public static Task<string> LabelAsync(
        Func<string, Task<Result<Product, Error>>> loadProduct, string sku) =>
        loadProduct(sku).Match(
            product => $"{product.Name}: {product.Price:F2}",
            error => $"Unavailable: {error.Message}");
}
