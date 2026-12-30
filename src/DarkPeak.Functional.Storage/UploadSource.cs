using System.Runtime.ExceptionServices;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// For provider implementers: wraps the caller's stream for an upload. It hides seeking, so the provider handles any
/// input the same way, and it makes three things observable that an SDK would otherwise blur together:
/// <list type="bullet">
///   <item>an exception thrown by the caller's own stream is remembered (<see cref="SourceException"/>), so the
///   provider can rethrow it unchanged instead of reporting a storage failure. That includes an
///   <see cref="OperationCanceledException"/> the stream throws on its own while neither the caller's token nor the
///   token of the read is cancelled (a producer that timed out, say): it is the source's exception, not a request
///   to stop, and it must not be mistaken for a network timeout of the store;</item>
///   <item>a declared <c>contentLength</c> is enforced exactly: a source that is shorter, or longer, fails before the
///   last bytes are handed to the SDK (<see cref="LengthError"/>), so nothing is committed from a wrong length;</item>
///   <item>the number of bytes read is counted (<see cref="BytesRead"/>).</item>
/// </list>
/// The wrapped stream is never disposed or rewound.
/// </summary>
/// <example>
/// <code>
/// var source = new UploadSource(content, contentLength, cancellationToken);
/// try
/// {
///     await sdk.UploadAsync(source, cancellationToken);
///     if (source.VerifyComplete() is { } mismatch) { /* abort the upload */ return Failure(mismatch); }
/// }
/// catch (Exception ex)
/// {
///     source.ThrowIfSourceFailed();                         // the caller's own exception wins, cancellation included
///     if (source.LengthError is { } error) return Failure(error);
///     if (cancellationToken.IsCancellationRequested) throw; // only the caller's cancellation is rethrown here
///     return Failure(MapSdkError(ex));                      // an SDK network timeout is a failure, not a cancellation
/// }
/// </code>
/// </example>
public sealed class UploadSource : Stream
{
    private readonly Stream _inner;
    private readonly long? _declared;
    private readonly CancellationToken _cancellationToken;
    private long _read;
    private bool _endConfirmed;

