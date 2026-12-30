namespace DarkPeak.Functional.Storage;

/// <summary>
/// What a store knows about one object.
/// </summary>
/// <param name="Key">The object's key.</param>
/// <param name="Length">The size in bytes.</param>
/// <param name="LastModified">
/// When the object was last written, as the provider reports it. This is informational: clock and granularity differ
/// per provider and it must not be used to order writes or to tell which writer committed.
/// </param>
public sealed record ObjectInfo(StorageKey Key, long Length, DateTimeOffset LastModified);
