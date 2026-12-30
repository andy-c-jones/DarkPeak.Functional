using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.Tests;

public sealed class WriteAsyncShould
{
    private static readonly StorageKey Key = StorageKey.Parse("tests/object").GetValueOrThrow();

    /// <summary>A store whose put is a delegate, so a test decides how the store behaves.</summary>
    private sealed class ScriptedStore(Func<Stream, CancellationToken, Task<Result<Unit, Error>>> put) : IObjectStore
    {
        public Task<Result<Unit, Error>> PutAsync(
            StorageKey key, Stream content, WriteMode mode, long? contentLength = null, CancellationToken cancellationToken = default) =>
            put(content, cancellationToken);

        public Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(StoragePrefix prefix, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static readonly Result<Unit, Error> Done = Result.Success<Unit, Error>(Unit.Value);

    [Test]
    public async Task Hand_the_store_a_non_seekable_stream_with_no_declared_length()
    {
        Stream? seen = null;
        long? declared = 1;
        var store = new ScriptedStore(async (stream, _) =>
        {
            seen = stream;
            await ContractStreams.ReadAllAsync(stream);
            return Done;
        });
        var inner = new ScriptedLengthProbe(store, length => declared = length);

        await inner.WriteAsync(Key, WriteMode.CreateOnly, stream => stream.WriteAsync(ContractStreams.Bytes(10)).AsTask());

        await Assert.That(seen!.CanSeek).IsFalse();
        await Assert.That(declared).IsNull();
    }

    private sealed class ScriptedLengthProbe(IObjectStore inner, Action<long?> onLength) : IObjectStore
    {
        public Task<Result<Unit, Error>> PutAsync(
            StorageKey key, Stream content, WriteMode mode, long? contentLength = null, CancellationToken cancellationToken = default)
        {
            onLength(contentLength);
            return inner.PutAsync(key, content, mode, contentLength, cancellationToken);
        }

        public Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default) =>
            inner.OpenReadAsync(key, cancellationToken);

        public Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default) =>
            inner.FindAsync(key, cancellationToken);

        public Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(key, cancellationToken);

        public IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(StoragePrefix prefix, CancellationToken cancellationToken = default) =>
            inner.ListAsync(prefix, cancellationToken);
    }

    [Test]
    public async Task Deliver_every_byte_the_callback_writes_through_async_and_sync_writes()
    {
        byte[]? received = null;
        var store = new ScriptedStore(async (stream, _) =>
        {
            received = await ContractStreams.ReadAllAsync(stream);
            return Done;
        });
        var expected = ContractStreams.Bytes(700_000);

        await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
        {
            await stream.WriteAsync(expected.AsMemory(0, 300_000));
            stream.Write(expected, 300_000, 200_000);
            stream.Write(expected.AsSpan(500_000));
        });

