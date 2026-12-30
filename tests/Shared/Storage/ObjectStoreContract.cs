using System.Text.Json;

namespace DarkPeak.Functional.Storage.Tests.Shared;

/// <summary>
/// The behavior every <see cref="IObjectStore"/> has to show, whatever it stores into. A provider's test project
/// derives one class from it, supplies the store (and a <see cref="StorageContractProfile"/> where providers
/// legitimately differ) and gets every case. Provider-specific behavior, such as fault injection or denied access,
/// belongs in that provider's own tests.
/// </summary>
public abstract class ObjectStoreContract
{
    private readonly string _scope = Guid.NewGuid().ToString("N");

    /// <summary>Gets the store under test. Called by every test, so a provider can hand out one shared instance.</summary>
    protected abstract ValueTask<IObjectStore> GetStoreAsync();

    /// <summary>Gets what this provider legitimately does differently.</summary>
    protected virtual StorageContractProfile Profile => new();

    /// <summary>Gets a prefix that is unique to the running test.</summary>
    protected StoragePrefix TestPrefix =>
        StoragePrefix.Parse($"{StorageParity.Prefix.Value}contract/{_scope}/").GetValueOrThrow();

    /// <summary>Builds a key under <see cref="TestPrefix"/>.</summary>
    protected StorageKey Key(string tail = "object") => StorageKey.Parse(TestPrefix.Value + tail).GetValueOrThrow();

    private static Stream Source(byte[] data) => new NonSeekableStream(data);

    protected static async Task<T> Ok<T>(Task<Result<T, Error>> operation)
    {
        var result = await operation;
        return result is Success<T, Error>(var value)
            ? value
            : throw new InvalidOperationException($"Expected success, got {((Failure<T, Error>)result).Error}.");
    }

    protected static async Task<TError> Fails<T, TError>(Task<Result<T, Error>> operation)
        where TError : Error
    {
        var result = await operation;
        return result switch
        {
            Failure<T, Error>(TError error) => error,
            Failure<T, Error>(var other) => throw new InvalidOperationException($"Expected {typeof(TError).Name}, got {other}."),
            _ => throw new InvalidOperationException($"Expected {typeof(TError).Name}, got success."),
        };
    }

    private static async Task<byte[]> ReadAsync(IObjectStore store, StorageKey key) =>
        await Ok(store.ReadAsync(key, async content =>
            Result.Success<byte[], Error>(await ContractStreams.ReadAllAsync(content.Stream))));

    private static async Task<bool> ExistsAsync(IObjectStore store, StorageKey key) =>
        (await Ok(store.FindAsync(key))).IsSome;

    private static async Task<List<ObjectInfo>> ListAllAsync(IObjectStore store, StoragePrefix prefix)
    {
        var items = new List<ObjectInfo>();
        await foreach (var item in store.ListAsync(prefix))
        {
            items.Add(item is Success<ObjectInfo, Error>(var info)
                ? info
                : throw new InvalidOperationException($"Listing failed: {((Failure<ObjectInfo, Error>)item).Error}."));
        }

        return items;
    }

    // ----- Round trip and metadata

    [Test]
    public async Task Round_trip_returns_the_bytes_and_reports_their_length()
    {
        var store = await GetStoreAsync();
        var key = Key("report.json");
        var data = ContractStreams.Bytes(10_000);

        await Ok(store.PutAsync(key, new MemoryStream(data), WriteMode.CreateOnly));

        var info = (await Ok(store.FindAsync(key))).GetValueOrThrow();
        await Assert.That(info.Key).IsEqualTo(key);
        await Assert.That(info.Length).IsEqualTo(data.Length);
        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(data);
    }

