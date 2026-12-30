using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace DarkPeak.Functional;

/// <summary>
/// The metrics emitted by memoized functions. Each call is guarded by <see cref="Instrument.Enabled"/>, so
/// nothing is computed or allocated while no listener is subscribed.
/// </summary>
internal static class CacheTelemetry
{
    private const string NameTag = "darkpeak.functional.cache.name";
    private const string ResultTag = "darkpeak.functional.cache.result";
    private const string LayerTag = "darkpeak.functional.cache.layer";
    private const string ReasonTag = "darkpeak.functional.cache.eviction.reason";

    private static readonly Counter<long> Requests = TelemetryHub.Meter.CreateCounter<long>(
        "darkpeak.functional.cache.requests",
        unit: "{request}",
        description: "Number of memoized function lookups, split into hits and misses.");

    private static readonly Counter<long> Evictions = TelemetryHub.Meter.CreateCounter<long>(
        "darkpeak.functional.cache.evictions",
        unit: "{eviction}",
        description: "Number of entries dropped from an in-memory cache because they expired or the cache was full.");

    internal static bool IsEnabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Requests.Enabled || Evictions.Enabled;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordHit(string? name, bool fromProvider)
    {
        if (Requests.Enabled)
            AddRequest(name, "hit", fromProvider ? "provider" : "memory");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordMiss(string? name)
    {
        if (Requests.Enabled)
            AddRequest(name, "miss", null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordEviction(string? name, bool expired)
    {
        if (Evictions.Enabled)
            AddEviction(name, expired ? "expired" : "size");
    }

    private static void AddRequest(string? name, string result, string? layer)
    {
        var tags = new TagList { { ResultTag, result } };
        if (layer is not null)
            tags.Add(LayerTag, layer);

        if (name is not null)
            tags.Add(NameTag, name);

        Requests.Add(1, tags);
    }

    private static void AddEviction(string? name, string reason)
    {
        var tags = new TagList { { ReasonTag, reason } };
        if (name is not null)
            tags.Add(NameTag, name);

        Evictions.Add(1, tags);
    }
}
