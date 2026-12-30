using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace DarkPeak.Functional;

/// <summary>
/// Abstraction for an external cache provider (e.g. Redis, SQL, etc.).
/// Implement this interface to plug a distributed cache into memoized functions.
/// The provider is responsible for its own serialization and transport concerns.
/// </summary>
public interface ICacheProvider<TKey, TValue>
{
    /// <summary>
    /// Attempts to retrieve a value from the cache.
    /// Returns Some if the key exists, None otherwise.
    /// </summary>
    Option<TValue> Get(TKey key);

    /// <summary>
    /// Attempts to retrieve a value from the cache asynchronously.
    /// Returns Some if the key exists, None otherwise.
    /// </summary>
    Task<Option<TValue>> GetAsync(TKey key);

    /// <summary>
    /// Stores a value in the cache with an optional expiration.
    /// </summary>
    void Set(TKey key, TValue value, TimeSpan? expiration);

    /// <summary>
    /// Stores a value in the cache asynchronously with an optional expiration.
    /// </summary>
    Task SetAsync(TKey key, TValue value, TimeSpan? expiration);

    /// <summary>
    /// Removes a value from the cache.
    /// </summary>
    void Remove(TKey key);

    /// <summary>
    /// Removes a value from the cache asynchronously.
    /// </summary>
    Task RemoveAsync(TKey key);
}

/// <summary>
/// Configuration options for memoized functions.
/// </summary>
public sealed record MemoizeOptions
{
    /// <summary>
    /// Time-to-live for cache entries. Null means entries never expire.
    /// </summary>
    public TimeSpan? Expiration { get; init; }

    /// <summary>
    /// Maximum number of entries in the cache. Null means unbounded.
    /// When the limit is reached, the least recently used entry is evicted.
    /// </summary>
    public int? MaxSize { get; init; }

    /// <summary>
    /// A fixed name that identifies the cache in metrics, logs and <see cref="CacheEvent"/>s. Null means unnamed.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// External cache provider for distributed caching. Null means memory-only.
    /// </summary>
    internal object? CacheProvider { get; init; }

    /// <summary>
    /// The combined handlers registered with <see cref="OnCacheEvent"/>.
    /// </summary>
    internal Action<CacheEvent>? CacheEventHandler { get; init; }

    /// <summary>
    /// Whether the in-memory L1 cache is enabled.
    /// True when MaxSize or Expiration is configured, or when no provider is set.
    /// </summary>
    internal bool UseMemoryCache => MaxSize.HasValue || Expiration.HasValue || CacheProvider is null;

    /// <summary>
    /// Sets the expiration time for cache entries.
    /// </summary>
    public MemoizeOptions WithExpiration(TimeSpan expiration) =>
        this with { Expiration = expiration };

    /// <summary>
    /// Sets the maximum number of entries in the cache (LRU eviction).
    /// </summary>
    public MemoizeOptions WithMaxSize(int maxSize)
    {
        if (maxSize < 1)
            throw new ArgumentOutOfRangeException(nameof(maxSize), "Must be at least 1.");

        return this with { MaxSize = maxSize };
    }

    /// <summary>
    /// Sets an external cache provider for distributed caching.
    /// When combined with MaxSize or Expiration, acts as L2 behind an in-memory L1.
    /// When used alone, all caching is delegated to the provider.
    /// </summary>
    public MemoizeOptions WithCacheProvider<TKey, TValue>(ICacheProvider<TKey, TValue> provider) =>
        this with { CacheProvider = provider };

    /// <summary>
    /// Names the cache. The name is added to the cache metrics as the <c>darkpeak.functional.cache.name</c> tag
    /// and is reported in every <see cref="CacheEvent"/>, so use a fixed value.
    /// </summary>
    /// <param name="name">The cache name.</param>
    public MemoizeOptions WithName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return this with { Name = name };
    }

    /// <summary>
    /// Adds a handler that is told about every cache hit, miss, expiration and eviction, for example to log them.
    /// Handlers are additive and run in registration order.
    /// </summary>
    /// <param name="handler">The handler to add.</param>
    /// <remarks>
    /// Handlers run on the calling thread after the cache has released its internal lock, so they may call back
    /// into the memoized function. They should be fast and must not throw, because an exception from a handler
    /// propagates to the caller of the memoized function.
    /// </remarks>
    public MemoizeOptions OnCacheEvent(Action<CacheEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        return this with { CacheEventHandler = CacheEventHandler + handler };
    }
}