    [Test]
    public async Task Round_trip_handles_an_empty_object()
    {
        var store = await GetStoreAsync();
        var key = Key("empty");

        await Ok(store.PutAsync(key, new MemoryStream(), WriteMode.CreateOnly));

        var info = (await Ok(store.FindAsync(key))).GetValueOrThrow();
        await Assert.That(info.Length).IsEqualTo(0L);
        await Assert.That((await ReadAsync(store, key)).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Put_leaves_the_callers_stream_open()
    {
        var store = await GetStoreAsync();
        var source = new NonSeekableStream(ContractStreams.Bytes(100));

        await Ok(store.PutAsync(Key(), source, WriteMode.CreateOnly));

        await Assert.That(source.IsDisposed).IsFalse();
    }

    // ----- Write modes

    [Test]
    public async Task Create_only_conflicts_on_a_taken_key_and_keeps_the_original()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var original = ContractStreams.Bytes(500, seed: 1);
        await Ok(store.PutAsync(key, Source(original), WriteMode.CreateOnly));

        var error = await Fails<Unit, ConflictError>(
            store.PutAsync(key, Source(ContractStreams.Bytes(700, seed: 2)), WriteMode.CreateOnly));

        await Assert.That(error.ConflictingResource).IsNotNull();
        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(original);
    }

    [Test]
    public async Task Replace_creates_a_missing_object_and_overwrites_an_existing_one()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var first = ContractStreams.Bytes(500, seed: 1);
        var second = ContractStreams.Bytes(900, seed: 2);

        await Ok(store.PutAsync(key, Source(first), WriteMode.Replace));
        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(first);

        await Ok(store.PutAsync(key, Source(second), WriteMode.Replace));
        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(second);
        await Assert.That((await Ok(store.FindAsync(key))).GetValueOrThrow().Length).IsEqualTo(second.Length);
    }

    [Test]
    public async Task Concurrent_create_only_has_exactly_one_winner()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var payloads = Enumerable.Range(0, 8).Select(i => ContractStreams.Bytes(2_000 + i, seed: (byte)(i + 1))).ToArray();
        using var go = new ManualResetEventSlim();

        var attempts = payloads
            .Select(payload => Task.Run(async () =>
            {
                go.Wait();
                return await store.PutAsync(key, Source(payload), WriteMode.CreateOnly);
            }))
            .ToArray();
        go.Set();
        var results = await Task.WhenAll(attempts);

        var winners = results.Count(r => r is Success<Unit, Error>);
        await Assert.That(winners).IsEqualTo(1);
        foreach (var loser in results.OfType<Failure<Unit, Error>>())
        {
            await Assert.That(loser.Error).IsTypeOf<ConflictError>();
        }

