namespace DarkPeak.Functional.Storage;

/// <summary>
/// An opened object: its description and a stream over its bytes. Disposing it closes the stream and releases the
/// connection or file handle behind it, so always dispose it, also when reading fails. The stream throws
/// <see cref="StorageStreamException"/> when a read fails after the open succeeded.
/// </summary>
public sealed class ObjectContent : IAsyncDisposable
{
    private readonly IAsyncDisposable? _owner;
    private int _disposed;

    /// <summary>
    /// Creates the content. Providers call this; callers receive it from <see cref="IObjectStore.OpenReadAsync"/>.
    /// </summary>
    /// <param name="info">What the store knows about the object.</param>
    /// <param name="stream">A readable stream over the object's bytes. Wrap provider streams in a <see cref="StorageReadStream"/> so failures surface as <see cref="StorageStreamException"/>.</param>
    /// <param name="owner">Anything that must be disposed after the stream, such as a provider's download response.</param>
    public ObjectContent(ObjectInfo info, Stream stream, IAsyncDisposable? owner = null)
    {
        Info = info ?? throw new ArgumentNullException(nameof(info));
        Stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _owner = owner;
    }

    /// <summary>
    /// Gets what the store knows about the object.
    /// </summary>
    public ObjectInfo Info { get; }

    /// <summary>
    /// Gets the stream over the object's bytes. It is owned by this instance: do not dispose it separately.
    /// </summary>
    public Stream Stream { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_owner is not null)
            {
                await _owner.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
