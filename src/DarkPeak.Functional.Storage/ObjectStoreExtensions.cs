namespace DarkPeak.Functional.Storage;

/// <summary>
/// Shapes that most callers use instead of calling <see cref="IObjectStore"/> directly: reading with a consumer that
/// cannot leak the connection, and writing with a callback that produces the bytes.
/// </summary>
public static class ObjectStoreExtensions
{
    /// <summary>
    /// Opens the object, runs <paramref name="consume"/> on it and always disposes it, also when the consumer throws
    /// or the read fails.
    /// </summary>
    /// <typeparam name="T">The type the consumer produces.</typeparam>
    /// <param name="store">The store to read from.</param>
    /// <param name="key">The key to read.</param>
    /// <param name="consume">
    /// Reads the content, for example by deserializing <c>content.Stream</c>. Leave the stream open: it belongs to
    /// the content, which this method disposes.
    /// </param>
    /// <param name="cancellationToken">Cancels the open. Pass the same token to the consumer's own calls.</param>
    /// <returns>
    /// The consumer's result; the open's failure (for example a <see cref="NotFoundError"/>); or a failure carrying the
    /// <see cref="StorageError"/> of a <see cref="StorageStreamException"/> thrown while the consumer read the stream.
    /// Other exceptions from the consumer, and cancellation, propagate unchanged.
    /// </returns>
    public static async Task<Result<T, Error>> ReadAsync<T>(
        this IObjectStore store,
        StorageKey key,
        Func<ObjectContent, Task<Result<T, Error>>> consume,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(consume);

        var opened = await store.OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (opened is not Success<ObjectContent, Error>(var content))
        {
            return Result.Failure<T, Error>(((Failure<ObjectContent, Error>)opened).Error);
        }

        await using (content.ConfigureAwait(false))
        {
            try
            {
                return await consume(content).ConfigureAwait(false);
            }
            catch (StorageStreamException ex)
            {
                return Result.Failure<T, Error>(ex.Error);
            }
        }
    }

    /// <summary>
    /// Writes an object by handing a writable stream to <paramref name="write"/>, so the bytes can be produced
    /// straight into the store, for example by serializing JSON, without building them in memory first.
    /// </summary>
    /// <param name="store">The store to write to.</param>
    /// <param name="key">The key to write.</param>
    /// <param name="mode">What to do when the key is taken.</param>
    /// <param name="write">
    /// Writes the object's bytes to the stream it is given. The stream is write-only and cannot seek. The object is
    /// complete when the returned task completes; the callback does not need to dispose the stream.
    /// </param>
    /// <param name="cancellationToken">Cancels the write, including the callback's wait on a full buffer.</param>
    /// <returns>
    /// <c>Success</c> when the callback returned and the whole object is stored; or the store's failure, such as a
    /// <see cref="ConflictError"/> for <see cref="WriteMode.CreateOnly"/> on a taken key.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Memory is bounded: the callback runs ahead of the upload by at most a fixed buffer and waits when it is full.
    /// </para>
    /// <para>
    /// <b>Nothing is published if the callback fails</b>, even after it produced bytes: its exception propagates
    /// unchanged and the key holds what it held before. If the store fails first (a conflict, a limit, an outage) the
    /// callback's stream starts throwing <see cref="OperationCanceledException"/> so it stops producing, and the store's
    /// failure is returned.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var result = await store.WriteAsync(
    ///     key, WriteMode.CreateOnly, stream => JsonSerializer.SerializeAsync(stream, report, cancellationToken: ct), ct);
    /// </code>
    /// </example>
    public static Task<Result<Unit, Error>> WriteAsync(
        this IObjectStore store,
        StorageKey key,
        WriteMode mode,
        Func<Stream, Task> write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        return store.WriteAsync(key, mode, (stream, _) => write(stream), cancellationToken);
    }

    /// <summary>
    /// Writes an object by handing a writable stream and a cancellation token to <paramref name="write"/>. The token
    /// is cancelled when the caller cancels and also when the store gives up (for example on a conflict), so the
    /// callback can stop early.
    /// </summary>
    /// <param name="store">The store to write to.</param>
    /// <param name="key">The key to write.</param>
    /// <param name="mode">What to do when the key is taken.</param>
    /// <param name="write">Writes the object's bytes to the stream it is given, observing the token.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>See <see cref="WriteAsync(IObjectStore, StorageKey, WriteMode, Func{Stream, Task}, CancellationToken)"/>.</returns>
    public static Task<Result<Unit, Error>> WriteAsync(
        this IObjectStore store,
        StorageKey key,
        WriteMode mode,
        Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(write);
        return StreamingWrite.RunAsync(store, key, mode, write, cancellationToken);
    }
}