    /// <summary>
    /// Wraps <paramref name="inner"/> for an upload.
    /// </summary>
    /// <param name="inner">The caller's stream, positioned where the bytes start.</param>
    /// <param name="contentLength">The exact number of bytes the stream will produce, when known.</param>
    /// <param name="cancellationToken">
    /// The token the caller gave the write. An <see cref="OperationCanceledException"/> from the stream while this
    /// token is cancelled is cancellation, so it is not recorded as the source's own failure. Pass it, or a source
    /// that throws <see cref="OperationCanceledException"/> by itself is still ignored.
    /// </param>
    public UploadSource(Stream inner, long? contentLength = null, CancellationToken cancellationToken = default)
    {
        _cancellationToken = cancellationToken;
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (!inner.CanRead)
        {
            throw new ArgumentException("The content stream must be readable.", nameof(inner));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(contentLength ?? 0, nameof(contentLength));
        _declared = contentLength;
    }

    /// <summary>
    /// Gets the declared content length, if the caller gave one. Use it to choose an upload strategy.
    /// </summary>
    public long? ContentLength => _declared;

    /// <summary>
    /// Gets the number of bytes handed out so far.
    /// </summary>
    public long BytesRead => Interlocked.Read(ref _read);

    /// <summary>
    /// Gets the exception the caller's stream threw, if it threw one. Cancellation is not recorded: an
    /// <see cref="OperationCanceledException"/> counts as cancellation only while the token of the read or the
    /// caller's token passed to the constructor is cancelled, and providers propagate that by examining their own
    /// token. One that the stream throws by itself with both tokens live is recorded like any other exception.
    /// </summary>
    public Exception? SourceException { get; private set; }

    /// <summary>
    /// Gets the <see cref="ValidationError"/> for a source whose length differs from the declared one, once seen.
    /// </summary>
    public ValidationError? LengthError { get; private set; }

    /// <summary>
    /// Rethrows the exception the caller's stream threw, with its original stack, or does nothing when it did not
    /// throw. Call it first when an upload fails, because SDKs wrap the exceptions their input stream throws.
    /// </summary>
    public void ThrowIfSourceFailed()
    {
        if (SourceException is { } exception)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
    }

    /// <summary>
    /// Checks, after the SDK reports success, that the declared length was met.
    /// </summary>
    /// <returns><c>null</c> when it was, or no length was declared; otherwise the <see cref="ValidationError"/>.</returns>
    public ValidationError? VerifyComplete()
    {
        if (LengthError is not null)
        {
            return LengthError;
        }

        if (_declared is { } declared && (!_endConfirmed || _read != declared))
        {
            LengthError = StorageErrors.ContentLengthMismatch(declared, $"{_read} bytes were read");
        }

        return LengthError;
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ThrowIfFailed();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        var limit = Limit(buffer.Length);
        if (limit == 0)
        {
            ConfirmEnd();
            return 0;
        }

        int got;
        try
        {
            got = _inner.Read(buffer[..limit]);
        }
        catch (Exception ex) when (Record(ex))
        {
            throw;
        }

        if (Account(got))
        {
            ConfirmEnd();
        }

        return got;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfFailed();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        var limit = Limit(buffer.Length);
        if (limit == 0)
        {
            await ConfirmEndAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        int got;
        try
        {
            got = await _inner.ReadAsync(buffer[..limit], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Record(ex, cancellationToken))
        {
            throw;
        }

        if (Account(got))
        {
            await ConfirmEndAsync(cancellationToken).ConfigureAwait(false);
        }

        return got;
    }

    private int Limit(int requested) =>
        _declared is { } declared ? (int)Math.Min(requested, declared - _read) : requested;

    // Records the source's own failures without catching them: the exception filter returns false. Cancellation is not the
    // source's failure, but an OperationCanceledException only is cancellation while a token it could stem from is
    // cancelled: one thrown with both tokens live (a producer that timed out) is the source's own exception.
    private bool Record(Exception exception, CancellationToken readToken = default)
    {
        if (exception is not OperationCanceledException
            || (!_cancellationToken.IsCancellationRequested && !readToken.IsCancellationRequested))
        {
            SourceException ??= exception;
        }

        return false;
    }

    // Counts what was read. Returns true when the declared length has just been served, so the end must be confirmed
    // before the bytes are handed on.
    private bool Account(int got)
    {
        if (got == 0)
        {
            if (_declared is { } declared && _read < declared)
            {
                throw Mismatch(declared, $"the source ended after {_read} bytes");
            }

            return false;
        }

        Interlocked.Add(ref _read, got);
        return _declared is { } total && _read == total && !_endConfirmed;
    }

    private void ConfirmEnd()
    {
        if (_endConfirmed || _declared is not { } declared)
        {
            return;
        }

        int probed;
        try
        {
            probed = _inner.ReadByte();
        }
        catch (Exception ex) when (Record(ex))
        {
            throw;
        }

        FinishConfirmation(declared, probed >= 0);
    }

    private async ValueTask ConfirmEndAsync(CancellationToken cancellationToken)
    {
        if (_endConfirmed || _declared is not { } declared)
        {
            return;
        }

        var probe = new byte[1];
        int probed;
        try
        {
            probed = await _inner.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Record(ex, cancellationToken))
        {
            throw;
        }

        FinishConfirmation(declared, probed > 0);
    }

    private void FinishConfirmation(long declared, bool hasMore)
    {
        if (hasMore)
        {
            throw Mismatch(declared, $"the source has more than {declared} bytes");
        }

        _endConfirmed = true;
    }

    private InvalidDataException Mismatch(long declared, string problem)
    {
        LengthError ??= StorageErrors.ContentLengthMismatch(declared, problem);
        return new InvalidDataException(LengthError.Message);
    }

    private void ThrowIfFailed()
    {
        ThrowIfSourceFailed();
        if (LengthError is not null)
        {
            throw new InvalidDataException(LengthError.Message);
        }
    }
}
