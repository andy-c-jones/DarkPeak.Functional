using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Tests;

public class MemoizeShould
{
    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(10);

    // --- Zero-arg (lazy singleton) ---

    [Test]
    public async Task Memoize_ZeroArg_CallsFunctionOnce()
    {
        var callCount = 0;
        var memoized = Memoize.Func(() =>
        {
            callCount++;
            return 42;
        });

        var result1 = memoized();
        var result2 = memoized();

        await Assert.That(result1).IsEqualTo(42);
        await Assert.That(result2).IsEqualTo(42);
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task Memoize_ZeroArg_IsThreadSafe()
    {
        var callCount = 0;
        var memoized = Memoize.Func(() =>
        {
            Interlocked.Increment(ref callCount);
            return "hello";
        });

        var tasks = Enumerable.Range(0, 100).Select(_ => Task.Run(() => memoized())).ToArray();
        var results = await Task.WhenAll(tasks);

        await Assert.That(results.All(r => r == "hello")).IsTrue();
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task Memoize_ZeroArg_RetriesAfterAnException()
    {
        var calls = 0;
        var memoized = Memoize.Func(() => ++calls == 1 ? throw new InvalidOperationException() : calls);

        await Assert.That(() => memoized()).Throws<InvalidOperationException>();
        await Assert.That(memoized()).IsEqualTo(2);
        await Assert.That(memoized()).IsEqualTo(2);
    }

    // --- Single-arg (unbounded) ---

    [Test]
    public async Task Memoize_SingleArg_CachesPerKey()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, int>(x =>
        {
            callCount++;
            return x * 2;
        });

        var a = memoized(3);
        var b = memoized(3);
        var c = memoized(5);

        await Assert.That(a).IsEqualTo(6);
        await Assert.That(b).IsEqualTo(6);
        await Assert.That(c).IsEqualTo(10);
        await Assert.That(callCount).IsEqualTo(2); // 3 and 5
    }

    [Test]
    public async Task Memoize_SingleArg_DifferentKeysIndependent()
    {
        var memoized = Memoize.Func<string, int>(s => s.Length);

        await Assert.That(memoized("hi")).IsEqualTo(2);
        await Assert.That(memoized("hello")).IsEqualTo(5);
        await Assert.That(memoized("hi")).IsEqualTo(2);
    }

    // --- Two-arg (unbounded) ---

    [Test]
    public async Task Memoize_TwoArg_CachesPerKeyPair()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, int, int>((a, b) =>
        {
            callCount++;
            return a + b;
        });

        var r1 = memoized(1, 2);
        var r2 = memoized(1, 2);
        var r3 = memoized(2, 1);

        await Assert.That(r1).IsEqualTo(3);
        await Assert.That(r2).IsEqualTo(3);
        await Assert.That(r3).IsEqualTo(3);
        await Assert.That(callCount).IsEqualTo(2); // (1,2) and (2,1)
    }

    // --- TTL expiration ---

    [Test]
    public async Task Memoize_WithExpiration_RecomputesAfterTtl()
    {
        var callCount = 0;
        var memoized = Memoize.Func<string, int>(
            _ =>
            {
                callCount++;
                return callCount;
            },
            opts => opts.WithExpiration(TimeSpan.FromMilliseconds(300)));

        var first = memoized("key");
        await Assert.That(first).IsEqualTo(1);

        var cached = memoized("key");
        await Assert.That(cached).IsEqualTo(1);
        await Assert.That(callCount).IsEqualTo(1);

        await Task.Delay(1000);

        var recomputed = memoized("key");
        await Assert.That(recomputed).IsEqualTo(2);
        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task Memoize_WithExpiration_NonExpiredEntryReturnsCached()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, string>(
            x =>
            {
                callCount++;
                return $"val-{x}";
            },
            opts => opts.WithExpiration(TimeSpan.FromSeconds(10)));

        memoized(1);
        memoized(1);
        memoized(1);

        await Assert.That(callCount).IsEqualTo(1);
    }

    // --- Max size / LRU eviction ---

    [Test]
    public async Task Memoize_WithMaxSize_EvictsLeastRecentlyUsed()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, int>(
            x =>
            {
                callCount++;
                return x * 10;
            },
            opts => opts.WithMaxSize(2));