        await Assert.That(received).IsEquivalentTo(expected);
    }

    [Test]
    public async Task Throw_the_callbacks_exception_and_not_publish_when_it_fails_after_writing()
    {
        var published = false;
        var store = new ScriptedStore(async (stream, _) =>
        {
            await ContractStreams.ReadAllAsync(stream);
            published = true;
            return Done;
        });
        var failure = new InvalidOperationException("broke halfway");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
            {
                await stream.WriteAsync(ContractStreams.Bytes(1_000_000));
                throw failure;
            }));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(published).IsFalse();
    }

    [Test]
    public async Task Keep_the_callbacks_exception_even_if_the_store_swallows_the_aborted_read()
    {
        // A store that reports its own failure after the pipe broke must not hide what the callback threw.
        var store = new ScriptedStore(async (stream, _) =>
        {
            try
            {
                await ContractStreams.ReadAllAsync(stream);
                return Done;
            }
            catch (Exception)
            {
                return Result.Failure<Unit, Error>(StorageErrors.Other("test", "read failed", isTransient: false));
            }
        });
        var failure = new FormatException("serializer failed");

        var thrown = await Assert.ThrowsAsync<FormatException>(async () =>
            await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
            {
                await stream.WriteAsync(ContractStreams.Bytes(100));
                throw failure;
            }));

        await Assert.That(thrown).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task Return_the_stores_failure_and_stop_a_writer_that_keeps_writing()
    {
        var conflict = Result.Failure<Unit, Error>(StorageErrors.Conflict(Key));
        var store = new ScriptedStore((_, _) => Task.FromResult(conflict));
        var chunk = ContractStreams.Bytes(64 * 1024);
        var iterations = 0;

        var result = await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
        {
            while (true)
            {
                iterations++;
                await stream.WriteAsync(chunk);
            }
        });

        await Assert.That(result).IsSameReferenceAs(conflict);
        await Assert.That(iterations).IsLessThan(10_000);
    }

    [Test]
    public async Task Hand_the_callback_a_token_that_is_cancelled_when_the_store_gives_up()
    {
        var store = new ScriptedStore((_, _) => Task.FromResult(Result.Failure<Unit, Error>(StorageErrors.Conflict(Key))));
        CancellationToken seen = default;

        var result = await store.WriteAsync(Key, WriteMode.CreateOnly, async (stream, token) =>
        {
            seen = token;
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        });

        await Assert.That(result.IsFailure).IsTrue();
        await Assert.That(seen.IsCancellationRequested).IsTrue();
    }

    [Test]
    public async Task Rethrow_an_exception_from_the_store()
    {
        var store = new ScriptedStore((_, _) => throw new UnauthorizedAccessException("denied by the OS"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
            {
                while (true)
                {
                    await stream.WriteAsync(ContractStreams.Bytes(1024));
                }
            }));
    }

    [Test]
    public async Task Propagate_the_callers_cancellation()
    {
        var store = new ScriptedStore(async (stream, token) =>
        {
            await ContractStreams.ReadAllAsync(stream, token);
            return Done;
        });
        using var cts = new CancellationTokenSource();

        var write = store.WriteAsync(Key, WriteMode.CreateOnly, async (stream, token) =>
        {
            await stream.WriteAsync(ContractStreams.Bytes(1024), token);
            await cts.CancelAsync();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        }, cts.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await write);
    }

    [Test]
    public async Task Keep_memory_bounded_when_the_store_is_slower_than_the_callback()
    {
        long produced = 0;
        long consumed = 0;
        long maxBacklog = 0;
        var reads = 0;
        var store = new ScriptedStore(async (stream, token) =>
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, token)) > 0)
            {
                Interlocked.Add(ref consumed, read);
                maxBacklog = Math.Max(maxBacklog, Interlocked.Read(ref produced) - Interlocked.Read(ref consumed));
                if (++reads % 8 == 0)
                {
                    await Task.Delay(1, token);
                }
            }

            return Done;
        });
        var chunk = ContractStreams.Bytes(48 * 1024);

        await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
        {
            for (var i = 0; i < 200; i++)
            {
                Interlocked.Add(ref produced, chunk.Length);
                await stream.WriteAsync(chunk);
            }
        });

        await Assert.That(Interlocked.Read(ref consumed)).IsEqualTo(200L * chunk.Length);
        // 200 chunks are ~9 MiB; the writer is held to a few hundred KiB ahead of the reader.
        await Assert.That(maxBacklog).IsLessThan(1024 * 1024);
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Keep_memory_bounded_for_one_huge_write_while_the_store_is_stalled(bool synchronous)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long consumed = 0;
        var store = new ScriptedStore(async (stream, token) =>
        {
            var buffer = new byte[16 * 1024];
            var read = await stream.ReadAsync(buffer, token);
            consumed += read;
            firstRead.TrySetResult();
            await gate.Task;
            while ((read = await stream.ReadAsync(buffer, token)) > 0)
            {
                consumed += read;
            }

            return Done;
        });
        var huge = new byte[64 * 1024 * 1024];

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var write = store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
        {
            if (synchronous)
            {
                stream.Write(huge);
            }
            else
            {
                await stream.WriteAsync(huge);
            }
        });
        await firstRead.Task;
        await Task.Delay(300);
        var allocatedWhileStalled = GC.GetTotalAllocatedBytes(precise: true) - before;
        var finishedWhileStalled = write.IsCompleted;
        gate.SetResult();
        await write;

        // The call is held back by the pipe's threshold, not buffered whole: a 64 MiB write allocates a few hundred KiB.
        await Assert.That(finishedWhileStalled).IsFalse();
        await Assert.That(allocatedWhileStalled).IsLessThan(16L * 1024 * 1024);
        await Assert.That(consumed).IsEqualTo(huge.Length);
    }

    [Test]
    public async Task Rethrow_the_callbacks_own_cancellation_even_when_the_store_reports_a_failure_for_it()
    {
        var store = new ScriptedStore(async (stream, _) =>
        {
            try
            {
                await ContractStreams.ReadAllAsync(stream);
                return Done;
            }
            catch (Exception ex)
            {
                return Result.Failure<Unit, Error>(StorageErrors.Other("test", ex.Message, isTransient: false));
            }
        });
        using var own = new CancellationTokenSource();

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
            {
                await stream.WriteAsync(ContractStreams.Bytes(100));
                await own.CancelAsync();
                own.Token.ThrowIfCancellationRequested();
            }));

        await Assert.That(thrown!.CancellationToken).IsEqualTo(own.Token);
    }

    [Test]
    public async Task Rethrow_the_callbacks_own_cancellation_when_the_store_wraps_it_in_another_exception()
    {
        var store = new ScriptedStore(async (stream, _) =>
        {
            try
            {
                await ContractStreams.ReadAllAsync(stream);
                return Done;
            }
            catch (Exception ex)
            {
                throw new IOException("the store wrapped the failure", ex);
            }
        });
        var failure = new OperationCanceledException("the callback gave up by itself");

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
            {
                await stream.WriteAsync(ContractStreams.Bytes(100));
                throw failure;
            }));

        await Assert.That(thrown).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task Return_the_stores_failure_when_a_serializer_wraps_the_stop_signal()
    {
        var conflict = Result.Failure<Unit, Error>(StorageErrors.Conflict(Key));
        var store = new ScriptedStore((_, _) => Task.FromResult(conflict));

        var result = await store.WriteAsync(Key, WriteMode.CreateOnly, async stream =>
        {
            try
            {
                while (true)
                {
                    await stream.WriteAsync(ContractStreams.Bytes(64 * 1024));
                }
            }
            catch (OperationCanceledException ex)
            {
                throw new InvalidOperationException("serialization failed", ex);
            }
        });

        await Assert.That(result).IsSameReferenceAs(conflict);
    }

    [Test]
    public async Task Fail_a_write_after_the_callback_has_finished()
    {
        Stream? leaked = null;
        var store = new ScriptedStore(async (stream, _) =>
        {
            await ContractStreams.ReadAllAsync(stream);
            return Done;
        });

        await store.WriteAsync(Key, WriteMode.CreateOnly, stream =>
        {
            leaked = stream;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await leaked!.WriteAsync(new byte[1]));
    }
}
