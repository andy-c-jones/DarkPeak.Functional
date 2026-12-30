using Microsoft.Extensions.Logging;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Logging.Tests;

public class MemoizeLoggingExtensionsShould
{
    [Test]
    public async Task Log_a_miss_then_a_hit_at_debug_with_the_cache_name()
    {
        var logger = new TestLogger();
        var memoized = Memoize.Func<int, int>(x => x * 2, o => o.WithName("prices").WithLogging(logger));

        memoized(1);
        memoized(1);

        await Assert.That(logger.Entries).Count().IsEqualTo(2);

        var miss = logger.Entries[0];
        await Assert.That(miss.Level).IsEqualTo(LogLevel.Debug);
        await Assert.That(miss.EventId.Id).IsEqualTo(8);
        await Assert.That(miss.EventId.Name).IsEqualTo("CacheMiss");
        await Assert.That(miss.Message).IsEqualTo("Cache prices miss");
        await Assert.That(miss.Properties["CacheName"]).IsEqualTo("prices");

        var hit = logger.Entries[1];
        await Assert.That(hit.Level).IsEqualTo(LogLevel.Debug);
        await Assert.That(hit.EventId.Id).IsEqualTo(7);
        await Assert.That(hit.EventId.Name).IsEqualTo("CacheHit");
        await Assert.That(hit.Message).IsEqualTo("Cache prices hit in the memory layer");
        await Assert.That(hit.Properties["CacheLayer"]).IsEqualTo("memory");
    }

    [Test]
    public async Task Log_an_eviction_as_information_with_the_reason()
    {
        var logger = new TestLogger();
        var memoized = Memoize.Func<int, int>(x => x, o => o.WithMaxSize(1).WithLogging(logger));

        memoized(1);
        memoized(2);

        var dropped = logger.Entries.Single(e => e.EventId.Id == 9);
        await Assert.That(dropped.Level).IsEqualTo(LogLevel.Information);
        await Assert.That(dropped.EventId.Name).IsEqualTo("CacheEntryDropped");
        await Assert.That(dropped.Message).IsEqualTo("Cache unnamed dropped an entry (size)");
        await Assert.That(dropped.Properties["CacheEvictionReason"]).IsEqualTo("size");
    }

    [Test]
    public async Task Log_an_expiration_before_the_miss_it_causes()
    {
        var logger = new TestLogger();
        var memoized = Memoize.Func<int, int>(
            x => x, o => o.WithExpiration(TimeSpan.FromMilliseconds(30)).WithLogging(logger));

        memoized(1);
        await Task.Delay(120);
        memoized(1);

        await Assert.That(logger.Entries.Select(e => e.EventId.Id))
            .IsEquivalentTo([8, 9, 8], CollectionOrdering.Matching);
        await Assert.That(logger.Entries[1].Properties["CacheEvictionReason"]).IsEqualTo("expired");
    }

    [Test]
    public async Task Log_provider_hits_with_the_provider_layer()
    {
        var provider = new StubProvider();
        var logger = new TestLogger();
        var memoized = Memoize.Func<int, int>(
            x => x, o => o.WithMaxSize(5).WithCacheProvider(provider).WithLogging(logger));

        memoized(1);

        await Assert.That(logger.Entries).Count().IsEqualTo(1);
        await Assert.That(logger.Entries[0].Message).IsEqualTo("Cache unnamed hit in the provider layer");
    }

    [Test]
    public async Task Never_log_keys_or_values_and_skip_debug_messages_when_the_level_is_off()
    {
        var logger = new TestLogger { MinimumLevel = LogLevel.Information };
        var memoized = Memoize.Func<string, string>(
            key => "secret-value", o => o.WithMaxSize(1).WithLogging(logger));

        memoized("secret-key");
        memoized("other-key");

        await Assert.That(logger.Entries).Count().IsEqualTo(1);
        await Assert.That(logger.Entries[0].EventId.Id).IsEqualTo(9);
        await Assert.That(logger.Entries.SelectMany(e => e.Properties.Values).Any(v => v is string s && s.Contains("secret")))
            .IsFalse();
    }

    [Test]
    public async Task Compose_with_the_callers_own_handler_in_registration_order()
    {
        var logger = new TestLogger();
        var seen = new List<string>();
        var memoized = Memoize.Func<int, int>(
            x => x,
            o => o.OnCacheEvent(_ => seen.Add($"user:{logger.Entries.Count}")).WithLogging(logger));

        memoized(1);

        // The caller's handler ran first, so the log entry did not exist yet.
        await Assert.That(seen).IsEquivalentTo(["user:0"], CollectionOrdering.Matching);
        await Assert.That(logger.Entries).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Reject_null_arguments()
    {
        await Assert.That(() => new MemoizeOptions().WithLogging(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => ((MemoizeOptions)null!).WithLogging(new TestLogger())).Throws<ArgumentNullException>();
    }

    private sealed class StubProvider : ICacheProvider<int, int>
    {
        public Option<int> Get(int key) => Option.Some(key * 10);

        public Task<Option<int>> GetAsync(int key) => Task.FromResult(Get(key));

        public void Set(int key, int value, TimeSpan? expiration)
        {
        }

        public Task SetAsync(int key, int value, TimeSpan? expiration) => Task.CompletedTask;

        public void Remove(int key)
        {
        }

        public Task RemoveAsync(int key) => Task.CompletedTask;
    }
}
