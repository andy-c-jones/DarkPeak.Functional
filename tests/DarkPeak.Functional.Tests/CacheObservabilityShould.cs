using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Tests;

// Caches share the static meter with the policies and pipelines, so these tests must not overlap with
// any other test that uses them while a listener is subscribed.
[NotInParallel]
public class CacheObservabilityShould
{
    private const string Requests = "darkpeak.functional.cache.requests";
    private const string Evictions = "darkpeak.functional.cache.evictions";
    private const string ResultTag = "darkpeak.functional.cache.result";
    private const string LayerTag = "darkpeak.functional.cache.layer";
    private const string NameTag = "darkpeak.functional.cache.name";
    private const string ReasonTag = "darkpeak.functional.cache.eviction.reason";

    private static Error Failed => new ExternalServiceError { Message = "service down" };

    #region Metrics

    [Test]
    public async Task Count_a_miss_then_a_memory_hit_for_the_unconfigured_overloads()
    {
        using var capture = new TelemetryCapture();
        var memoized = Memoize.Func<int, int>(x => x * 2);

        memoized(1);
        memoized(1);

        var requests = capture.For(Requests);
        await Assert.That(requests).Count().IsEqualTo(2);
        await Assert.That(requests[0].Unit).IsEqualTo("{request}");
        await Assert.That(requests[0].Tags[ResultTag]).IsEqualTo("miss");
        await Assert.That(requests[0].Tags.ContainsKey(LayerTag)).IsFalse();
        await Assert.That(requests[0].Tags.ContainsKey(NameTag)).IsFalse();
        await Assert.That(requests[1].Tags[ResultTag]).IsEqualTo("hit");
        await Assert.That(requests[1].Tags[LayerTag]).IsEqualTo("memory");
    }

