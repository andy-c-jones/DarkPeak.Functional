using Azure.Storage;

namespace DarkPeak.Functional.Storage.AzureBlobs;

/// <summary>
/// Settings for an <see cref="AzureBlobObjectStore"/>. Every property has a default that suits an ordinary
/// application, so most callers only set <see cref="BasePrefix"/>.
/// </summary>
public sealed class AzureBlobObjectStoreOptions
{
    /// <summary>The block size the store uses by default: 8 MiB.</summary>
    public const long DefaultBlockSize = 8L * 1024 * 1024;

    /// <summary>The number of blocks uploaded in parallel by default.</summary>
    public const int DefaultMaxConcurrency = 4;

    /// <summary>The most blocks a blob can have.</summary>
    internal const long MaxBlockCount = 50_000;

    /// <summary>The largest block the Blob service accepts: 4000 MiB.</summary>
    internal const long ServiceMaxBlockSize = 4000L * 1024 * 1024;

    /// <summary>The largest <see cref="BlockSize"/> that can be set: 1 GiB, because a block is held in memory as one array.</summary>
    internal const long MaxBlockSize = 1024L * 1024 * 1024;

    /// <summary>
    /// Gets or sets the base prefix: every key is stored under it, so several logical stores can share one container.
    /// Defaults to <see cref="StoragePrefix.Root"/>, which stores keys as they are. The prefix is added to the blob
    /// name and removed again when listing, and it counts against the name limits.
    /// </summary>
    public StoragePrefix BasePrefix { get; set; } = StoragePrefix.Root;

    /// <summary>
    /// Gets or sets the number of blobs the service returns per listing request. <c>null</c> (the default) leaves it
    /// to the service, which returns up to 5,000. Paging is hidden from callers either way. Set a small number in
    /// tests to force several pages.
    /// </summary>
    public int? ListPageSize { get; set; }

    /// <summary>
    /// Gets or sets what listing does with a zero-length blob whose name ends in <c>/</c>, the folder placeholders that
    /// some tools create. <see cref="FolderMarkerHandling.Report"/> (the default) reports each as a failure, so nothing
    /// is skipped silently; <see cref="FolderMarkerHandling.Ignore"/> skips only those.
    /// </summary>
    public FolderMarkerHandling FolderMarkers { get; set; } = FolderMarkerHandling.Report;

    /// <summary>
    /// Gets or sets the size of a block, in bytes, which is both the largest object sent as a single request and the
    /// size of the blocks a larger object is split into. The store never buffers the whole object, and memory for an
    /// upload is on the order of <c>BlockSize × (MaxConcurrency + 1)</c> (a budget, not a ceiling: pooled buffers are
    /// rounded up and the first block of an object is read ahead). When the
    /// length is declared and needs more than 50,000 blocks, the store raises the block size for that upload. The
    /// default is <see cref="DefaultBlockSize"/>; the largest allowed is 1 GiB.
    /// </summary>
    public long BlockSize { get; set; } = DefaultBlockSize;

    /// <summary>
    /// Gets or sets the number of blocks uploaded in parallel for one object. The default is
    /// <see cref="DefaultMaxConcurrency"/>.
    /// </summary>
    public int MaxConcurrency { get; set; } = DefaultMaxConcurrency;

    internal AzureBlobObjectStoreOptions Validated()
    {
        ArgumentNullException.ThrowIfNull(BasePrefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(BlockSize, 1L, nameof(BlockSize));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BlockSize, MaxBlockSize, nameof(BlockSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrency, 1, nameof(MaxConcurrency));
        if (ListPageSize is { } pageSize)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1, nameof(ListPageSize));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 5000, nameof(ListPageSize));
        }

        if (!Enum.IsDefined(FolderMarkers))
        {
            throw new ArgumentOutOfRangeException(nameof(FolderMarkers));
        }

        return this;
    }

    // The block size for one upload. A declared length that needs more than 50,000 blocks gets bigger blocks, so a
    // large object does not fail at its last block; an undeclared length cannot be planned for.
    internal long BlockSizeFor(long? contentLength)
    {
        if (contentLength is not { } length)
        {
            return BlockSize;
        }

        var needed = length / MaxBlockCount + (length % MaxBlockCount > 0 ? 1 : 0);
        return Math.Min(Math.Max(BlockSize, needed), ServiceMaxBlockSize);
    }

    internal StorageTransferOptions TransferOptionsFor(long? contentLength)
    {
        var blockSize = BlockSizeFor(contentLength);
        return new StorageTransferOptions
        {
            InitialTransferSize = blockSize,
            MaximumTransferSize = blockSize,
            MaximumConcurrency = MaxConcurrency,
        };
    }

    // For an object that is already in memory and fits in one block. The SDK sends a single Put Blob only when the
    // object is strictly smaller than the initial transfer size, so a block-sized object needs one byte of room.
    internal StorageTransferOptions SingleRequestTransferOptions() =>
        new()
        {
            InitialTransferSize = BlockSize + 1,
            MaximumTransferSize = BlockSize,
            MaximumConcurrency = 1,
        };
}