/// <summary>
/// Provides factory methods to create memoized (cached) versions of functions.
/// Thread-safe. Supports TTL expiration and LRU eviction.
/// </summary>
public static class Memoize
{
    /// <summary>
    /// Memoizes a zero-argument function (lazy singleton).
    /// The function is called at most once; subsequent calls return the cached result.
    /// </summary>
    public static Func<TResult> Func<TResult>(Func<TResult> func)
    {
        var lazy = new Lazy<TResult>(func, LazyThreadSafetyMode.ExecutionAndPublication);
        return () => lazy.Value;
    }

    /// <summary>
    /// Memoizes a single-argument function with an unbounded, never-expiring cache.
    /// </summary>
    public static Func<T, TResult> Func<T, TResult>(Func<T, TResult> func) where T : notnull
    {
        var cache = new ConcurrentDictionary<T, TResult>();
        return arg =>
        {
            if (cache.TryGetValue(arg, out var cached))
            {
                CacheTelemetry.RecordHit(null, fromProvider: false);
                return cached;
            }

            CacheTelemetry.RecordMiss(null);
            return cache.GetOrAdd(arg, func);
        };
    }

    /// <summary>
    /// Memoizes a single-argument function with configurable options (TTL, max size, distributed cache).
    /// </summary>
    public static Func<T, TResult> Func<T, TResult>(
        Func<T, TResult> func,
        Func<MemoizeOptions, MemoizeOptions> configure) where T : notnull
    {
        var options = configure(new MemoizeOptions());
        var provider = options.CacheProvider as ICacheProvider<T, TResult>;
        var cache = new MemoizeCache<T, TResult>(options, provider);
        return arg => cache.GetOrAdd(arg, func);
    }

    /// <summary>
    /// Memoizes a two-argument function with an unbounded, never-expiring cache.
    /// </summary>
    public static Func<T1, T2, TResult> Func<T1, T2, TResult>(Func<T1, T2, TResult> func)
        where T1 : notnull where T2 : notnull
    {
        var cache = new ConcurrentDictionary<(T1, T2), TResult>();
        Func<(T1, T2), TResult> compute = key => func(key.Item1, key.Item2);
        return (a, b) =>
        {
            var key = (a, b);
            if (cache.TryGetValue(key, out var cached))
            {
                CacheTelemetry.RecordHit(null, fromProvider: false);
                return cached;
            }

            CacheTelemetry.RecordMiss(null);
            return cache.GetOrAdd(key, compute);
        };
    }

    /// <summary>
    /// Memoizes a two-argument function with configurable options (TTL, max size, distributed cache).
    /// </summary>
    public static Func<T1, T2, TResult> Func<T1, T2, TResult>(
        Func<T1, T2, TResult> func,
        Func<MemoizeOptions, MemoizeOptions> configure)
        where T1 : notnull where T2 : notnull
    {
        var options = configure(new MemoizeOptions());
        var provider = options.CacheProvider as ICacheProvider<(T1, T2), TResult>;
        var cache = new MemoizeCache<(T1, T2), TResult>(options, provider);
        return (a, b) => cache.GetOrAdd((a, b), key => func(key.Item1, key.Item2));
    }

    /// <summary>
    /// Memoizes an async single-argument function with an unbounded, never-expiring cache.
    /// Concurrent calls for the same key share the same Task (thundering-herd protection).
    /// </summary>
    public static Func<T, Task<TResult>> FuncAsync<T, TResult>(Func<T, Task<TResult>> func)
        where T : notnull
    {
        var cache = new ConcurrentDictionary<T, Lazy<Task<TResult>>>();
        Func<T, Lazy<Task<TResult>>> create = key =>
            new Lazy<Task<TResult>>(() => func(key), LazyThreadSafetyMode.ExecutionAndPublication);
        return arg =>
        {
            if (cache.TryGetValue(arg, out var existing))
            {
                CacheTelemetry.RecordHit(null, fromProvider: false);
                return existing.Value;
            }

            CacheTelemetry.RecordMiss(null);
            return cache.GetOrAdd(arg, create).Value;
        };
    }