    [Test]
    public async Task Count_hits_and_misses_for_two_argument_and_async_overloads()
    {
        using var capture = new TelemetryCapture();
        var two = Memoize.Func<int, int, int>((a, b) => a + b);
        var async = Memoize.FuncAsync<int, int>(x => Task.FromResult(x));

        two(1, 2);
        two(1, 2);
        await async(1);
        await async(1);

        var results = capture.For(Requests).Select(m => (string)m.Tags[ResultTag]!).ToList();
        await Assert.That(results).IsEquivalentTo(["miss", "hit", "miss", "hit"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Count_hits_and_misses_of_memoized_results_and_not_cache_failures()
    {
        using var capture = new TelemetryCapture();
        var calls = 0;
        var memoized = MemoizeResult.Func<int, int, Error>(x =>
            ++calls == 1 ? Result.Failure<int, Error>(Failed) : Result.Success<int, Error>(x));

        memoized(1); // fails, so it is not cached
        memoized(1); // runs again and succeeds
        memoized(1); // served from the cache

        var results = capture.For(Requests).Select(m => (string)m.Tags[ResultTag]!).ToList();
        await Assert.That(results).IsEquivalentTo(["miss", "miss", "hit"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Count_each_lookup_once_for_the_configured_result_cache()
    {
        using var capture = new TelemetryCapture();
        var memoized = MemoizeResult.Func<int, int, Error>(
            x => Result.Success<int, Error>(x), o => o.WithMaxSize(10).WithName("results"));

        memoized(1);
        memoized(1);

        var requests = capture.For(Requests);
        await Assert.That(requests).Count().IsEqualTo(2);
        await Assert.That(requests[0].Tags[ResultTag]).IsEqualTo("miss");
        await Assert.That(requests[0].Tags[NameTag]).IsEqualTo("results");
        await Assert.That(requests[1].Tags[ResultTag]).IsEqualTo("hit");
    }

    [Test]
    public async Task Tag_the_cache_name_and_report_provider_hits_separately_from_memory_hits()
    {
        var provider = new FakeCacheProvider<int, int>();
        provider.Set(1, 10, null);
        using var capture = new TelemetryCapture();
        var memoized = Memoize.Func<int, int>(
            x => x * 10, o => o.WithName("prices").WithMaxSize(5).WithCacheProvider(provider));

        memoized(1); // L2
        memoized(1); // L1
        memoized(2); // miss

        var requests = capture.For(Requests);
        await Assert.That(requests).Count().IsEqualTo(3);
        await Assert.That(requests.All(m => (string?)m.Tags[NameTag] == "prices")).IsTrue();
        await Assert.That(requests[0].Tags[ResultTag]).IsEqualTo("hit");
        await Assert.That(requests[0].Tags[LayerTag]).IsEqualTo("provider");
        await Assert.That(requests[1].Tags[LayerTag]).IsEqualTo("memory");
        await Assert.That(requests[2].Tags[ResultTag]).IsEqualTo("miss");
    }

    [Test]
    public async Task Count_a_size_eviction_when_the_cache_is_full()
    {
        using var capture = new TelemetryCapture();
        var memoized = Memoize.Func<int, int>(x => x, o => o.WithMaxSize(2).WithName("small"));

        memoized(1);
        memoized(2);
        memoized(3);

        var evictions = capture.For(Evictions);
        await Assert.That(evictions).Count().IsEqualTo(1);
        await Assert.That(evictions[0].Unit).IsEqualTo("{eviction}");
        await Assert.That(evictions[0].Tags[ReasonTag]).IsEqualTo("size");
        await Assert.That(evictions[0].Tags[NameTag]).IsEqualTo("small");
    }

    [Test]
    public async Task Count_an_expiration_when_an_entry_outlives_its_time_to_live()
    {
        using var capture = new TelemetryCapture();
        var memoized = Memoize.Func<int, int>(x => x, o => o.WithExpiration(TimeSpan.FromMilliseconds(30)));

        memoized(1);
        await Task.Delay(120);
        memoized(1);

        var evictions = capture.For(Evictions);
        await Assert.That(evictions).Count().IsEqualTo(1);
        await Assert.That(evictions[0].Tags[ReasonTag]).IsEqualTo("expired");
        await Assert.That(evictions[0].Tags.ContainsKey(NameTag)).IsFalse();
        await Assert.That(capture.For(Requests).Count(m => (string?)m.Tags[ResultTag] == "miss")).IsEqualTo(2);
    }

    #endregion

    #region Events

    [Test]
    public async Task Raise_events_for_misses_hits_and_evictions_in_order()
    {
        var events = new List<CacheEvent>();
        var memoized = Memoize.Func<int, int>(
            x => x, o => o.WithMaxSize(1).WithName("orders").OnCacheEvent(events.Add));

        memoized(1);
        memoized(1);
        memoized(2);

        await Assert.That(events.Select(e => e.Kind)).IsEquivalentTo(
            [CacheEventKind.Miss, CacheEventKind.MemoryHit, CacheEventKind.Miss, CacheEventKind.Eviction],
            CollectionOrdering.Matching);
        await Assert.That(events.All(e => e.CacheName == "orders")).IsTrue();
    }

    [Test]
    public async Task Raise_expiration_before_the_miss_it_causes()
    {
        var events = new List<CacheEventKind>();
        var memoized = Memoize.Func<int, int>(
            x => x, o => o.WithExpiration(TimeSpan.FromMilliseconds(30)).OnCacheEvent(e => events.Add(e.Kind)));

        memoized(1);
        await Task.Delay(120);
        memoized(1);

        await Assert.That(events).IsEquivalentTo(
            [CacheEventKind.Miss, CacheEventKind.Expiration, CacheEventKind.Miss], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Raise_provider_hit_then_memory_hit_and_leave_the_name_null_when_unnamed()
    {
        var provider = new FakeCacheProvider<int, int>();
        provider.Set(1, 10, null);
        var events = new List<CacheEvent>();
        var memoized = Memoize.Func<int, int>(
            x => x, o => o.WithMaxSize(5).WithCacheProvider(provider).OnCacheEvent(events.Add));

        memoized(1);
        memoized(1);

        await Assert.That(events.Select(e => e.Kind)).IsEquivalentTo(
            [CacheEventKind.ProviderHit, CacheEventKind.MemoryHit], CollectionOrdering.Matching);
        await Assert.That(events[0].CacheName).IsNull();
    }

    [Test]
    public async Task Raise_events_for_the_async_provider_path()
    {
        var provider = new FakeCacheProvider<int, int>();
        var events = new List<CacheEventKind>();
        var memoized = Memoize.FuncAsync<int, int>(
            x => Task.FromResult(x),
            o => o.WithMaxSize(5).WithCacheProvider(provider).OnCacheEvent(e => events.Add(e.Kind)));

        await memoized(1);
        await memoized(1);

        await Assert.That(events).IsEquivalentTo(
            [CacheEventKind.Miss, CacheEventKind.MemoryHit], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Run_every_handler_in_registration_order()
    {
        var order = new List<string>();
        var memoized = Memoize.Func<int, int>(
            x => x, o => o.OnCacheEvent(_ => order.Add("first")).OnCacheEvent(_ => order.Add("second")));

        memoized(1);

        await Assert.That(order).IsEquivalentTo(["first", "second"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Raise_events_after_the_cache_lock_is_released()
    {
        Func<int, int>? memoized = null;
        var reentered = false;
        var completed = false;
        memoized = Memoize.Func<int, int>(x => x, o => o.OnCacheEvent(_ =>
        {
            if (reentered)
                return;

            reentered = true;

            // Another thread can only get through if this thread is no longer holding the cache lock.
            completed = Task.Run(() => memoized!(1)).Wait(TimeSpan.FromSeconds(5));
        }));

        memoized(1);

        await Assert.That(completed).IsTrue();
    }

    [Test]
    public async Task Reject_a_blank_name_and_a_null_handler()
    {
        var options = new MemoizeOptions();

        await Assert.That(() => options.WithName(" ")).Throws<ArgumentException>();
        await Assert.That(() => options.OnCacheEvent(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Keep_memoization_working_without_a_listener_or_handler()
    {
        var calls = 0;
        var memoized = Memoize.Func<int, int>(x => { calls++; return x * 2; }, o => o.WithMaxSize(1));

        var first = memoized(2);
        var second = memoized(2);

        await Assert.That(first).IsEqualTo(4);
        await Assert.That(second).IsEqualTo(4);
        await Assert.That(calls).IsEqualTo(1);
    }

    #endregion

    private sealed class FakeCacheProvider<TKey, TValue> : ICacheProvider<TKey, TValue> where TKey : notnull
    {
        private readonly Dictionary<TKey, TValue> _store = [];

        public Option<TValue> Get(TKey key) =>
            _store.TryGetValue(key, out var value) ? Option.Some(value) : Option.None<TValue>();

        public Task<Option<TValue>> GetAsync(TKey key) => Task.FromResult(Get(key));

        public void Set(TKey key, TValue value, TimeSpan? expiration) => _store[key] = value;

        public Task SetAsync(TKey key, TValue value, TimeSpan? expiration)
        {
            Set(key, value, expiration);
            return Task.CompletedTask;
        }

        public void Remove(TKey key) => _store.Remove(key);

        public Task RemoveAsync(TKey key)
        {
            Remove(key);
            return Task.CompletedTask;
        }
    }
}
