# Caching: Memoize and MemoizeResult

Use when a pure or read-mostly function should be cached in memory (optionally with TTL, LRU size limit, or a distributed `ICacheProvider`). Use `MemoizeResult` for anything that returns `Result<T, Error>`; use `Memoize` only for functions that cannot fail in expected ways. Never keep a `Dictionary` cache by hand.

Included in the core package: `DarkPeak.Functional` (namespace `DarkPeak.Functional`). The Redis provider is in `DarkPeak.Functional.Redis`: see `redis.md`.

| Need | API | Notes |
|---|---|---|
| Cache a zero-argument value | `Memoize.Func(Func<TResult>)` | Calls share a lazy attempt. A throw allows a retry; the first successful value is kept. |
| Cache a one-argument function | `Memoize.Func<T, TResult>(func)` or `(func, options => ...)` | `T : notnull`. Concurrent calls share one load per key. Without options the cache is unbounded and never expires. |
| Cache a two-argument function | `Memoize.Func<T1, T2, TResult>(func)` or `(func, options => ...)` | The key is the tuple `(T1, T2)`. |
| Cache an async function | `Memoize.FuncAsync<T, TResult>(func)` or `(func, options => ...)` | Concurrent callers of one key share one computation, with or without a provider, and a caller that joins it counts as a `MemoryHit`. There is no two-argument async overload (use a tuple or record key). |
| Cache only successes | `MemoizeResult.FuncAsync<TKey, TValue, TError>(func, configure)` and `MemoizeResult.Func<TKey, TValue, TError>(func, configure)` | `func` takes one key and returns `Result<TValue, TError>`. Only `Success` is cached. Concurrent callers share a `Failure` and the next call recomputes. `configure` is optional. |
| Expire entries | `options.WithExpiration(TimeSpan)` | Default: never expires. |
| Bound the size | `options.WithMaxSize(int)` | Must be at least 1; evicts the least recently used entry. |
| Plug in a store | `options.WithCacheProvider<TKey, TValue>(ICacheProvider<TKey, TValue>)` | `ICacheProvider` has `Get`, `GetAsync`, `Set(key, value, TimeSpan? expiration)`, `SetAsync`, `Remove`, `RemoveAsync`. A miss is `Option.None`. |
| Name a cache | `options.WithName(string)` | Labels the cache in logs, events and the `darkpeak.functional.cache.name` metric tag. Use a fixed name, never per-request data. |
| React to cache activity | `options.OnCacheEvent(Action<CacheEvent>)` with `CacheEvent(CacheName, Kind)` and `CacheEventKind` (`MemoryHit`, `ProviderHit`, `Miss`, `Expiration`, `Eviction`) | Additive: each call adds a handler. Handlers run after the cache lock is released, so one may call the memoized function again. Events carry no key or value. |
| Log or export cache activity | `WithLogging(logger)` on the options, and `WithDarkPeakFunctional()`: see [observability](observability.md) | Every memoized function also counts requests (`darkpeak.functional.cache.requests`) and evictions (`darkpeak.functional.cache.evictions`) when a meter listener is subscribed |

```csharp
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
```

```csharp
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
```

## Do not hand-roll

- `Dictionary` or `ConcurrentDictionary` caches, `Lazy<Task>` maps, or manual TTL timestamps: use `Memoize` or `MemoizeResult`.
- "Cache unless it failed" `if (result.IsSuccess)` branches: use `MemoizeResult`.
- Hand-written LRU eviction: use `WithMaxSize`.
- A custom cache interface for Redis or other stores: implement `ICacheProvider<TKey, TValue>` (or use `DarkPeak.Functional.Redis`).

## Gotchas

- `Memoize` caches a returned `Failure` like any other value. Only `MemoizeResult` skips it. Neither caches thrown exceptions or cancellation: current waiters share the outcome (including the cancellation token), and the next call retries. Pending work does not consume an LRU slot or start the TTL.
- The cache lives as long as the returned delegate: create it once (field, singleton, DI), never per call.
- With no `configure`, the cache is unbounded and never expires. Set `WithExpiration` and `WithMaxSize` for any growing key space or changing data.
- `MemoizeResult` has one key parameter and no `CancellationToken`: the memoized function receives only the key. Use a record or tuple key for several arguments.
- Provider type arguments must match exactly: `TKey` is the function key (a `(T1, T2)` tuple for two arguments) and `TValue` is the function result, or the success value for `MemoizeResult` (not the `Result`). A mismatched provider is silently ignored, and without `WithMaxSize` or `WithExpiration` nothing is cached at all.
- A provider alone (no `WithMaxSize` or `WithExpiration`) has no in-memory layer: each new load goes to the provider. With either option an in-memory layer sits in front and the expiration is passed to the provider as its TTL.
- Cache events and logs need the `configure` callback: the overloads without `configure` have no options, so there is nothing to attach `OnCacheEvent` or `WithLogging` to. Those overloads still emit `cache.requests` (unnamed, so no `cache.name` tag). The zero-argument `Memoize.Func` is a lazy singleton, not a lookup cache, and emits nothing.
- `Eviction` is raised when a size limit drops an entry and `Expiration` when a stale entry is found; the metric tag `darkpeak.functional.cache.eviction.reason` is `size` or `expired` for the same two cases.
- The function and provider run outside the cache lock and must support concurrent calls for different keys. A caller joining a load counts as a `MemoryHit`, even for a provider-only cache. Loads are shared per memoized delegate, not across processes.

API index: `Memoize`, `MemoizeResult`, `MemoizeOptions`, `ICacheProvider`, `CacheEvent`, `CacheEventKind`, `Func`, `FuncAsync`, `WithExpiration`, `WithMaxSize`, `WithCacheProvider`, `WithName`, `OnCacheEvent`, `Get`, `GetAsync`, `Set`, `SetAsync`, `Remove`, `RemoveAsync`
