namespace DarkPeak.Functional.Redis;

/// <summary>Configuration for the shared Redis connection and cache key namespace.</summary>
public sealed class FunctionalRedisCacheOptions
{
    /// <summary>Gets or sets the StackExchange.Redis connection string.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>Gets or sets the prefix prepended to every cache key.</summary>
    public string KeyPrefix { get; set; } = "";

    /// <summary>Gets or sets the default TTL used when a memoizer does not supply an expiration.</summary>
    public TimeSpan? DefaultTtl { get; set; }
}
