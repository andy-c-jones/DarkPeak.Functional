# Redis cache provider

Use when memoized functions must share a cache across processes or survive restarts. `RedisCacheProvider<TKey, TValue>` implements the core `ICacheProvider<TKey, TValue>` on StackExchange.Redis and plugs into `Memoize` and `MemoizeResult` via `WithCacheProvider`.

Add: `dotnet add package DarkPeak.Functional.Redis`

| Need | API | Notes |
|---|---|---|
| Create the provider | `new RedisCacheProvider<TKey, TValue>(IDatabase database, string keyPrefix = "", JsonSerializerOptions? jsonOptions = null)` | `TKey : notnull`. Redis key is `$"{keyPrefix}{key}"` (`ToString()`); values are System.Text.Json (default `JsonSerializerOptions.Default`) |
| Cache a `Result`-returning function | `MemoizeResult.FuncAsync<TKey, TValue, TError>(func, options => options.WithCacheProvider(provider))` | Caches only `Success`; failures are retried next call. Provider is typed on the success value `TValue` |
| Cache a plain function | `Memoize.FuncAsync<TKey, TValue>(func, options => ...)` | Caches whatever is returned, so use it only for functions that cannot fail |
| Add expiry | `options.WithExpiration(TimeSpan)` | Passed to Redis as the key TTL |
| Add an in-memory L1 | `options.WithMaxSize(int)` and/or `WithExpiration` | L1 (memory) first, then Redis (L2), then compute |
| Read, write, evict directly | `Get`/`GetAsync`, `Set`/`SetAsync`, `Remove`/`RemoveAsync` | `GetAsync` returns `Task<Option<TValue>>`; `SetAsync(key, value, TimeSpan? expiration)` |

```csharp
public static RedisCacheProvider<string, UserProfile> CreateProvider(IDatabase database) =>
    new(database, keyPrefix: "profiles:", jsonOptions: new JsonSerializerOptions(JsonSerializerDefaults.Web));

// L1 in-memory LRU in front of L2 Redis. The provider is typed on the success value, not on the Result.
public static Func<string, Task<Result<UserProfile, Error>>> CachedFetch(
    IProfileSource source, RedisCacheProvider<string, UserProfile> provider) =>
    MemoizeResult.FuncAsync<string, UserProfile, Error>(
        source.FetchAsync,
        options => options
            .WithMaxSize(1_000)
            .WithExpiration(TimeSpan.FromMinutes(10))
            .WithCacheProvider(provider));
```

```csharp
// Without expiration or a max size, Redis is the only cache.
public static Func<string, Task<Result<UserProfile, Error>>> RedisOnlyFetch(
    IProfileSource source, RedisCacheProvider<string, UserProfile> provider) =>
    MemoizeResult.FuncAsync<string, UserProfile, Error>(
        source.FetchAsync,
        options => options.WithCacheProvider(provider));

// Plain Memoize caches whatever the function returns, so reserve it for functions that cannot fail.
public static Func<string, Task<UserProfile>> CachedLoad(
    IProfileSource source, RedisCacheProvider<string, UserProfile> provider) =>
    Memoize.FuncAsync<string, UserProfile>(
        source.LoadAsync,
        options => options
            .WithExpiration(TimeSpan.FromMinutes(5))
            .WithCacheProvider(provider));
```

```csharp
public static class ProfileLookups
{
    public static Task<string> DisplayNameAsync(ICacheProvider<string, UserProfile> cache, string id) =>
        cache.GetAsync(id).Match(profile => profile.DisplayName, () => "unknown");

    public static Task EvictAsync(ICacheProvider<string, UserProfile> cache, string id) =>
        cache.RemoveAsync(id);
}
```

## Do not hand-roll

- `IDatabase.StringGetAsync` / `StringSetAsync` with manual `JsonSerializer` calls and a null check around memoized functions; use the provider.
- A `Dictionary` or `ConcurrentDictionary` cache around a function; use `Memoize` / `MemoizeResult`.
- A wrapper that caches `Result` values including failures; `MemoizeResult` caches only successes and de-duplicates concurrent in-flight calls for the same key.
- A custom `ICacheProvider` for Redis; this one already handles prefixes, JSON options and TTL.

## Gotchas

- The constructor default is `keyPrefix = ""` (not null). Set a prefix when the Redis instance is shared, and use the same prefix on every instance that should share entries.
- The provider's type arguments must match the memoized function's key and value types exactly. `WithCacheProvider` stores the provider as an `object` and a mismatched one is silently ignored (memory-only caching).
- With `WithCacheProvider` alone there is no L1 and, without `WithExpiration`, Redis entries get no TTL. Add `WithExpiration` unless entries should live until removed.
- A missing, null or empty Redis value (and a JSON value that deserializes to null) is `None`.
- `TKey` is turned into a string with `ToString()`; for custom key types override `ToString()` to produce a stable, unique string.
- Values must round-trip through System.Text.Json; use `JsonSerializerDefaults.Web` or a custom `JsonSerializerOptions` through the constructor when needed.
- The async memoized functions use `GetAsync`/`SetAsync` and run one computation per key at a time, so a cold key is loaded once per process, not once per concurrent request. The synchronous `Get`/`Set` serve only the synchronous `Func` overloads.
- `ICacheProvider` methods take no `CancellationToken`.

API index: `RedisCacheProvider`, `Get`, `GetAsync`, `Set`, `SetAsync`, `Remove`, `RemoveAsync`