    /// <summary>
    /// Memoizes an async single-argument function with configurable options (TTL, max size, distributed cache).
    /// Concurrent calls for the same key share the same Task (thundering-herd protection).
    /// </summary>
    public static Func<T, Task<TResult>> FuncAsync<T, TResult>(
        Func<T, Task<TResult>> func,
        Func<MemoizeOptions, MemoizeOptions> configure) where T : notnull
    {
        var options = configure(new MemoizeOptions());
        var provider = options.CacheProvider as ICacheProvider<T, TResult>;
        if (provider is not null)
        {
            var cache = new MemoizeCache<T, TResult>(options, provider);
            var loads = new SingleFlight<T, TResult>();
            return arg => cache.GetOrAddAsync(arg, loads, func, static value => value, static value => (true, value));
        }
        else
        {
            var cache = new MemoizeCache<T, Lazy<Task<TResult>>>(options, null);
            return arg => cache.GetOrAdd(
                arg,
                key => new Lazy<Task<TResult>>(() => func(key), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        }
    }
}

/// <summary>
/// Internal cache with TTL, LRU eviction, and optional external provider support.
/// </summary>
internal sealed class MemoizeCache<TKey, TValue> where TKey : notnull
{
    private readonly Dictionary<TKey, CacheEntry> _cache = new();
    private readonly LinkedList<TKey> _accessOrder = new();
    private readonly Dictionary<TKey, LinkedListNode<TKey>> _nodes = new();
    private readonly MemoizeOptions _options;
    private readonly ICacheProvider<TKey, TValue>? _provider;
    private readonly Lock _lock = new();
    private readonly string? _name;
    private readonly Action<CacheEvent>? _handler;

    internal MemoizeCache(MemoizeOptions options, ICacheProvider<TKey, TValue>? provider)
    {
        _options = options;
        _provider = provider;
        _name = options.Name;
        _handler = options.CacheEventHandler;
    }

    internal TValue GetOrAdd(TKey key, Func<TKey, TValue> factory)
    {
        var outcome = new CacheOutcome();
        try
        {
            lock (_lock)
            {
                return GetOrAddLocked(key, factory, ref outcome);
            }
        }
        finally
        {
            // Raised after the lock is released so that a handler can safely call back into the cache.
            Report(in outcome);
        }
    }

    private TValue GetOrAddLocked(TKey key, Func<TKey, TValue> factory, ref CacheOutcome outcome)
    {
        // L1: check in-memory cache
        if (TryGetFromMemory(key, ref outcome, out var existing))
            return existing;

        // L2: check external provider
        if (_provider is not null)
        {
            var fromProvider = _provider.Get(key);
            if (fromProvider is Some<TValue> some)
            {
                // Populate L1 from L2
                Store(key, some.Value, ref outcome);
                outcome.Lookup = CacheEventKind.ProviderHit;
                return some.Value;
            }
        }

        // Miss everywhere — compute
        outcome.Lookup = CacheEventKind.Miss;
        var value = factory(key);

        // Write to L1
        Store(key, value, ref outcome);

        // Write to L2
        _provider?.Set(key, value, _options.Expiration);

        return value;
    }

    // Concurrent misses for one key share a single load (provider read, function call and store), so the function
    // runs once. No lock is held while the provider or the function is awaited. A call that joins a load already
    // in flight counts as a memory hit, as it does for the async overloads without a provider.
    internal async Task<TResult> GetOrAddAsync<TResult>(
        TKey key,
        SingleFlight<TKey, TResult> loads,
        Func<TKey, Task<TResult>> compute,
        Func<TValue, TResult> fromCache,
        Func<TResult, (bool Cache, TValue Value)> toCache)
    {
        var outcome = new CacheOutcome();
        TValue? existing;
        bool hit;
        lock (_lock)
        {
            hit = TryGetFromMemory(key, ref outcome, out existing);
        }

        Report(in outcome);
        if (hit)
            return fromCache(existing!);

        var load = loads.RunAsync(key, k => LoadAsync(k, compute, fromCache, toCache), out var joined);
        if (joined)
            Report(new CacheOutcome { Lookup = CacheEventKind.MemoryHit });

        return await load;
    }

    private async Task<TResult> LoadAsync<TResult>(
        TKey key,
        Func<TKey, Task<TResult>> compute,
        Func<TValue, TResult> fromCache,
        Func<TResult, (bool Cache, TValue Value)> toCache)
    {
        // A load that finished between this call's lookup and the start of this load has already stored the value.
        var outcome = new CacheOutcome();
        TValue? existing;
        bool hit;
        lock (_lock)
        {
            hit = TryGetFromMemory(key, ref outcome, out existing);
        }

        if (hit)
        {
            Report(in outcome);
            return fromCache(existing!);
        }

        if (_provider is not null)
        {
            var fromProvider = await _provider.GetAsync(key);
            if (fromProvider is Some<TValue> some)
            {
                lock (_lock)
                {
                    Store(key, some.Value, ref outcome);
                }

                outcome.Lookup = CacheEventKind.ProviderHit;
                Report(in outcome);
                return fromCache(some.Value);
            }
        }

        // The miss is reported before computing, so it is counted even if the function throws.
        outcome.Lookup = CacheEventKind.Miss;
        Report(in outcome);
        outcome = default;

        var result = await compute(key);
        var (cache, value) = toCache(result);
        if (!cache)
            return result;

        lock (_lock)
        {
            Store(key, value, ref outcome);
        }

        Report(in outcome);

        if (_provider is not null)
            await _provider.SetAsync(key, value, _options.Expiration);

        return result;
    }

    /// <summary>
    /// Attempts to retrieve a value from the cache without computing it.
    /// Checks L1 (in-memory) and L2 (provider) caches.
    /// </summary>
    internal Option<TValue> TryGet(TKey key)
    {
        var outcome = new CacheOutcome();
        try
        {
            TValue? existing;
            bool hit;
            lock (_lock)
            {
                hit = TryGetFromMemory(key, ref outcome, out existing);
            }

            if (hit)
                return Option.Some(existing!);

            if (_provider is not null)
            {
                var fromProvider = _provider.Get(key);
                if (fromProvider is Some<TValue> some)
                {
                    lock (_lock)
                    {
                        Store(key, some.Value, ref outcome);
                    }

                    outcome.Lookup = CacheEventKind.ProviderHit;
                    return fromProvider;
                }
            }

            outcome.Lookup = CacheEventKind.Miss;
            return Option.None<TValue>();
        }
        finally
        {
            Report(in outcome);
        }
    }

    /// <summary>
    /// Adds a value to the cache unconditionally, writing to both L1 and L2.
    /// </summary>
    internal void Add(TKey key, TValue value)
    {
        var outcome = new CacheOutcome();
        lock (_lock)
        {
            Store(key, value, ref outcome);
        }

        Report(in outcome);

        _provider?.Set(key, value, _options.Expiration);
    }

    // Must be called with the lock held.
    private bool TryGetFromMemory(TKey key, ref CacheOutcome outcome, [MaybeNullWhen(false)] out TValue value)
    {
        if (_options.UseMemoryCache && _cache.TryGetValue(key, out var existing))
        {
            if (_options.Expiration is null ||
                existing.CreatedAt + _options.Expiration.Value > DateTimeOffset.UtcNow)
            {
                TouchAccessOrder(key);
                outcome.Lookup = CacheEventKind.MemoryHit;
                value = existing.Value;
                return true;
            }

            // Expired in L1 — remove
            RemoveFromMemory(key);
            outcome.Expired = true;
        }

        value = default;
        return false;
    }

    // Must be called with the lock held.
    private void Store(TKey key, TValue value, ref CacheOutcome outcome)
    {
        if (!_options.UseMemoryCache)
            return;

        _cache[key] = new CacheEntry(value, DateTimeOffset.UtcNow);
        TouchAccessOrder(key);
        outcome.Evicted += EvictIfNeeded();
    }

    // Must be called outside the lock. Cheap when nothing is listening and no handler is registered.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Report(in CacheOutcome outcome)
    {
        if (_handler is not null || CacheTelemetry.IsEnabled)
            ReportCore(in outcome);
    }

    private void ReportCore(in CacheOutcome outcome)
    {
        var name = _name;
        var handler = _handler;

        if (outcome.Expired)
        {
            CacheTelemetry.RecordEviction(name, expired: true);
            handler?.Invoke(new CacheEvent(name, CacheEventKind.Expiration));
        }

        if (outcome.Lookup is { } lookup)
        {
            if (lookup == CacheEventKind.Miss)
                CacheTelemetry.RecordMiss(name);
            else
                CacheTelemetry.RecordHit(name, fromProvider: lookup == CacheEventKind.ProviderHit);

            handler?.Invoke(new CacheEvent(name, lookup));
        }

        for (var i = 0; i < outcome.Evicted; i++)
        {
            CacheTelemetry.RecordEviction(name, expired: false);
            handler?.Invoke(new CacheEvent(name, CacheEventKind.Eviction));
        }
    }

    private void TouchAccessOrder(TKey key)
    {
        if (_nodes.TryGetValue(key, out var node))
            _accessOrder.Remove(node);

        _nodes[key] = _accessOrder.AddLast(key);
    }

    private void RemoveFromMemory(TKey key)
    {
        _cache.Remove(key);
        if (_nodes.Remove(key, out var node))
            _accessOrder.Remove(node);
    }

    private int EvictIfNeeded()
    {
        if (!_options.MaxSize.HasValue)
            return 0;

        var evicted = 0;
        while (_cache.Count > _options.MaxSize.Value && _accessOrder.First is not null)
        {
            RemoveFromMemory(_accessOrder.First.Value);
            evicted++;
        }

        return evicted;
    }

    private struct CacheOutcome
    {
        internal CacheEventKind? Lookup;
        internal bool Expired;
        internal int Evicted;
    }

    private readonly record struct CacheEntry(TValue Value, DateTimeOffset CreatedAt);
}
