using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.Tests;

public sealed class UploadSourceShould
{
    [Test]
    public async Task Pass_bytes_through_unchanged_and_never_dispose_the_inner_stream()
    {
        var data = ContractStreams.Bytes(50_000);
        var inner = new NonSeekableStream(data);
        var source = new UploadSource(inner);

        var read = await ContractStreams.ReadAllAsync(source);
        await source.DisposeAsync();

        await Assert.That(read).IsEquivalentTo(data);
        await Assert.That(source.BytesRead).IsEqualTo(data.Length);
        await Assert.That(source.VerifyComplete()).IsNull();
        await Assert.That(inner.IsDisposed).IsFalse();
        await Assert.That(source.CanSeek).IsFalse();
    }

    [Test]
    public async Task Accept_an_exact_declared_length_in_both_sync_and_async_reads()
    {
        var data = ContractStreams.Bytes(10_000);

        var async = await ContractStreams.ReadAllAsync(new UploadSource(new NonSeekableStream(data), data.Length));
        using var sync = new MemoryStream();
        new UploadSource(new NonSeekableStream(data), data.Length).CopyTo(sync);

        await Assert.That(async).IsEquivalentTo(data);
        await Assert.That(sync.ToArray()).IsEquivalentTo(data);
    }

    [Test]
    public async Task Accept_a_declared_length_of_zero_for_an_empty_source()
    {
        var source = new UploadSource(new MemoryStream(), 0);

        var read = await ContractStreams.ReadAllAsync(source);

        await Assert.That(read).IsEmpty();
        await Assert.That(source.VerifyComplete()).IsNull();
    }

    [Test]
    public async Task Fail_before_the_last_bytes_when_the_source_is_longer_than_declared()
    {
        var source = new UploadSource(new NonSeekableStream(ContractStreams.Bytes(1_000)), 600);
        var handedOut = 0L;

        var thrown = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            var buffer = new byte[256];
            int read;
            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                handedOut += read;
            }
        });

        await Assert.That(source.LengthError!.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(thrown!.Message).IsEqualTo(source.LengthError.Message);
        // The chunk that contains the final declared byte is never handed over, so an SDK cannot commit it.
        await Assert.That(handedOut).IsLessThan(600);
    }

    [Test]
    public async Task Fail_when_the_source_is_shorter_than_declared()
    {
        var source = new UploadSource(new NonSeekableStream(ContractStreams.Bytes(100)), 600);

        await Assert.ThrowsAsync<InvalidDataException>(async () => await ContractStreams.ReadAllAsync(source));

        await Assert.That(source.LengthError!.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(source.VerifyComplete()).IsSameReferenceAs(source.LengthError);
    }

    [Test]
    public async Task Detect_a_short_source_even_when_nobody_read_to_the_end()
    {
        var source = new UploadSource(new NonSeekableStream(ContractStreams.Bytes(100)), 600);
        var buffer = new byte[50];
        await source.ReadExactlyAsync(buffer);

        await Assert.That(source.VerifyComplete()).IsNotNull();
    }

    [Test]
    public async Task Remember_an_exception_from_the_callers_stream_and_rethrow_it_with_its_type()
    {
        var failure = new TimeoutException("the producer timed out");
        var source = new UploadSource(new FailingStream(1_000, failure));

        await Assert.ThrowsAsync<TimeoutException>(async () => await ContractStreams.ReadAllAsync(source));

        await Assert.That(source.SourceException).IsSameReferenceAs(failure);
        await Assert.ThrowsAsync<TimeoutException>(() => Task.Run(source.ThrowIfSourceFailed));
        // Once it failed it stays failed: an SDK retry cannot read past the error.
        await Assert.ThrowsAsync<TimeoutException>(async () => await source.ReadExactlyAsync(new byte[10]));
    }

    [Test]
    public async Task Not_treat_cancellation_as_a_source_failure()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var source = new UploadSource(new EndlessStream(1));

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await source.ReadExactlyAsync(new byte[10], cts.Token));

        await Assert.That(source.SourceException).IsNull();
    }

    [Test]
    public async Task Not_treat_an_exception_as_cancellation_just_because_it_is_an_operation_canceled_exception()
    {
        var failure = new TaskCanceledException("the producer's own request timed out");
        var source = new UploadSource(new FailingStream(1_000, failure), cancellationToken: CancellationToken.None);

        var thrown = await Assert.ThrowsAsync<TaskCanceledException>(async () => await ContractStreams.ReadAllAsync(source, CancellationToken.None));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(source.SourceException).IsSameReferenceAs(failure);
        await Assert.ThrowsAsync<TaskCanceledException>(() => Task.Run(source.ThrowIfSourceFailed));
    }

    [Test]
    public async Task Not_record_an_operation_canceled_exception_while_the_callers_token_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var source = new UploadSource(new FailingStream(1_000, new OperationCanceledException()), cancellationToken: cts.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await ContractStreams.ReadAllAsync(source, CancellationToken.None));
        await Assert.ThrowsAsync<OperationCanceledException>(() => Task.Run(() => source.CopyTo(Stream.Null)));

        await Assert.That(source.SourceException).IsNull();
    }

    [Test]
    public async Task Reject_a_stream_that_cannot_be_read_and_a_negative_length()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Task.Run(() => new UploadSource(new WriteOnlyStream())));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Task.Run(() => new UploadSource(new MemoryStream(), -1)));
    }

    private sealed class WriteOnlyStream : MemoryStream
    {
        public override bool CanRead => false;
    }
}

public sealed class StorageReadStreamShould
{
    [Test]
    public async Task Map_a_read_failure_to_a_storage_stream_exception_carrying_the_error()
    {
        var original = new IOException("connection reset");
        var stream = new StorageReadStream(
            new FailingStream(10, original),
            ex => StorageErrors.Other("test", ex.Message, isTransient: true));

        var thrown = await Assert.ThrowsAsync<StorageStreamException>(async () => await ContractStreams.ReadAllAsync(stream));

        await Assert.That(thrown!.Error.IsTransient).IsTrue();
        await Assert.That(thrown.Error.Provider).IsEqualTo("test");
        await Assert.That(thrown.InnerException).IsSameReferenceAs(original);
    }

    [Test]
    public async Task Leave_cancellation_and_unmapped_exceptions_alone()
    {
        var unmapped = new StorageReadStream(new FailingStream(0, new InvalidOperationException("bug")), _ => null);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var mapped = new StorageReadStream(new EndlessStream(1), _ => StorageErrors.Other("test", "x", isTransient: false));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await unmapped.ReadExactlyAsync(new byte[1]));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await mapped.ReadExactlyAsync(new byte[1], cts.Token));
    }

    [Test]
    public async Task Not_wrap_an_exception_thrown_by_the_destination_of_a_copy()
    {
        var stream = new StorageReadStream(new NonSeekableStream(ContractStreams.Bytes(100)), _ => StorageErrors.Other("test", "x", isTransient: false));

        await Assert.ThrowsAsync<NotSupportedException>(async () => await stream.CopyToAsync(new NonSeekableStream([])));
    }
}