        var stored = await ReadAsync(store, key);
        await Assert.That(payloads.Count(p => p.AsSpan().SequenceEqual(stored))).IsEqualTo(1);
    }

    // ----- Missing objects and delete

    [Test]
    public async Task Missing_objects_are_not_found_and_not_errors_to_find_or_delete()
    {
        var store = await GetStoreAsync();
        var key = Key("missing");

        var open = await Fails<ObjectContent, NotFoundError>(store.OpenReadAsync(key));
        await Assert.That(open.ResourceType).IsNotNull();
        await Assert.That((await Ok(store.FindAsync(key))).IsNone).IsTrue();
        await Ok(store.DeleteAsync(key));
    }

    [Test]
    public async Task Delete_removes_the_object_and_is_idempotent()
    {
        var store = await GetStoreAsync();
        var key = Key();
        await Ok(store.PutAsync(key, Source(ContractStreams.Bytes(10)), WriteMode.CreateOnly));

        await Ok(store.DeleteAsync(key));
        await Ok(store.DeleteAsync(key));

        await Assert.That(await ExistsAsync(store, key)).IsFalse();
        await Fails<ObjectContent, NotFoundError>(store.OpenReadAsync(key));
    }

    [Test]
    public async Task A_deleted_key_can_be_created_again()
    {
        var store = await GetStoreAsync();
        var key = Key();
        await Ok(store.PutAsync(key, Source(ContractStreams.Bytes(10)), WriteMode.CreateOnly));
        await Ok(store.DeleteAsync(key));

        await Ok(store.PutAsync(key, Source(ContractStreams.Bytes(20)), WriteMode.CreateOnly));

        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(ContractStreams.Bytes(20));
    }

    // ----- Streams in

    [Test]
    public async Task Non_seekable_input_works_with_and_without_a_declared_length()
    {
        var store = await GetStoreAsync();
        var data = ContractStreams.Bytes(200_000);
        var undeclared = Key("undeclared");
        var declared = Key("declared");

        await Ok(store.PutAsync(undeclared, Source(data), WriteMode.CreateOnly));
        await Ok(store.PutAsync(declared, Source(data), WriteMode.CreateOnly, data.Length));

        await Assert.That(await ReadAsync(store, undeclared)).IsEquivalentTo(data);
        await Assert.That(await ReadAsync(store, declared)).IsEquivalentTo(data);
    }

    [Test]
    public async Task A_source_that_is_shorter_than_declared_publishes_nothing()
    {
        var store = await GetStoreAsync();
        var key = Key();

        var error = await Fails<Unit, ValidationError>(
            store.PutAsync(key, Source(ContractStreams.Bytes(1_000)), WriteMode.CreateOnly, contentLength: 5_000));

        await Assert.That(error.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    [Test]
    public async Task A_source_that_is_longer_than_declared_publishes_nothing()
    {
        var store = await GetStoreAsync();
        var key = Key();

        var error = await Fails<Unit, ValidationError>(
            store.PutAsync(key, Source(ContractStreams.Bytes(5_000)), WriteMode.CreateOnly, contentLength: 1_000));

        await Assert.That(error.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    [Test]
    public async Task A_wrong_declared_length_on_replace_keeps_the_old_value()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var original = ContractStreams.Bytes(300, seed: 1);
        await Ok(store.PutAsync(key, Source(original), WriteMode.CreateOnly));

        await Fails<Unit, ValidationError>(
            store.PutAsync(key, Source(ContractStreams.Bytes(500, seed: 2)), WriteMode.Replace, contentLength: 400));

        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(original);
    }

    [Test]
    public async Task A_large_upload_round_trips_without_loading_it_into_memory()
    {
        var store = await GetStoreAsync();
        var key = Key("large");
        var length = Profile.LargeUploadBytes;

        await Ok(store.PutAsync(key, new PatternStream(length), WriteMode.CreateOnly));

        await Assert.That((await Ok(store.FindAsync(key))).GetValueOrThrow().Length).IsEqualTo(length);
        var hash = await Ok(store.ReadAsync(key, async content =>
            Result.Success<string, Error>(await ContractStreams.HashAsync(content.Stream))));
        await Assert.That(hash).IsEqualTo(await PatternStream.HashOfAsync(length));
    }

    [Test]
    public async Task A_large_upload_with_a_declared_length_round_trips()
    {
        var store = await GetStoreAsync();
        var key = Key("large-declared");
        var length = Profile.LargeUploadBytes;

        await Ok(store.PutAsync(key, new PatternStream(length), WriteMode.CreateOnly, length));

        var hash = await Ok(store.ReadAsync(key, async content =>
            Result.Success<string, Error>(await ContractStreams.HashAsync(content.Stream))));
        await Assert.That(hash).IsEqualTo(await PatternStream.HashOfAsync(length));
    }

    [Test]
    public async Task A_failing_source_propagates_its_own_exception_and_publishes_nothing()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var failure = new InvalidOperationException("the source broke");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(key, new FailingStream(300_000, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    [Test]
    public async Task A_failing_source_on_replace_keeps_the_old_value()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var original = ContractStreams.Bytes(300);
        await Ok(store.PutAsync(key, Source(original), WriteMode.CreateOnly));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(key, new FailingStream(1_000, new InvalidOperationException()), WriteMode.Replace, contentLength: 2_000));

        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(original);
    }

    // A source that throws OperationCanceledException by itself (a producer that timed out, or an HttpClient with its own
    // timeout) while the caller's token is live is the source's exception: it propagates unchanged. It is neither a
    // network timeout of the store nor a cancellation by the caller.
    [Test]
    [Arguments(1_000L, -1L, false)]
    [Arguments(300_000L, 2_000_000L, false)]
    [Arguments(1_000L, -1L, true)]
    public async Task A_source_that_cancels_itself_propagates_its_own_exception_and_publishes_nothing(
        long bytesBeforeFailure, long declaredLength, bool taskCanceled)
    {
        var store = await GetStoreAsync();
        var key = Key();
        OperationCanceledException failure = taskCanceled
            ? new TaskCanceledException("the producer's own request timed out")
            : new OperationCanceledException("the producer gave up");

        var thrown = await Catch(() => store.PutAsync(
            key, new FailingStream(bytesBeforeFailure, failure), WriteMode.CreateOnly, declaredLength < 0 ? null : declaredLength));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    // The same beyond the first block or part, where a provider has already started its multipart upload.
    [Test]
    public async Task A_source_that_cancels_itself_after_the_first_block_propagates_its_own_exception_and_publishes_nothing()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var failure = new OperationCanceledException("the producer gave up");
        var bytes = Profile.LargeUploadBytes / 2;

        var unknown = await Catch(() => store.PutAsync(key, new FailingStream(bytes, failure), WriteMode.CreateOnly));
        var declared = await Catch(() => store.PutAsync(
            key, new FailingStream(bytes, failure), WriteMode.CreateOnly, Profile.LargeUploadBytes));

        await Assert.That(unknown).IsSameReferenceAs(failure);
        await Assert.That(declared).IsSameReferenceAs(failure);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Test]
    public async Task Cancelling_an_upload_propagates_and_publishes_nothing()
    {
        var store = await GetStoreAsync();
        var key = Key();
        using var cts = new CancellationTokenSource();
        var source = new EndlessStream(signalAfterBytes: 64 * 1024);

        var put = store.PutAsync(key, source, WriteMode.CreateOnly, cancellationToken: cts.Token);
        await source.Signalled;
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await put);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    [Test]
    public async Task An_already_cancelled_token_stops_every_operation()
    {
        var store = await GetStoreAsync();
        var key = Key();
        await Ok(store.PutAsync(key, Source(ContractStreams.Bytes(10)), WriteMode.CreateOnly));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.FindAsync(key, cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.OpenReadAsync(key, cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.DeleteAsync(key, cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await store.PutAsync(Key("other"), Source(ContractStreams.Bytes(10)), WriteMode.CreateOnly, cancellationToken: cts.Token));
        await Assert.That(await ExistsAsync(store, key)).IsTrue();
    }

    // ----- Streams out

    [Test]
    public async Task Open_read_streams_the_bytes_and_disposing_it_twice_is_harmless()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var data = ContractStreams.Bytes(50_000);
        await Ok(store.PutAsync(key, Source(data), WriteMode.CreateOnly));

        var content = await Ok(store.OpenReadAsync(key));
        var buffer = new byte[1000];
        var read = await content.Stream.ReadAsync(buffer);
        await content.DisposeAsync();
        await content.DisposeAsync();

        await Assert.That(read).IsGreaterThan(0);
        await Assert.That(buffer.AsSpan(0, read).ToArray()).IsEquivalentTo(data.AsSpan(0, read).ToArray());
        await Assert.That(content.Info.Length).IsEqualTo(data.Length);
    }

    [Test]
    public async Task Read_async_disposes_the_content_even_when_the_consumer_throws()
    {
        var store = await GetStoreAsync();
        var key = Key();
        await Ok(store.PutAsync(key, Source(ContractStreams.Bytes(100)), WriteMode.CreateOnly));
        Stream? seen = null;

        await Assert.ThrowsAsync<FormatException>(async () =>
            await store.ReadAsync<int>(key, content =>
            {
                seen = content.Stream;
                throw new FormatException("bad content");
            }));

        await Assert.That(seen!.CanRead).IsFalse();
    }

    [Test]
    public async Task Read_async_reports_a_missing_object_as_a_failure()
    {
        var store = await GetStoreAsync();

        await Fails<int, NotFoundError>(
            store.ReadAsync(Key("missing"), _ => Task.FromResult(Result.Success<int, Error>(1))));
    }

    // ----- WriteAsync callback

    [Test]
    public async Task Write_async_streams_a_serialized_value_into_the_store()
    {
        var store = await GetStoreAsync();
        var key = Key("report.json");
        var report = Enumerable.Range(0, 5_000).Select(i => new Row(i, $"row {i}")).ToList();

        await Ok(store.WriteAsync(
            key, WriteMode.CreateOnly, stream => JsonSerializer.SerializeAsync(stream, report)));

        var read = await Ok(store.ReadAsync(key, async content =>
            Result.Success<List<Row>, Error>((await JsonSerializer.DeserializeAsync<List<Row>>(content.Stream))!)));
        await Assert.That(read.Count).IsEqualTo(report.Count);
        await Assert.That(read[^1]).IsEqualTo(report[^1]);
    }

    [Test]
    public async Task Write_async_with_a_large_callback_stays_correct_through_the_bounded_buffer()
    {
        var store = await GetStoreAsync();
        var key = Key("large-callback");
        var length = Profile.LargeUploadBytes;

        await Ok(store.WriteAsync(key, WriteMode.CreateOnly, async stream =>
        {
            await using var pattern = new PatternStream(length);
            await pattern.CopyToAsync(stream);
        }));

        var hash = await Ok(store.ReadAsync(key, async content =>
            Result.Success<string, Error>(await ContractStreams.HashAsync(content.Stream))));
        await Assert.That(hash).IsEqualTo(await PatternStream.HashOfAsync(length));
    }

    [Test]
    public async Task Write_async_create_only_on_a_taken_key_returns_the_conflict()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var original = ContractStreams.Bytes(100);
        await Ok(store.PutAsync(key, Source(original), WriteMode.CreateOnly));

        await Fails<Unit, ConflictError>(store.WriteAsync(
            key, WriteMode.CreateOnly, stream => stream.WriteAsync(ContractStreams.Bytes(5_000)).AsTask()));

        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(original);
    }

    [Test]
    public async Task Write_async_publishes_nothing_when_the_callback_throws_before_writing()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var failure = new InvalidOperationException("nothing to write");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.WriteAsync(key, WriteMode.CreateOnly, _ => throw failure));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    [Test]
    public async Task Write_async_publishes_nothing_when_the_callback_throws_after_writing_bytes()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var failure = new InvalidOperationException("broke halfway");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.WriteAsync(key, WriteMode.CreateOnly, async stream =>
            {
                await stream.WriteAsync(ContractStreams.Bytes(2 * 1024 * 1024));
                throw failure;
            }));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    [Test]
    public async Task Write_async_keeps_the_old_value_when_a_replacing_callback_fails_after_writing_bytes()
    {
        var store = await GetStoreAsync();
        var key = Key();
        var original = ContractStreams.Bytes(400);
        await Ok(store.PutAsync(key, Source(original), WriteMode.CreateOnly));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.WriteAsync(key, WriteMode.Replace, async stream =>
            {
                await stream.WriteAsync(ContractStreams.Bytes(1024 * 1024));
                throw new InvalidOperationException("broke halfway");
            }));

        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(original);
    }

    [Test]
    public async Task Write_async_cancellation_propagates_and_publishes_nothing()
    {
        var store = await GetStoreAsync();
        var key = Key();
        using var cts = new CancellationTokenSource();
        var wroteSome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var write = store.WriteAsync(key, WriteMode.CreateOnly, async (stream, token) =>
        {
            var chunk = ContractStreams.Bytes(32 * 1024);
            while (true)
            {
                await stream.WriteAsync(chunk, token);
                wroteSome.TrySetResult();
                await Task.Delay(1, token);
            }
        }, cts.Token);
        await wroteSome.Task;
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await write);
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    // ----- Listing

    [Test]
    public async Task List_returns_the_objects_under_a_prefix_and_respects_segment_boundaries()
    {
        var store = await GetStoreAsync();
        foreach (var tail in new[] { "a/one", "a/two", "a/deep/three", "ab/other", "a-b" })
        {
            await Ok(store.PutAsync(Key(tail), Source(ContractStreams.Bytes(7)), WriteMode.CreateOnly));
        }

        var listed = await ListAllAsync(store, StoragePrefix.Parse(TestPrefix.Value + "a/").GetValueOrThrow());

        await Assert.That(listed.Select(i => i.Key.Value).Order().ToArray()).IsEquivalentTo(new[]
        {
            Key("a/deep/three").Value, Key("a/one").Value, Key("a/two").Value,
        }.Order().ToArray());
        await Assert.That(listed.All(i => i.Length == 7)).IsTrue();
    }

    [Test]
    public async Task List_of_an_empty_prefix_returns_nothing()
    {
        var store = await GetStoreAsync();

        var listed = await ListAllAsync(store, TestPrefix);

        await Assert.That(listed).IsEmpty();
    }

    [Test]
    public async Task List_reports_keys_that_were_deleted_no_more()
    {
        var store = await GetStoreAsync();
        await Ok(store.PutAsync(Key("keep"), Source(ContractStreams.Bytes(1)), WriteMode.CreateOnly));
        await Ok(store.PutAsync(Key("drop"), Source(ContractStreams.Bytes(1)), WriteMode.CreateOnly));
        await Ok(store.DeleteAsync(Key("drop")));

        var listed = await ListAllAsync(store, TestPrefix);

        await Assert.That(listed.Select(i => i.Key.Value).ToArray()).IsEquivalentTo(new[] { Key("keep").Value });
    }

    [Test]
    public async Task List_of_the_root_includes_the_objects_that_were_written()
    {
        var store = await GetStoreAsync();
        if (!Profile.IsolatedRoot)
        {
            Skip.Test("The store is shared, so the root is not asserted.");
        }

        await Ok(store.PutAsync(Key("rooted"), Source(ContractStreams.Bytes(3)), WriteMode.CreateOnly));

        var listed = await ListAllAsync(store, StoragePrefix.Root);

        await Assert.That(listed.Any(i => i.Key == Key("rooted"))).IsTrue();
    }

    [Test]
    public async Task List_returns_every_key_across_provider_pages()
    {
        var store = await GetStoreAsync();
        var count = Profile.ListPageKeys;
        var written = Enumerable.Range(0, count).Select(i => Key($"many/{i:D5}")).ToList();
        await Parallel.ForEachAsync(written, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (key, ct) =>
            await Ok(store.PutAsync(key, Source([1]), WriteMode.CreateOnly, cancellationToken: ct)));

        var listed = await ListAllAsync(store, StoragePrefix.Parse(TestPrefix.Value + "many/").GetValueOrThrow());

        await Assert.That(listed.Count).IsEqualTo(count);
        await Assert.That(listed.Select(i => i.Key.Value).Distinct().Count()).IsEqualTo(count);
    }

    [Test]
    public async Task Cancelling_a_listing_stops_it()
    {
        var store = await GetStoreAsync();
        var written = Enumerable.Range(0, Profile.ListPageKeys + 5).Select(i => Key($"many/{i:D5}")).ToList();
        await Parallel.ForEachAsync(written, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (key, ct) =>
            await Ok(store.PutAsync(key, Source([1]), WriteMode.CreateOnly, cancellationToken: ct)));
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in store.ListAsync(StoragePrefix.Parse(TestPrefix.Value + "many/").GetValueOrThrow(), cts.Token))
            {
                await cts.CancelAsync();
            }
        });
    }

    // ----- Keys

    public static IEnumerable<string> SpecialKeys() =>
    [
        "with space/and more.txt",
        "percent%20sign",
        "hash#fragment",
        "plus+and=equals&amp",
        "at@sign~tilde",
        "quotes'(parens)!$,;",
        "brackets[1]{2}^",
        "caf\u00e9/\u65e5\u672c\u8a9e/\ud83d\ude00.txt",
        "UPPER and lower",
        "dots.in.the.middle/.hidden",
    ];

    [Test]
    [MethodDataSource(nameof(SpecialKeys))]
    public async Task Special_characters_in_keys_round_trip_and_list_back_unchanged(string tail)
    {
        var store = await GetStoreAsync();
        var key = Key(tail);
        var data = ContractStreams.Bytes(64);

        await Ok(store.PutAsync(key, Source(data), WriteMode.CreateOnly));

        await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(data);
        await Assert.That((await Ok(store.FindAsync(key))).GetValueOrThrow().Key).IsEqualTo(key);
        var listed = await ListAllAsync(store, TestPrefix);
        await Assert.That(listed.Select(i => i.Key.Value).ToArray()).IsEquivalentTo(new[] { key.Value });
        await Ok(store.DeleteAsync(key));
        await Assert.That(await ExistsAsync(store, key)).IsFalse();
    }

    [Test]
    public async Task Keys_that_differ_only_by_case_are_different_objects_or_conflict_clearly()
    {
        var store = await GetStoreAsync();
        var lower = Key("case/name");
        var upper = Key("case/NAME");
        await Ok(store.PutAsync(lower, Source(ContractStreams.Bytes(10, seed: 1)), WriteMode.CreateOnly));

        var second = await store.PutAsync(upper, Source(ContractStreams.Bytes(20, seed: 2)), WriteMode.CreateOnly);

        // Case-sensitive stores keep both. A case-insensitive file system must not silently merge them: it conflicts.
        switch (second)
        {
            case Success<Unit, Error>:
                await Assert.That(await ReadAsync(store, lower)).IsEquivalentTo(ContractStreams.Bytes(10, seed: 1));
                await Assert.That(await ReadAsync(store, upper)).IsEquivalentTo(ContractStreams.Bytes(20, seed: 2));
                break;
            case Failure<Unit, Error>(ConflictError):
                await Assert.That(await ReadAsync(store, lower)).IsEquivalentTo(ContractStreams.Bytes(10, seed: 1));
                break;
            default:
                throw new InvalidOperationException($"Unexpected outcome: {second}.");
        }
    }

    [Test]
    public async Task A_key_and_a_longer_key_that_extends_it_behave_as_the_provider_documents()
    {
        var store = await GetStoreAsync();
        var file = Key("node");
        var nested = Key("node/child");
        await Ok(store.PutAsync(file, Source(ContractStreams.Bytes(5)), WriteMode.CreateOnly));

        var second = await store.PutAsync(nested, Source(ContractStreams.Bytes(6)), WriteMode.CreateOnly);

        if (Profile.EnforcesPrefixConflict)
        {
            await Assert.That(second is Failure<Unit, Error>(ConflictError)).IsTrue();
            await Assert.That(await ExistsAsync(store, nested)).IsFalse();
        }
        else
        {
            await Assert.That(second is Success<Unit, Error>).IsTrue();
            await Assert.That(await ReadAsync(store, file)).IsEquivalentTo(ContractStreams.Bytes(5));
            await Assert.That(await ReadAsync(store, nested)).IsEquivalentTo(ContractStreams.Bytes(6));
        }
    }

    [Test]
    public async Task A_key_that_is_a_prefix_of_an_existing_key_behaves_as_the_provider_documents()
    {
        var store = await GetStoreAsync();
        var nested = Key("tree/leaf");
        var parent = Key("tree");
        await Ok(store.PutAsync(nested, Source(ContractStreams.Bytes(6)), WriteMode.CreateOnly));

        var second = await store.PutAsync(parent, Source(ContractStreams.Bytes(5)), WriteMode.CreateOnly);

        if (Profile.EnforcesPrefixConflict)
        {
            await Assert.That(second is Failure<Unit, Error>(ConflictError)).IsTrue();
            await Assert.That(await ReadAsync(store, nested)).IsEquivalentTo(ContractStreams.Bytes(6));
        }
        else
        {
            await Assert.That(second is Success<Unit, Error>).IsTrue();
            await Assert.That(await ReadAsync(store, parent)).IsEquivalentTo(ContractStreams.Bytes(5));
        }
    }

    [Test]
    public async Task Opening_or_finding_a_prefix_is_not_found()
    {
        var store = await GetStoreAsync();
        await Ok(store.PutAsync(Key("dir/file"), Source(ContractStreams.Bytes(1)), WriteMode.CreateOnly));

        await Assert.That((await Ok(store.FindAsync(Key("dir")))).IsNone).IsTrue();
        await Fails<ObjectContent, NotFoundError>(store.OpenReadAsync(Key("dir")));
        await Ok(store.DeleteAsync(Key("dir")));
        await Assert.That(await ExistsAsync(store, Key("dir/file"))).IsTrue();
    }

    private sealed record Row(int Id, string Text);
}
