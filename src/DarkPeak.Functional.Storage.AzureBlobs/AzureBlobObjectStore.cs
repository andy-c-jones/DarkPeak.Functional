using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace DarkPeak.Functional.Storage.AzureBlobs;

/// <summary>
/// An <see cref="IObjectStore"/> over one Azure Blob Storage container, using the native <c>Azure.Storage.Blobs</c>
/// client. A key becomes the blob name, after the optional base prefix.
/// </summary>
/// <remarks>
/// <para>
/// The caller supplies the <see cref="BlobContainerClient"/>, which owns the account, credential and retry settings.
/// The store never creates or deletes the container and never disposes the client. A missing container is a
/// <see cref="NotFoundError"/> with <c>ResourceType</c> <c>container</c>, also for <see cref="FindAsync"/> and
/// <see cref="ListAsync"/>.
/// </para>
/// <para>
/// <b>Writes</b> are all or nothing. An object that fits in one block (up to and including <c>BlockSize</c> bytes) is
/// sent as one Put Blob, whether its length was declared or not: input of unknown length is read up to one block plus
/// one byte first, to tell an object that fits from a larger one, and it is a single Put Blob when it fits. A larger
/// object is staged in blocks and published by one Put Block List, so a failure at any point before the commit leaves
/// the key as it was. <see cref="WriteMode.CreateOnly"/> sends <c>If-None-Match: *</c> with the commit request, so a
/// lost race is a <see cref="ConflictError"/>. Memory does not grow with the object size: it is on the order of a few
/// blocks (about <c>BlockSize × (MaxConcurrency + 1)</c> while staging, plus a pooled buffer for the first block, which
/// the array pool may round up), a budget to plan with and not a hard ceiling. A write that fails or is cancelled may
/// still have committed on the service when its acknowledgement was lost; never retry a create-only write blindly.
/// </para>
/// <para>
/// <b>Reads</b> stream from one download request. The SDK resumes an interrupted read from its offset, pinned to the
/// ETag seen at open; when that cannot continue, the stream throws <see cref="StorageStreamException"/>.
/// </para>
/// <para>
/// <b>Delete</b> never removes history: it sends no snapshot option, so a blob that has snapshots is a
/// <see cref="ConflictError"/> (code <c>SnapshotsPresent</c>) and stays. Versions and soft delete follow the account
/// policy. <b>Listing</b> is flat and returns current blobs only, in the order the service uses, one page in memory.
/// </para>
/// <para>
/// <b>Not covered:</b> hierarchical-namespace accounts (directories are blobs there; this store has not been run
/// against one), page blobs and append blobs (reads work, writes always create block blobs).
/// </para>
/// </remarks>
public sealed class AzureBlobObjectStore : IObjectStore
{
    /// <summary>
    /// The provider name used in <see cref="StorageError.Provider"/> and by the telemetry decorator.
    /// </summary>
    public const string ProviderName = "azure-blob";

    // Azure allows at most 254 path segments in a blob name.
    private const int MaxSegments = 254;

    // The first buffer for a source of unknown length; it doubles up to one block as the source turns out to be larger.
    private const int InitialBufferSize = 64 * 1024;

    private readonly BlobContainerClient _container;
    private readonly StoragePrefix _basePrefix;
    private readonly AzureBlobObjectStoreOptions _options;

    /// <summary>
    /// Creates a store over <paramref name="container"/>.
    /// </summary>
    /// <param name="container">The container to store objects in. It is shared and not disposed by the store.</param>
    /// <param name="options">Settings; the defaults apply when <c>null</c>. They are copied, so changing the object later has no effect.</param>
    public AzureBlobObjectStore(BlobContainerClient container, AzureBlobObjectStoreOptions? options = null)
    {
        _container = container ?? throw new ArgumentNullException(nameof(container));
        var source = options ?? new AzureBlobObjectStoreOptions();
        _options = new AzureBlobObjectStoreOptions
        {
            BasePrefix = source.BasePrefix,
            ListPageSize = source.ListPageSize,
            FolderMarkers = source.FolderMarkers,
            BlockSize = source.BlockSize,
            MaxConcurrency = source.MaxConcurrency,
        }.Validated();
        _basePrefix = _options.BasePrefix;
    }

    /// <inheritdoc />
    public async Task<Result<Unit, Error>> PutAsync(
        StorageKey key,
        Stream content,
        WriteMode mode,
        long? contentLength = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(content);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!TryBlobName(key, out var name, out var nameError))
        {
            return Result.Failure<Unit, Error>(nameError);
        }

