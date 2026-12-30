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

        // Started on the thread pool so a store that does synchronous work before its first await can never block
        // the callback from starting.
        var put = Task.Run(PutAsync, CancellationToken.None);

        Exception? writerFailure = null;
        try
        {
            var writerStream = new PipeWriteStream(pipe.Writer);
            await write(writerStream, abandon.Token).ConfigureAwait(false);
            writerStream.MarkFinished();
            await pipe.Writer.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            writerFailure = ex;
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

        // The caller's own failure always wins; only a writer that was stopped because the store gave up (or the
        // caller cancelled) defers to the store's outcome.
        if (writerFailure is not null && !WasStopped(writerFailure))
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
                await pipe.Reader.CompleteAsync().ConfigureAwait(false);
                await abandon.CancelAsync().ConfigureAwait(false);
            }
        }

        bool WasStopped(Exception exception) =>
            exception is WriteAbandonedException
            || (exception is OperationCanceledException && abandon.IsCancellationRequested && !cancellationToken.IsCancellationRequested);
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

        public override void Write(ReadOnlySpan<byte> buffer) =>
            WriteAsync(buffer.ToArray(), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_finished, this);
            if (buffer.IsEmpty)
            {
                return;
            }

            var flushed = await writer.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (flushed.IsCompleted)
            {
                throw new WriteAbandonedException();
            }
        }
    }
}
