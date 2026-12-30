# Memoize

The `Memoize` module provides function caching with support for TTL expiration, LRU eviction, and pluggable distributed cache providers.

## Basic Usage

Wrap any function to cache its results:

```csharp
var cachedParse = Memoize.Func<string, int>(int.Parse);

var a = cachedParse("42"); // computes
var b = cachedParse("42"); // cache hit — returns instantly
```

## Zero-Argument (Lazy Singleton)

```csharp
var loadConfig = Memoize.Func(() => LoadExpensiveConfig());

var config1 = loadConfig(); // computes once
var config2 = loadConfig(); // cached
```

Concurrent calls share one attempt. If it throws, the callers waiting for it see the exception and the next call tries again. The first successful value is kept for the lifetime of the delegate.

## Multi-Argument

Two-argument functions use `ValueTuple` as the cache key:

```csharp
var add = Memoize.Func<int, int, int>((a, b) => a + b);

add(1, 2); // computes
add(1, 2); // cache hit
add(2, 1); // different key, computes
```

## TTL Expiration

Cache entries automatically expire after a given duration:

```csharp
var lookup = Memoize.Func<string, UserProfile>(
    LoadUserProfile,
    opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));
```

## LRU Eviction

Limit the cache size with least-recently-used eviction:

```csharp
var compute = Memoize.Func<int, int>(
    ExpensiveCalculation,
    opts => opts.WithMaxSize(1000));
```

## Combined Options

TTL and LRU can be used together:

```csharp
var cached = Memoize.Func<string, ApiResponse>(
    FetchFromApi,
    opts => opts
        .WithExpiration(TimeSpan.FromMinutes(10))
        .WithMaxSize(500));
```

## Async Memoization

Async functions get thundering-herd protection — concurrent calls for the same key share a single in-flight computation, with or without a cache provider:

```csharp
var cachedFetch = Memoize.FuncAsync<string, ApiResponse>(
    FetchFromApiAsync);

// 50 concurrent calls for "key" → only one HTTP request
var tasks = Enumerable.Range(0, 50)
    .Select(_ => cachedFetch("key"));
var results = await Task.WhenAll(tasks);
```

With options:

```csharp
var cachedFetch = Memoize.FuncAsync<string, ApiResponse>(
    FetchFromApiAsync,
    opts => opts.WithExpiration(TimeSpan.FromSeconds(30)));
```

With or without a provider, callers that join a load receive its value, exception or cancellation. Cancellation leaves each caller's task canceled with the same token. If the function throws before returning a task, faults or is canceled, the next call tries again. Only completed values enter the cache, so a pending load cannot expire or evict another entry. The TTL starts when the value is stored.

`Memoize` treats a returned `Failure` like any other value. Use `MemoizeResult.Func` or `MemoizeResult.FuncAsync` to share a `Failure` with current callers but cache only `Success` values.

## Distributed Cache Support

Plug in any external cache by implementing `ICacheProvider<TKey, TValue>`. For a ready-made Redis implementation, see the [Redis](redis.md) documentation.

```csharp
public interface ICacheProvider<TKey, TValue>
{
    Option<TValue> Get(TKey key);
    Task<Option<TValue>> GetAsync(TKey key);
    void Set(TKey key, TValue value, TimeSpan? expiration);
    Task SetAsync(TKey key, TValue value, TimeSpan? expiration);
    void Remove(TKey key);
    Task RemoveAsync(TKey key);
}
```

### Distributed-Only

All caching delegated to the provider:

```csharp
var cached = Memoize.Func<string, UserProfile>(
    LoadUser,
    opts => opts.WithCacheProvider(new RedisCacheProvider<string, UserProfile>(db)));
```

### L1 Memory + L2 Distributed

Combine in-memory caching with a distributed provider for a two-tier strategy:

```csharp
var cached = Memoize.Func<string, UserProfile>(
    LoadUser,
    opts => opts
        .WithMaxSize(100)                        // L1: in-memory LRU
        .WithExpiration(TimeSpan.FromMinutes(5))  // TTL for both layers
        .WithCacheProvider(myRedisProvider));      // L2: distributed
```

**Read path:** L1 memory → L2 provider → compute (populate both)

**Write path:** Write to both L1 and L2

When an entry is evicted from L1 (LRU), it still lives in L2 and will be restored on next access.

### Async Distributed

```csharp
var cached = Memoize.FuncAsync<string, ApiResponse>(
    FetchFromApiAsync,
    opts => opts
        .WithExpiration(TimeSpan.FromSeconds(30))
        .WithCacheProvider(myProvider));
```

## Observing the Cache

Name a cache and subscribe to what it does with `WithName` and `OnCacheEvent`. This is available on every overload that takes a `configure` callback, for both `Memoize` and `MemoizeResult`:

```csharp
var prices = Memoize.Func<string, decimal>(
    LoadPrice,
    opts => opts
        .WithName("prices")
        .WithExpiration(TimeSpan.FromMinutes(5))
        .WithMaxSize(1000)
        .OnCacheEvent(e => metrics.Increment($"cache.{e.CacheName}.{e.Kind}")));
```

The handler receives a `CacheEvent` with the cache name and one of these kinds:

| `CacheEventKind` | When it is raised |
|------------------|-------------------|
| `MemoryHit` | The in-memory cache answered the lookup, or the call waited for a computation of the same key that was already in flight |
| `ProviderHit` | The in-memory cache missed and the external `ICacheProvider` answered, so the value was copied into memory |
| `Miss` | Nothing had the value, so the function ran |
| `Expiration` | An entry was dropped because it outlived `WithExpiration` (entries expire when they are next looked up) |
| `Eviction` | The least recently used entry was dropped because `WithMaxSize` was reached |

- Handlers are additive and run in registration order, like the policy hooks.
- Handlers run on the calling thread **after** the cache has released its internal lock, so a handler can call back into the memoized function. An exception from a handler propagates to the caller, so keep handlers fast and safe.
- Events carry the cache name and the kind only. Cache keys and values are never included, so they are safe to log and to use as metric tags.
- A single lookup can raise more than one event: for example an expired entry raises `Expiration` followed by `Miss`, and a miss that fills a full cache raises `Miss` followed by `Eviction`.
- `MemoizeResult` caches only successes, so a call whose function returns a failure raises `Miss` and is not stored; the next call raises `Miss` again and runs the function again. Calls that waited for that failed computation raise `MemoryHit` and receive the same failure.

Keyed memoized functions also feed the OpenTelemetry-compatible `darkpeak.functional.cache.requests` and `darkpeak.functional.cache.evictions` counters, tagged with the cache name when you set one. The overloads without a `configure` callback emit the same counters without a name, but have no options to attach a handler to. See [OpenTelemetry](telemetry.md#caches). To log the events, add `WithLogging(logger)` from the [Logging package](logging.md#logging-caches).

## Thread Safety

`Memoize` and `MemoizeResult` share one load per key **per memoized delegate**, synchronously and asynchronously. A distributed provider shares values, not in-flight work, across processes.

A slow function or provider call does not hold the cache lock, so hits and misses for other keys can proceed. Your function and provider must support concurrent calls for different keys. Synchronous calls for the same missing key wait for the shared load; use an async overload for asynchronous I/O.