        var source = new UploadSource(content, contentLength, cancellationToken);
        byte[]? rented = null;
        try
        {
            var conditions = mode == WriteMode.CreateOnly ? new BlobRequestConditions { IfNoneMatch = ETag.All } : null;
            var blob = _container.GetBlobClient(name);
            var limit = _options.BlockSize;
            Stream body = source;

            // An object of up to one block is read to its end first, so a wrong length or a failing source is known
            // before any request is sent, and it goes in a single Put Blob. The SDK would stage even a tiny
            // non-seekable stream as a block followed by a block list, which is two write operations.
            if (contentLength is not { } declared || declared <= limit)
            {
                var capacity = checked((int)(contentLength ?? limit) + 1);
                int length;
                (rented, length) = await ReadFirstBlockAsync(source, capacity, cancellationToken).ConfigureAwait(false);
                if (length <= limit)
                {
                    if (source.VerifyComplete() is { } mismatch)
                    {
                        return Result.Failure<Unit, Error>(mismatch);
                    }

                    var single = new BlobUploadOptions { TransferOptions = _options.SingleRequestTransferOptions(), Conditions = conditions };
                    await blob.UploadAsync(new MemoryStream(rented, 0, length, writable: false), single, cancellationToken).ConfigureAwait(false);
                    return Result.Success<Unit, Error>(Unit.Value);
                }

                // More than one block: hand over what was read, then the rest of the source.
                body = new PrefixedStream(rented.AsMemory(0, length), source);
            }

            // Larger objects are staged in blocks and published by one Put Block List, which carries the condition. The
            // SDK commits only after it read the source to its end, and the source throws before its last bytes when
            // the length is wrong, so nothing is committed from a wrong length.
            var staged = new BlobUploadOptions { TransferOptions = _options.TransferOptionsFor(contentLength), Conditions = conditions };
            await blob.UploadAsync(body, staged, cancellationToken).ConfigureAwait(false);

            // Unreachable while the SDK commits only after reading to the end; reporting it beats reporting success.
            return source.VerifyComplete() is { } incomplete
                ? Result.Failure<Unit, Error>(incomplete)
                : Result.Success<Unit, Error>(Unit.Value);
        }
        catch (Exception ex)
        {
            // The caller's own exception wins over whatever the SDK wrapped it in.
            source.ThrowIfSourceFailed();
            if (source.LengthError is { } error)
            {
                return Result.Failure<Unit, Error>(error);
            }

            ThrowIfCancelled(ex, cancellationToken);
            return AzureBlobErrors.Map(ex, _container.Name, key) is { } mapped
                ? Result.Failure<Unit, Error>(mapped)
                : throw ReRaise(ex);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <inheritdoc />
    public async Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryBlobName(key, out var name, out var nameError))
        {
            return Result.Failure<ObjectContent, Error>(nameError);
        }

        try
        {
            var download = (await _container.GetBlobClient(name)
                .DownloadStreamingAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
            var info = new ObjectInfo(key, download.Details.ContentLength, download.Details.LastModified);
            var stream = new StorageReadStream(download.Content, AzureBlobErrors.MapStreamFailure);
            return Result.Success<ObjectContent, Error>(new ObjectContent(info, stream, new DownloadOwner(download)));
        }
        catch (Exception ex)
        {
            ThrowIfCancelled(ex, cancellationToken);
            return AzureBlobErrors.Map(ex, _container.Name, key) is { } mapped
                ? Result.Failure<ObjectContent, Error>(mapped)
                : throw ReRaise(ex);
        }
    }

