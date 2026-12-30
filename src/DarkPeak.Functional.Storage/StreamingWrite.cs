using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// Runs a writer callback against <see cref="IObjectStore.PutAsync"/> through a small bounded pipe: the callback
/// produces into the pipe while the store consumes from it, concurrently. The store's own handling of a failing
/// source stream is what guarantees nothing is published when the callback fails: the pipe is completed with the
/// callback's exception, so the store's read throws it and the upload is aborted.
/// </summary>
internal static class StreamingWrite
{
    // The callback runs at most this far ahead of the upload.
    private const int PauseWriterThreshold = 256 * 1024;
    private const int ResumeWriterThreshold = 64 * 1024;

    // The largest piece a single write hands to the pipe before flushing.
    private const int ChunkSize = 64 * 1024;

    internal static async Task<Result<Unit, Error>> RunAsync(
        IObjectStore store,
        StorageKey key,
        WriteMode mode,
        Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        var pipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: PauseWriterThreshold,
            resumeWriterThreshold: ResumeWriterThreshold,
            useSynchronizationContext: false));

        // Cancelled when the caller cancels, and when the store is done: either way the writer must stop producing.
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Set before the store's side of the pipe is closed, so a writer failure can tell whether the store had
        // already ended when it happened.
        var storeEnded = 0;

        // Started on the thread pool so a store that does synchronous work before its first await can never block
        // the callback from starting.
        var put = Task.Run(PutAsync, CancellationToken.None);

        Exception? writerFailure = null;
        var writerStopped = false;
        try
        {
            var writerStream = new PipeWriteStream(pipe.Writer);
            // On the thread pool, so a callback that blocks (a synchronous serializer writing to the stream) cannot
            // block the caller of WriteAsync.
            await Task.Run(() => write(writerStream, abandon.Token), CancellationToken.None).ConfigureAwait(false);
            writerStream.MarkFinished();
            await pipe.Writer.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            writerFailure = ex;
            writerStopped = Volatile.Read(ref storeEnded) != 0
                && !cancellationToken.IsCancellationRequested
                && IsStopSignal(ex);
            await pipe.Writer.CompleteAsync(ex).ConfigureAwait(false);
        }

        Result<Unit, Error>? result = null;
        Exception? putFailure = null;
        try
        {
            result = await put.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            putFailure = ex;
        }

        // The callback's own failure always wins, also when the store wrapped or reported what it saw on the pipe.
        // Only a writer that was stopped because the store had already ended defers to the store's outcome.
        if (writerFailure is not null && !writerStopped)
        {
            ExceptionDispatchInfo.Capture(writerFailure).Throw();
        }

        if (putFailure is not null)
        {
            ExceptionDispatchInfo.Capture(putFailure).Throw();
        }

        return result!;

        async Task<Result<Unit, Error>> PutAsync()
        {
            try
            {
                await using var source = pipe.Reader.AsStream(leaveOpen: true);
                return await store.PutAsync(key, source, mode, contentLength: null, abandon.Token).ConfigureAwait(false);
            }
            finally
            {
                // The store is done, having read everything or given up: stop the writer from producing more.
                Volatile.Write(ref storeEnded, 1);
                await pipe.Reader.CompleteAsync().ConfigureAwait(false);
                await abandon.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    // What a writer throws when it is stopped: our marker, a cancellation (it observed the token it was given), or
    // either of those wrapped by a serializer.
    private static bool IsStopSignal(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return true;
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(IsStopSignal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Thrown to the writer when the store stopped reading before the writer finished.
    /// </summary>
    internal sealed class WriteAbandonedException : OperationCanceledException
    {
        internal WriteAbandonedException()
            : base("The store stopped reading before the writer finished.")
        {
        }
    }

    /// <summary>
    /// The write-only stream handed to the callback.
    /// </summary>
    private sealed class PipeWriteStream(PipeWriter writer) : Stream
    {
        private bool _finished;

        internal void MarkFinished() => _finished = true;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => !_finished;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        // Every write is flushed to the store immediately, so there is nothing to flush.
        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        // A single large write is fed to the pipe one chunk at a time, flushing after each, so the pipe's pause
        // threshold applies inside the call instead of after the whole buffer was copied.
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_finished, this);
            while (!buffer.IsEmpty)
            {
                var chunk = Math.Min(buffer.Length, ChunkSize);
                writer.Write(buffer[..chunk]);
                buffer = buffer[chunk..];
                if (writer.FlushAsync().AsTask().GetAwaiter().GetResult().IsCompleted)
                {
                    throw new WriteAbandonedException();
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_finished, this);
            while (!buffer.IsEmpty)
            {
                var chunk = Math.Min(buffer.Length, ChunkSize);
                writer.Write(buffer.Span[..chunk]);
                buffer = buffer[chunk..];
                var flushed = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (flushed.IsCompleted)
                {
                    throw new WriteAbandonedException();
                }
            }
        }
    }
}
