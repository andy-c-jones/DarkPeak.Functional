namespace DarkPeak.Functional.Storage;

/// <summary>
/// A small key-based object store: whole objects addressed by a flat <see cref="StorageKey"/>, with streaming reads
/// and writes. It is the common ground of a local directory, Azure Blob Storage and Amazon S3, so it deliberately has
/// no append, in-place update, rename or locking.
/// </summary>
/// <remarks>
/// <para>
/// Every operation returns a <c>Result</c>. Caller cancellation is the exception: it propagates as
/// <see cref="OperationCanceledException"/> and is never turned into a failure. So are exceptions thrown by the
/// caller's own source stream or callback: they propagate unchanged and are never reported as a storage outage. That
/// includes an <see cref="OperationCanceledException"/> the source throws by itself while the caller's token is not
/// cancelled (a producer that timed out, say): it is the source's exception, neither a cancellation by the caller nor a
/// timeout of the store. A request to the service that times out is a <see cref="TimeoutError"/> failure.
/// </para>
/// <para>
/// Implementations are thread-safe and meant to be shared. Use <see cref="ObjectStoreExtensions"/> for the common
/// shapes: <see cref="ObjectStoreExtensions.ReadAsync{T}"/> and <see cref="ObjectStoreExtensions.WriteAsync(IObjectStore, StorageKey, WriteMode, Func{Stream, Task}, CancellationToken)"/>.
/// </para>
/// </remarks>
public interface IObjectStore
{
    /// <summary>
    /// Stores the bytes of <paramref name="content"/> under <paramref name="key"/>.
    /// </summary>
    /// <param name="key">The key to write.</param>
    /// <param name="content">
    /// The bytes. The caller owns the stream: the store reads from its current position to the end, never rewinds or
    /// disposes it, and does not need <see cref="Stream.CanSeek"/>. Afterwards, whether the write succeeded or not,
    /// the position is unspecified, so a retry has to reopen the source. Non-seekable input is buffered in bounded
    /// pieces, never as a whole.
    /// </param>
    /// <param name="mode">What to do when the key is taken. There is no default.</param>
    /// <param name="contentLength">
    /// The exact number of bytes <paramref name="content"/> will produce, when the caller knows it. Stores use it to
    /// pick an upload strategy without buffering. A source that produces a different number of bytes fails the write
    /// with a <see cref="ValidationError"/> (code <c>content_length_mismatch</c>) and publishes nothing.
    /// </param>
    /// <param name="cancellationToken">Cancels the write. After cancelling, a cloud store may or may not have committed.</param>
    /// <returns>
    /// <c>Success</c> when the whole object is stored. Never a partial object: afterwards the key holds either what it
    /// held before or the complete new object. After a failed or cancelled write on a cloud store, either can be
    /// there: the write may have committed even though its acknowledgement was lost, and <see cref="FindAsync"/>
    /// cannot say which writer's object it is. <see cref="WriteMode.CreateOnly"/> fails with a
    /// <see cref="ConflictError"/> when the key is taken.
    /// </returns>
    /// <remarks>
    /// Success carries no metadata, because reading it back after the write can race with other writers. Use
    /// <see cref="FindAsync"/> when you need the stored length.
    /// </remarks>
    Task<Result<Unit, Error>> PutAsync(
        StorageKey key,
        Stream content,
        WriteMode mode,
        long? contentLength = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the object stored under <paramref name="key"/> for reading.
    /// </summary>
    /// <param name="key">The key to read.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>
    /// The content, which the caller must dispose, or a <see cref="NotFoundError"/> (<c>ResourceType</c> =
    /// <c>object</c>) when the key holds nothing. A read can still fail after a successful open; see
    /// <see cref="StorageStreamException"/>.
    /// </returns>
    Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up an object without reading it.
    /// </summary>
    /// <param name="key">The key to look up.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>
    /// <c>Some</c> with what the store knows, or <c>None</c> when the key holds nothing. Without permission to list the
    /// bucket, S3 answers <c>403</c> for a missing key, so the result is a <see cref="ForbiddenError"/> rather than
    /// <c>None</c>.
    /// </returns>
    Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the object stored under <paramref name="key"/>.
    /// </summary>
    /// <param name="key">The key to delete.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <returns>
    /// <c>Success</c> whether or not the key held an object, without saying which, so deleting is safe to repeat. It
    /// never deletes history: it does not remove Azure snapshots (a blob that has them returns a
    /// <see cref="ConflictError"/> and stays) or S3 versions (a versioned bucket only gets a delete marker).
    /// </returns>
    Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the keys under <paramref name="prefix"/>, recursively and in no particular order, as a stream of results.
    /// </summary>
    /// <param name="prefix">The whole-segment prefix, or <see cref="StoragePrefix.Root"/> for everything.</param>
    /// <param name="cancellationToken">Cancels the enumeration, which then throws <see cref="OperationCanceledException"/>.</param>
    /// <returns>
    /// A stream of <see cref="ObjectInfo"/>. Paging is hidden. An entry the key syntax cannot represent (such as an S3
    /// "folder" marker) is never skipped silently: it arrives as a non-terminal failure,
    /// <see cref="ValidationError"/> with code <c>unrepresentable_key</c>, and listing continues. A failure of the
    /// service ends the stream as its last element. No order and no snapshot across pages is promised.
    /// </returns>
    IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(StoragePrefix prefix, CancellationToken cancellationToken = default);
}
