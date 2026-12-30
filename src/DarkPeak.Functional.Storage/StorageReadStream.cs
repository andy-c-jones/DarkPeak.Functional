namespace DarkPeak.Functional.Storage;

/// <summary>
/// For provider implementers: wraps a provider's read stream so a failure after the object was opened surfaces as a
/// <see cref="StorageStreamException"/> carrying a mapped <see cref="StorageError"/>. Cancellation and exceptions the
/// mapper does not recognize are rethrown unchanged. Exceptions thrown by a consumer of the stream, such as the
/// destination of a copy, are never touched.
/// </summary>
public sealed class StorageReadStream : Stream
{
    private readonly Stream _inner;
    private readonly Func<Exception, StorageError?> _map;

    /// <summary>
    /// Wraps <paramref name="inner"/>.
    /// </summary>
    /// <param name="inner">The provider's stream. It is disposed with this wrapper.</param>
    /// <param name="map">Maps a provider exception to a <see cref="StorageError"/>, or returns <c>null</c> to leave it alone.</param>
    public StorageReadStream(Stream inner, Func<Exception, StorageError?> map)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _map = map ?? throw new ArgumentNullException(nameof(map));
    }

    /// <inheritdoc />
    public override bool CanRead => _inner.CanRead;

    /// <inheritdoc />
    public override bool CanSeek => _inner.CanSeek;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => _inner.Length;

    /// <inheritdoc />
    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        try
        {
            return _inner.Read(buffer);
        }
        catch (Exception ex) when (TryWrap(ex, out var wrapped))
        {
            throw wrapped;
        }
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (TryWrap(ex, out var wrapped))
        {
            throw wrapped;
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override ValueTask DisposeAsync() => _inner.DisposeAsync();

    private bool TryWrap(Exception exception, out StorageStreamException wrapped)
    {
        wrapped = null!;
        if (exception is OperationCanceledException or StorageStreamException)
        {
            return false;
        }

        var error = _map(exception);
        if (error is null)
        {
            return false;
        }

        wrapped = new StorageStreamException(error, exception);
        return true;
    }
}
