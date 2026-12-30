namespace DarkPeak.Functional;

/// <summary>
/// The kind of event raised by a memoized function's cache. See <see cref="MemoizeOptions.OnCacheEvent"/>.
/// </summary>
public enum CacheEventKind
{
    /// <summary>
    /// A lookup was answered by the in-memory cache or joined a load already in progress.
    /// </summary>
    MemoryHit,

    /// <summary>
    /// A lookup missed the in-memory cache and was answered by the external <see cref="ICacheProvider{TKey, TValue}"/>.
    /// </summary>
    ProviderHit,

    /// <summary>
    /// A lookup found nothing in any layer, so the memoized function had to run.
    /// </summary>
    Miss,

    /// <summary>
    /// An entry was dropped from the in-memory cache because it outlived <see cref="MemoizeOptions.Expiration"/>.
    /// </summary>
    Expiration,

    /// <summary>
    /// The least recently used entry was dropped from the in-memory cache because <see cref="MemoizeOptions.MaxSize"/> was reached.
    /// </summary>
    Eviction,
}

/// <summary>
/// Describes something that happened in a memoized function's cache. Cache keys and values are deliberately
/// not included, so the event is safe to log and to use as a metric tag.
/// </summary>
/// <param name="CacheName">The name set with <see cref="MemoizeOptions.WithName"/>, or <see langword="null"/> when the cache is unnamed.</param>
/// <param name="Kind">What happened.</param>
public readonly record struct CacheEvent(string? CacheName, CacheEventKind Kind);