    /// <inheritdoc />
    public async Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryBlobName(key, out var name, out var nameError))
        {
            return Result.Failure<Option<ObjectInfo>, Error>(nameError);
        }

        try
        {
            var properties = (await _container.GetBlobClient(name)
                .GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
            return Result.Success<Option<ObjectInfo>, Error>(
                Option.Some(new ObjectInfo(key, properties.ContentLength, properties.LastModified)));
        }
        catch (Exception ex)
        {
            ThrowIfCancelled(ex, cancellationToken);
            return AzureBlobErrors.Map(ex, _container.Name, key) switch
            {
                NotFoundError { ResourceType: StorageErrors.ObjectResourceType } => Result.Success<Option<ObjectInfo>, Error>(Option.None<ObjectInfo>()),
                { } mapped => Result.Failure<Option<ObjectInfo>, Error>(mapped),
                null => throw ReRaise(ex),
            };
        }
    }

    /// <inheritdoc />
    public async Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryBlobName(key, out var name, out var nameError))
        {
            return Result.Failure<Unit, Error>(nameError);
        }

        try
        {
            // DeleteSnapshotsOption.None keeps the delete from removing history: a blob that has snapshots answers
            // 409 SnapshotsPresent instead. DeleteIfExists is not used, because it also hides a missing container.
            await _container.GetBlobClient(name)
                .DeleteAsync(DeleteSnapshotsOption.None, conditions: null, cancellationToken).ConfigureAwait(false);
            return Result.Success<Unit, Error>(Unit.Value);
        }
        catch (Exception ex)
        {
            ThrowIfCancelled(ex, cancellationToken);
            return AzureBlobErrors.Map(ex, _container.Name, key) switch
            {
                NotFoundError { ResourceType: StorageErrors.ObjectResourceType } => Result.Success<Unit, Error>(Unit.Value),
                { } mapped => Result.Failure<Unit, Error>(mapped),
                null => throw ReRaise(ex),
            };
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(
        StoragePrefix prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        cancellationToken.ThrowIfCancellationRequested();

        var providerPrefix = StorageNaming.ToProviderPrefix(_basePrefix, prefix);
        var pages = _container
            .GetBlobsAsync(BlobTraits.None, BlobStates.None, providerPrefix.Length == 0 ? null : providerPrefix, cancellationToken)
            .AsPages(continuationToken: null, _options.ListPageSize);

        await using var enumerator = pages.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            Page<BlobItem>? page = null;
            Error? failure = null;
            try
            {
                if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    page = enumerator.Current;
                }
            }
            catch (Exception ex)
            {
                ThrowIfCancelled(ex, cancellationToken);
                failure = AzureBlobErrors.Map(ex, _container.Name, key: null) ?? throw ReRaise(ex);
            }

            if (failure is not null)
            {
                // A service failure ends the stream as its last element.
                yield return Result.Failure<ObjectInfo, Error>(failure);
                yield break;
            }

            if (page is null)
            {
                yield break;
            }

            foreach (var item in page.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = StorageListing.ToResult(
                    ProviderName,
                    _basePrefix,
                    item.Name,
                    item.Properties.ContentLength ?? 0,
                    item.Properties.LastModified ?? default,
                    _options.FolderMarkers);
                if (entry is not null)
                {
                    yield return entry;
                }
            }
        }
    }

    // The base prefix and key as one blob name, within the limits of the service. Parse cannot check these: they
    // depend on this store's base prefix.
    private bool TryBlobName(
        StorageKey key,
        [NotNullWhen(true)] out string? name,
        [NotNullWhen(false)] out Error? error)
    {
        name = null;
        switch (StorageNaming.ToProviderName(_basePrefix, key))
        {
            case Failure<string, Error>(var budget):
                error = budget;
                return false;
            case Success<string, Error>(var value) when value.AsSpan().Count('/') + 1 is var segments && segments > MaxSegments:
                error = StorageErrors.KeyBudgetExceeded(
                    key, $"with the base prefix it has {segments} path segments and Azure Blob Storage allows {MaxSegments}");
                return false;
            case Success<string, Error>(var value):
                name = value;
                error = null;
                return true;
            default:
                throw new InvalidOperationException("Unreachable: a result is a success or a failure.");
        }
    }

    // Reads up to capacity bytes from the source, which is the first block plus one byte to tell a source that is
    // exactly one block from a longer one. The buffer grows from a small start, so a tiny object does not rent a block.
    // The caller returns the buffer to the pool.
    private static async Task<(byte[] Buffer, int Length)> ReadFirstBlockAsync(
        UploadSource source, int capacity, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(source.ContentLength is null ? Math.Min(capacity, InitialBufferSize) : capacity);
        var filled = 0;
        try
        {
            while (filled < capacity)
            {
                var window = Math.Min(buffer.Length, capacity);
                if (filled == window)
                {
                    var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)buffer.Length * 2, capacity));
                    buffer.AsSpan(0, filled).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                    window = Math.Min(buffer.Length, capacity);
                }

                var read = await source.ReadAsync(buffer.AsMemory(filled, window - filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            return (buffer, filled);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    // A cancelled caller always gets OperationCanceledException, whatever the SDK wrapped it in: after cancelling, the
    // outcome on the service is unknown, so a failure would claim more than is known.
    private static void ThrowIfCancelled(Exception exception, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (exception is OperationCanceledException)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        throw new OperationCanceledException(exception.Message, exception, cancellationToken);
    }

    // For an exception the store does not recognize: keep it, with its stack, instead of hiding a bug as a failure.
    private static Exception ReRaise(Exception exception)
    {
        ExceptionDispatchInfo.Capture(exception).Throw();
        return exception;
    }

    // Disposes the download response after the stream: it owns the connection behind the content.
    private sealed class DownloadOwner(BlobDownloadStreamingResult download) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            download.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // A read-only stream that serves a buffer and then the rest of a source. It owns neither.
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
    {
        private int _served;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (TakePrefix(buffer) is var taken and > 0)
            {
                return taken;
            }

            return rest.Read(buffer);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (TakePrefix(buffer.Span) is var taken and > 0)
            {
                return taken;
            }

            return await rest.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int TakePrefix(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, prefix.Length - _served);
            prefix.Span.Slice(_served, count).CopyTo(buffer);
            _served += count;
            return count;
        }
    }
}
