using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging;

/// <summary>
/// A <c>WithLogging</c> extension that logs what the cache of a memoized function does through an <see cref="ILogger"/>.
/// </summary>
/// <remarks>
/// <para>
/// Logging is added with <see cref="MemoizeOptions.OnCacheEvent"/>, so it composes with handlers you add yourself.
/// Only the overloads that take a <c>configure</c> callback can be logged, because they are the ones that
/// accept <see cref="MemoizeOptions"/>.
/// </para>
/// <para>
/// Hits and misses log at <see cref="LogLevel.Debug"/> (7 <c>CacheHit</c>, 8 <c>CacheMiss</c>). Entries dropped
/// because they expired or the cache was full log at <see cref="LogLevel.Information"/>
/// (9 <c>CacheEntryDropped</c>) with the reason. Name the cache with <see cref="MemoizeOptions.WithName"/>;
/// an unnamed cache logs as <c>unnamed</c>. Cache keys and values are never logged.
/// </para>
/// </remarks>
public static class MemoizeLoggingExtensions
{
    private const string Unnamed = "unnamed";

    /// <summary>
    /// Logs every cache hit, miss, expiration and eviction.
    /// </summary>
    /// <param name="options">The memoize options.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>New options that also log the cache events.</returns>
    public static MemoizeOptions WithLogging(this MemoizeOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        return options.OnCacheEvent(cacheEvent => Log(logger, cacheEvent));
    }

    private static void Log(ILogger logger, CacheEvent cacheEvent)
    {
        var name = cacheEvent.CacheName ?? Unnamed;

        switch (cacheEvent.Kind)
        {
            case CacheEventKind.MemoryHit:
                LogMessages.CacheHit(logger, name, "memory");
                break;
            case CacheEventKind.ProviderHit:
                LogMessages.CacheHit(logger, name, "provider");
                break;
            case CacheEventKind.Miss:
                LogMessages.CacheMiss(logger, name);
                break;
            case CacheEventKind.Expiration:
                LogMessages.CacheEntryDropped(logger, name, "expired");
                break;
            case CacheEventKind.Eviction:
                LogMessages.CacheEntryDropped(logger, name, "size");
                break;
        }
    }
}