        memoized(1); // cache: [1]
        memoized(2); // cache: [1, 2]
        memoized(3); // cache should evict 1, now [2, 3]

        await Assert.That(callCount).IsEqualTo(3);

        // 2 and 3 should be cached
        memoized(2);
        memoized(3);
        await Assert.That(callCount).IsEqualTo(3);

        // 1 was evicted, should recompute
        memoized(1);
        await Assert.That(callCount).IsEqualTo(4);
    }

    [Test]
    public async Task Memoize_WithMaxSize_AccessRefreshesLru()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, int>(
            x =>
            {
                callCount++;
                return x;
            },
            opts => opts.WithMaxSize(2));

        memoized(1); // cache: [1]
        memoized(2); // cache: [1, 2]
        memoized(1); // access 1 again, refreshes LRU order: [2, 1]
        memoized(3); // should evict 2 (least recently used): [1, 3]

        await Assert.That(callCount).IsEqualTo(3); // 1, 2, 3

        // 1 should still be cached (was refreshed)
        memoized(1);
        await Assert.That(callCount).IsEqualTo(3);

        // 2 was evicted
        memoized(2);
        await Assert.That(callCount).IsEqualTo(4);
    }

    [Test]
    public void Memoize_WithMaxSize_ThrowsForInvalidSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MemoizeOptions().WithMaxSize(0));
    }

    // --- Async memoization ---

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task MemoizeAsync_SharesFaultsOrCancellationThenRetries(bool withOptions, bool cancel)
    {
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<int> Load(int _) => ++calls == 1 ? gate.Task : Task.FromResult(calls);
        var memoized = withOptions
            ? Memoize.FuncAsync<int, int>(Load, o => o.WithMaxSize(1))
            : Memoize.FuncAsync<int, int>(Load);

        var first = memoized(1);
        var joined = memoized(1);
        var failure = new InvalidOperationException("failed");
        using var source = new CancellationTokenSource();
        if (cancel)
        {
            source.Cancel();
            gate.SetCanceled(source.Token);
        }
        else
            gate.SetException(failure);

        foreach (var call in new[] { first, joined })
        {
            if (cancel)
            {
                var error = await Assert.That(() => call).Throws<OperationCanceledException>();
                await Assert.That(call.IsCanceled).IsTrue();
                await Assert.That(error?.CancellationToken).IsEqualTo(source.Token);
            }
            else
            {
                var error = await Assert.That(() => call).Throws<InvalidOperationException>();
                await Assert.That(error).IsSameReferenceAs(failure);
            }
        }

        await Assert.That(await memoized(1)).IsEqualTo(2);
        await Assert.That(await memoized(1)).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MemoizeAsync_RetriesWhenTheFactoryThrowsBeforeReturningATask(bool withOptions)
    {
        var calls = 0;
        Task<int> Load(int _) => ++calls == 1 ? throw new InvalidOperationException() : Task.FromResult(calls);
        var memoized = withOptions
            ? Memoize.FuncAsync<int, int>(Load, o => o.WithMaxSize(1))
            : Memoize.FuncAsync<int, int>(Load);

        var thrown = memoized(1);
        await Assert.That(() => thrown).Throws<InvalidOperationException>();
        await Assert.That(await memoized(1)).IsEqualTo(2);
    }

    [Test]
    public async Task MemoizeAsync_DoesNotCacheFailedLoadsOrEvictACompletedValueForThem()
    {
        var calls = 0;
        var memoized = Memoize.FuncAsync<int, int>(
            key => key == 1 ? Task.FromResult(++calls) : Task.FromException<int>(new InvalidOperationException()),
            o => o.WithMaxSize(1));

        await Assert.That(await memoized(1)).IsEqualTo(1);
        await Assert.That(() => memoized(2)).Throws<InvalidOperationException>();
        await Assert.That(await memoized(1)).IsEqualTo(1);
    }

    [Test]
    public async Task MemoizeAsync_OnlyCompletedValuesCompeteForTheLruSlot()
    {
        var gate = new TaskCompletionSource<int>();
        var calls = 0;
        var events = new List<CacheEventKind>();
        var memoized = Memoize.FuncAsync<int, int>(
            key => key == 1 ? gate.Task : Task.FromResult(++calls),
            o => o.WithMaxSize(1).OnCacheEvent(e => events.Add(e.Kind)));

        var slow = memoized(1);
        await Assert.That(await memoized(2)).IsEqualTo(1);
        var joined = memoized(1);
        gate.SetResult(7);

        await Assert.That(await slow).IsEqualTo(7);
        await Assert.That(await joined).IsEqualTo(7);
        await Assert.That(await memoized(1)).IsEqualTo(7);
        await Assert.That(events).IsEquivalentTo(
            [CacheEventKind.Miss, CacheEventKind.Miss, CacheEventKind.MemoryHit,
                CacheEventKind.Eviction, CacheEventKind.MemoryHit], CollectionOrdering.Matching);
    }

    [Test]
    public async Task MemoizeAsync_CachesPerKey()
    {
        var callCount = 0;
        var memoized = Memoize.FuncAsync<string, int>(async key =>
        {
            Interlocked.Increment(ref callCount);
            await Task.Delay(10);
            return key.Length;
        });

        var r1 = await memoized("hello");
        var r2 = await memoized("hello");
        var r3 = await memoized("hi");

        await Assert.That(r1).IsEqualTo(5);
        await Assert.That(r2).IsEqualTo(5);
        await Assert.That(r3).IsEqualTo(2);
        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task MemoizeAsync_ThunderingHerdProtection()
    {
        var callCount = 0;
        var memoized = Memoize.FuncAsync<string, int>(async key =>
        {
            Interlocked.Increment(ref callCount);
            await Task.Delay(50);
            return key.Length;
        });

        // Fire 50 concurrent calls for the same key
        var tasks = Enumerable.Range(0, 50)
            .Select(_ => Task.Run(() => memoized("test")))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        await Assert.That(results.All(r => r == 4)).IsTrue();
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task MemoizeAsync_WithExpiration_RecomputesAfterTtl()
    {
        var callCount = 0;
        var memoized = Memoize.FuncAsync<string, int>(
            async _ =>
            {
                callCount++;
                await Task.Yield();
                return callCount;
            },
            opts => opts.WithExpiration(TimeSpan.FromMilliseconds(300)));

        var first = await memoized("key");
        await Assert.That(first).IsEqualTo(1);

        await Task.Delay(1000);

        var second = await memoized("key");
        await Assert.That(second).IsEqualTo(2);
    }

    [Test]
    public async Task MemoizeAsync_WithMaxSize_EvictsOldEntries()
    {
        var callCount = 0;
        var memoized = Memoize.FuncAsync<int, int>(
            async x =>
            {
                callCount++;
                await Task.Yield();
                return x * 10;
            },
            opts => opts.WithMaxSize(2));

        await memoized(1);
        await memoized(2);
        await memoized(3); // evicts 1

        await Assert.That(callCount).IsEqualTo(3);

        await memoized(2); // cached
        await memoized(3); // cached
        await Assert.That(callCount).IsEqualTo(3);

        await memoized(1); // recomputed
        await Assert.That(callCount).IsEqualTo(4);
    }

    // --- Two-arg with options ---

    [Test]
    public async Task Memoize_TwoArg_WithExpiration_Works()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, int, int>(
            (a, b) =>
            {
                callCount++;
                return a + b;
            },
            opts => opts.WithExpiration(TimeSpan.FromMilliseconds(300)));

        memoized(1, 2);
        memoized(1, 2);
        await Assert.That(callCount).IsEqualTo(1);

        await Task.Delay(1000);

        memoized(1, 2);
        await Assert.That(callCount).IsEqualTo(2);
    }

    // --- Edge cases ---

    [Test]
    public async Task Memoize_SingleArg_HandlesNullReturnValues()
    {
        var callCount = 0;
        var memoized = Memoize.Func<string, string?>(
            _ =>
            {
                callCount++;
                return null;
            });

        var r1 = memoized("key");
        var r2 = memoized("key");

        await Assert.That(r1).IsNull();
        await Assert.That(r2).IsNull();
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task Memoize_SingleArg_WithOptions_HandlesNullReturnValues()
    {
        var callCount = 0;
        var memoized = Memoize.Func<string, string?>(
            _ =>
            {
                callCount++;
                return null;
            },
            opts => opts.WithMaxSize(10));

        var r1 = memoized("key");
        var r2 = memoized("key");

        await Assert.That(r1).IsNull();
        await Assert.That(r2).IsNull();
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task Memoize_SingleArg_ThreadSafe()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, int>(x =>
        {
            Interlocked.Increment(ref callCount);
            return x * 2;
        });

        var tasks = Enumerable.Range(0, 100)
            .Select(i => Task.Run(() => memoized(i % 10)))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        await Assert.That(callCount).IsEqualTo(10);
        await Assert.That(results.Where((_, i) => i % 10 == 0).All(r => r == 0)).IsTrue();
    }

    // --- Composability with functional types ---

    [Test]
    public async Task Memoize_WorksWithOptionReturningFunctions()
    {
        var callCount = 0;
        var memoized = Memoize.Func<int, Option<string>>(x =>
        {
            callCount++;
            return x > 0 ? Option.Some(x.ToString()) : Option.None<string>();
        });

        var some = memoized(5);
        var none = memoized(-1);
        var someCached = memoized(5);

        await Assert.That(some).IsTypeOf<Some<string>>();
        await Assert.That(none).IsTypeOf<None<string>>();
        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task Memoize_WorksWithResultReturningFunctions()
    {
        var callCount = 0;
        var memoized = Memoize.Func<string, Result<int, ValidationError>>(s =>
        {
            callCount++;
            return int.TryParse(s, out var n)
                ? Result.Success<int, ValidationError>(n)
                : Result.Failure<int, ValidationError>(new ValidationError { Message = "Not a number" });
        });

        var ok = memoized("42");
        var err = memoized("abc");
        var okCached = memoized("42");

        await Assert.That(ok.IsSuccess).IsTrue();
        await Assert.That(err.IsSuccess).IsFalse();
        await Assert.That(callCount).IsEqualTo(2);
    }

    // --- Distributed cache provider (sync) ---

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Memoize_SharesASynchronousExceptionAndRetriesOnlyOnTheNextCall(bool withProvider)
    {
        using var gate = new ContendedLoad();
        var failure = new InvalidOperationException("failed");
        var provider = new FakeCacheProvider<int, int>();
        var calls = 0;
        var memoized = Memoize.Func<int, int>(_ =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return calls;

            gate.Pause();
            throw failure;
        }, o => (withProvider ? o.WithCacheProvider(provider) : o.WithMaxSize(1)).OnCacheEvent(gate.Observe));

        foreach (var call in await gate.StartPair(() => memoized(1)))
        {
            var error = await Assert.That(() => call.WaitAsync(Safety)).Throws<InvalidOperationException>();
            await Assert.That(error).IsSameReferenceAs(failure);
        }

        await Assert.That(memoized(1)).IsEqualTo(2);
        await Assert.That(memoized(1)).IsEqualTo(2);
        if (withProvider)
        {
            await Assert.That(provider.GetCount).IsEqualTo(3);
            await Assert.That(provider.SetCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task MemoizeResult_SharesAnUncachedFailureAndOnlyWritesTheRetrySuccessToTheProvider()
    {
        using var gate = new ContendedLoad();
        var provider = new FakeCacheProvider<int, int>();
        var failure = Result.Failure<int, Error>(new ExternalServiceError { Message = "failed" });
        var calls = 0;
        var memoized = MemoizeResult.Func<int, int, Error>(_ =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return Result.Success<int, Error>(calls);

            gate.Pause();
            return failure;
        }, o => o.WithCacheProvider(provider).OnCacheEvent(gate.Observe));

        foreach (var call in await gate.StartPair(() => memoized(1)))
            await Assert.That(await call.WaitAsync(Safety)).IsSameReferenceAs(failure);

        await Assert.That(provider.SetCount).IsEqualTo(0);
        await Assert.That(memoized(1).GetValueOrThrow()).IsEqualTo(2);
        await Assert.That(memoized(1).GetValueOrThrow()).IsEqualTo(2);
        await Assert.That(provider.SetCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("factory")]
    [Arguments("get")]
    [Arguments("set")]
    public async Task Memoize_SlowLoadDoesNotBlockOtherHitsOrMisses(string stage)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Pause(int key, string operation)
        {
            if (key != 1 || operation != stage)
                return;

            entered.SetResult();
            release.Wait();
        }

        var provider = new FakeCacheProvider<int, int> { BeforeOperation = Pause };
        var memoized = Memoize.Func<int, int>(key =>
        {
            Pause(key, "factory");
            return key * 10;
        }, o => o.WithMaxSize(3).WithCacheProvider(provider));
        memoized(2);

        var slow = Task.Run(() => memoized(1));
        try
        {
            await entered.Task.WaitAsync(Safety);
            var other = Task.Run(() => (memoized(2), memoized(3)));
            await Assert.That(await other.WaitAsync(Safety)).IsEqualTo((20, 30));
            await Assert.That(provider.GetCount).IsEqualTo(stage == "get" ? 2 : 3);
        }
        finally
        {
            release.Set();
            await slow.WaitAsync(Safety);
        }
    }

    [Test]
    public async Task Memoize_WithProvider_DistributedOnly_CachesViaProvider()
    {
        var provider = new FakeCacheProvider<string, int>();
        var callCount = 0;
        var memoized = Memoize.Func<string, int>(
            key =>
            {
                callCount++;
                return key.Length;
            },
            opts => opts.WithCacheProvider(provider));

        var r1 = memoized("hello");
        var r2 = memoized("hello");
        var r3 = memoized("hi");

        await Assert.That(r1).IsEqualTo(5);
        await Assert.That(r2).IsEqualTo(5);
        await Assert.That(r3).IsEqualTo(2);
        await Assert.That(callCount).IsEqualTo(2);
        await Assert.That(provider.SetCount).IsEqualTo(2);
        await Assert.That(provider.GetCount).IsEqualTo(3); // first miss + hit + second miss
    }

    [Test]
    public async Task Memoize_WithProvider_L1AndL2_ServesFromMemoryFirst()
    {
        var provider = new FakeCacheProvider<string, int>();
        var callCount = 0;
        var memoized = Memoize.Func<string, int>(
            key =>
            {
                callCount++;
                return key.Length;
            },
            opts => opts
                .WithMaxSize(10)
                .WithCacheProvider(provider));

        memoized("hello"); // miss everywhere, compute, write L1 + L2
        memoized("hello"); // L1 hit, no provider call

        await Assert.That(callCount).IsEqualTo(1);
        await Assert.That(provider.SetCount).IsEqualTo(1);
        await Assert.That(provider.GetCount).IsEqualTo(1); // only the first miss checked L2
    }

    [Test]
    public async Task Memoize_WithProvider_L1Eviction_FallsBackToL2()
    {
        var provider = new FakeCacheProvider<int, int>();
        var callCount = 0;
        var memoized = Memoize.Func<int, int>(
            x =>
            {
                callCount++;
                return x * 10;
            },
            opts => opts
                .WithMaxSize(2)
                .WithCacheProvider(provider));

        memoized(1); // compute, L1=[1], L2=[1]
        memoized(2); // compute, L1=[1,2], L2=[1,2]
        memoized(3); // compute, evict 1 from L1, L1=[2,3], L2=[1,2,3]

        await Assert.That(callCount).IsEqualTo(3);

        // 1 was evicted from L1 but lives in L2
        var fromL2 = memoized(1);
        await Assert.That(fromL2).IsEqualTo(10);
        await Assert.That(callCount).IsEqualTo(3); // no recompute
    }

    [Test]
    public async Task Memoize_WithProvider_PassesExpirationToProvider()
    {
        var provider = new FakeCacheProvider<string, int>();
        var expiration = TimeSpan.FromMinutes(5);
        var memoized = Memoize.Func<string, int>(
            key => key.Length,
            opts => opts
                .WithExpiration(expiration)
                .WithCacheProvider(provider));

        memoized("test");

        await Assert.That(provider.LastSetExpiration).IsEqualTo(expiration);
    }

    [Test]
    public async Task Memoize_WithProvider_NoExpiration_PassesNullToProvider()
    {
        var provider = new FakeCacheProvider<string, int>();
        var memoized = Memoize.Func<string, int>(
            key => key.Length,
            opts => opts.WithCacheProvider(provider));

        memoized("test");

        await Assert.That(provider.LastSetExpiration).IsNull();
    }

    // --- Distributed cache provider (async) ---

    [Test]
    public async Task MemoizeAsync_WithProvider_CachesViaProvider()
    {
        var provider = new FakeCacheProvider<string, int>();
        var callCount = 0;
        var memoized = Memoize.FuncAsync<string, int>(
            async key =>
            {
                callCount++;
                await Task.Yield();
                return key.Length;
            },
            opts => opts.WithCacheProvider(provider));

        var r1 = await memoized("hello");
        var r2 = await memoized("hello");

        await Assert.That(r1).IsEqualTo(5);
        await Assert.That(r2).IsEqualTo(5);
        await Assert.That(callCount).IsEqualTo(1);
        await Assert.That(provider.AsyncSetCount).IsEqualTo(1);
    }

    [Test]
    public async Task MemoizeAsync_WithProvider_L1AndL2_ServesFromMemoryFirst()
    {
        var provider = new FakeCacheProvider<string, int>();
        var callCount = 0;
        var memoized = Memoize.FuncAsync<string, int>(
            async key =>
            {
                callCount++;
                await Task.Yield();
                return key.Length;
            },
            opts => opts
                .WithMaxSize(10)
                .WithCacheProvider(provider));

        await memoized("hello"); // miss, compute, write both
        await memoized("hello"); // L1 hit

        await Assert.That(callCount).IsEqualTo(1);
        await Assert.That(provider.AsyncGetCount).IsEqualTo(1); // only first miss checked L2
    }

    [Test]
    public async Task MemoizeAsync_WithProvider_L1Eviction_FallsBackToL2()
    {
        var provider = new FakeCacheProvider<int, int>();
        var callCount = 0;
        var memoized = Memoize.FuncAsync<int, int>(
            async x =>
            {
                callCount++;
                await Task.Yield();
                return x * 10;
            },
            opts => opts
                .WithMaxSize(2)
                .WithCacheProvider(provider));

        await memoized(1);
        await memoized(2);
        await memoized(3); // evicts 1 from L1

        await Assert.That(callCount).IsEqualTo(3);

        var fromL2 = await memoized(1); // L2 hit
        await Assert.That(fromL2).IsEqualTo(10);
        await Assert.That(callCount).IsEqualTo(3);
    }

    [Test]
    public async Task MemoizeAsync_WithProvider_PassesExpirationToProvider()
    {
        var provider = new FakeCacheProvider<string, int>();
        var expiration = TimeSpan.FromSeconds(30);
        var memoized = Memoize.FuncAsync<string, int>(
            async key =>
            {
                await Task.Yield();
                return key.Length;
            },
            opts => opts
                .WithExpiration(expiration)
                .WithCacheProvider(provider));

        await memoized("test");

        await Assert.That(provider.LastSetAsyncExpiration).IsEqualTo(expiration);
    }

    [Test]
    public async Task MemoizeAsync_WithProvider_RunsTheFunctionOnceForConcurrentMisses()
    {
        var provider = new FakeCacheProvider<string, int>();
        var calls = 0;
        var gate = new TaskCompletionSource<int>();
        var events = new List<CacheEventKind>();
        var memoized = Memoize.FuncAsync<string, int>(
            key =>
            {
                calls++;
                return key == "slow" ? gate.Task : Task.FromResult(key.Length);
            },
            opts => opts.WithCacheProvider(provider).OnCacheEvent(e => events.Add(e.Kind)));

        var first = memoized("slow");
        var second = memoized("slow");
        var otherKey = await memoized("ab");
        gate.SetResult(7);

        await Assert.That(await first).IsEqualTo(7);
        await Assert.That(await second).IsEqualTo(7);
        await Assert.That(otherKey).IsEqualTo(2);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(provider.AsyncGetCount).IsEqualTo(2);
        await Assert.That(provider.AsyncSetCount).IsEqualTo(2);
        await Assert.That(events).IsEquivalentTo(
            [CacheEventKind.Miss, CacheEventKind.MemoryHit, CacheEventKind.Miss], CollectionOrdering.Matching);
    }

    [Test]
    public async Task MemoizeAsync_WithProvider_SharesAnExceptionWithJoinedCallsWithoutCachingIt()
    {
        var provider = new FakeCacheProvider<string, int>();
        var calls = 0;
        var gate = new TaskCompletionSource<int>();
        var memoized = Memoize.FuncAsync<string, int>(
            _ => ++calls == 1 ? gate.Task : Task.FromResult(9),
            opts => opts.WithMaxSize(10).WithCacheProvider(provider));

        var first = memoized("k");
        var second = memoized("k");
        gate.SetException(new InvalidOperationException("boom"));

        await Assert.That(async () => await first).Throws<InvalidOperationException>();
        await Assert.That(async () => await second).Throws<InvalidOperationException>();
        await Assert.That(await memoized("k")).IsEqualTo(9);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(provider.AsyncSetCount).IsEqualTo(1);
    }

    [Test]
    public async Task MemoizeResultAsync_WithProvider_UsesTheAsyncProviderMethods()
    {
        var provider = new FakeCacheProvider<string, int>();
        var memoized = MemoizeResult.FuncAsync<string, int, Error>(
            key => Task.FromResult(Result.Success<int, Error>(key.Length)),
            opts => opts.WithCacheProvider(provider));

        await memoized("hello");
        await memoized("hello");

        await Assert.That(provider.AsyncGetCount).IsEqualTo(2);
        await Assert.That(provider.AsyncSetCount).IsEqualTo(1);
        await Assert.That(provider.GetCount + provider.SetCount).IsEqualTo(0);
    }

    // --- Two-arg with provider ---

    [Test]
    public async Task Memoize_TwoArg_WithProvider_CachesViaProvider()
    {
        var provider = new FakeCacheProvider<(int, int), int>();
        var callCount = 0;
        var memoized = Memoize.Func<int, int, int>(
            (a, b) =>
            {
                callCount++;
                return a + b;
            },
            opts => opts.WithCacheProvider(provider));

        var r1 = memoized(1, 2);
        var r2 = memoized(1, 2);
        var r3 = memoized(2, 1);

        await Assert.That(r1).IsEqualTo(3);
        await Assert.That(r2).IsEqualTo(3);
        await Assert.That(r3).IsEqualTo(3);
        await Assert.That(callCount).IsEqualTo(2);
        await Assert.That(provider.SetCount).IsEqualTo(2);
    }

    private sealed class ContendedLoad : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();

        public void Pause()
        {
            _entered.SetResult();
            _release.Wait();
        }

        public void Observe(CacheEvent e)
        {
            // The first computation cannot finish yet, so a hit proves a second caller joined it.
            if (e.Kind == CacheEventKind.MemoryHit)
                _joined.TrySetResult();
        }

        public async Task<Task<T>[]> StartPair<T>(Func<T> call)
        {
            var first = Task.Run(call);
            try
            {
                await _entered.Task.WaitAsync(Safety);
                var second = Task.Run(call);
                await _joined.Task.WaitAsync(Safety);
                return [first, second];
            }
            finally
            {
                _release.Set();
            }
        }

        public void Dispose() => _release.Dispose();
    }

    // --- Fake ICacheProvider for testing ---

    private sealed class FakeCacheProvider<TKey, TValue> : ICacheProvider<TKey, TValue> where TKey : notnull
    {
        private readonly Dictionary<TKey, TValue> _store = new();
        public Action<TKey, string>? BeforeOperation { get; init; }
        public int GetCount { get; private set; }
        public int SetCount { get; private set; }
        public int AsyncGetCount { get; private set; }
        public int AsyncSetCount { get; private set; }
        public TimeSpan? LastSetExpiration { get; private set; }
        public TimeSpan? LastSetAsyncExpiration { get; private set; }

        public Option<TValue> Get(TKey key)
        {
            BeforeOperation?.Invoke(key, "get");
            GetCount++;
            return _store.TryGetValue(key, out var value)
                ? Option.Some(value)
                : Option.None<TValue>();
        }

        public Task<Option<TValue>> GetAsync(TKey key)
        {
            AsyncGetCount++;
            Option<TValue> result = _store.TryGetValue(key, out var value)
                ? Option.Some(value)
                : Option.None<TValue>();
            return Task.FromResult(result);
        }

        public void Set(TKey key, TValue value, TimeSpan? expiration)
        {
            BeforeOperation?.Invoke(key, "set");
            SetCount++;
            LastSetExpiration = expiration;
            _store[key] = value;
        }

        public Task SetAsync(TKey key, TValue value, TimeSpan? expiration)
        {
            AsyncSetCount++;
            LastSetAsyncExpiration = expiration;
            _store[key] = value;
            return Task.CompletedTask;
        }

        public void Remove(TKey key) => _store.Remove(key);
        public Task RemoveAsync(TKey key) { _store.Remove(key); return Task.CompletedTask; }
    }
}
