using Amazon.S3;
using Amazon.S3.Model;

namespace DarkPeak.Functional.Storage.S3;

/// <summary>
/// Settings for an <see cref="S3ObjectStore"/>: the client and bucket it works with, and how it uploads and lists.
/// </summary>
/// <remarks>
/// The store never creates, configures or disposes the <see cref="Client"/>. Configure retries, timeouts, credentials
/// and, for an S3-compatible endpoint that cannot take them, the checksum modes on the client you supply.
/// </remarks>
public sealed class S3ObjectStoreOptions
{
    /// <summary>The smallest part S3 accepts for every part of a multipart upload but the last: 5 MiB.</summary>
    public const long MinimumPartSizeBytes = 5L * 1024 * 1024;

    /// <summary>
    /// The largest <see cref="PartSize"/> the store accepts: 1 GiB. S3 itself allows 5 GiB, but each part is buffered
    /// in memory.
    /// </summary>
    public const long MaximumPartSizeBytes = 1024L * 1024 * 1024;

    /// <summary>The most parts one multipart upload can have.</summary>
    public const int MaximumPartCount = 10_000;

    /// <summary>The page size S3 caps a listing at.</summary>
    public const int MaximumListPageSize = 1000;

    /// <summary>
    /// Gets or sets the S3 client. It is thread-safe and meant to be shared; the store never disposes it. Required.
    /// </summary>
    public IAmazonS3? Client { get; set; }

    /// <summary>
    /// Gets or sets the bucket every object lives in. The store never creates or deletes it: a missing bucket is a
    /// <see cref="NotFoundError"/> with <c>ResourceType</c> <c>bucket</c>. Required.
    /// </summary>
    public string? Bucket { get; set; }

    /// <summary>
    /// Gets or sets the prefix every object name starts with, so several logical stores can share a bucket. The object
    /// name is this prefix followed by the key, and listings only show what is below it. Defaults to
    /// <see cref="StoragePrefix.Root"/>.
    /// </summary>
    public StoragePrefix BasePrefix { get; set; } = StoragePrefix.Root;

    /// <summary>
    /// Gets or sets what a listing does with a zero-length name that ends in <c>/</c>, such as the "folders" the S3
    /// console creates. The default reports each as a failure, so nothing is skipped silently.
    /// </summary>
    public FolderMarkerHandling FolderMarkers { get; set; } = FolderMarkerHandling.Report;

    /// <summary>
    /// Gets or sets how many keys one listing request asks for, 1 to 1,000 (the S3 maximum). Paging is hidden from the
    /// caller; this only sets how large each request is. Defaults to 1,000.
    /// </summary>
    public int ListPageSize { get; set; } = MaximumListPageSize;

    /// <summary>
    /// Gets or sets the size of one part of a multipart upload, 5 MiB to 1 GiB. It is also the most memory a write
    /// buffers: input of unknown length is read one part ahead of the upload. Input that fits in one part is sent with
    /// a single <c>PutObject</c>. A multipart upload has at most 10,000 parts, so input of unknown length is limited
    /// to ten thousand times this size; a known length gets a larger part automatically when it needs one. Defaults to
    /// 8 MiB.
    /// </summary>
    public long PartSize { get; set; } = 8L * 1024 * 1024;

    /// <summary>
    /// Gets or sets the checksum every part of a multipart upload is sent and verified with. S3 insists that the
    /// parts use the algorithm the upload was started with, so the store names it explicitly instead of leaving it to
    /// the client's default. Defaults to CRC32. Set <c>null</c> to send no checksum, for an S3-compatible service that
    /// does not support them.
    /// </summary>
    public ChecksumAlgorithm? MultipartChecksum { get; set; } = ChecksumAlgorithm.CRC32;

    /// <summary>
    /// Gets or sets the account that must own the bucket, or <c>null</c> for no check. When set, every request
    /// carries it as <c>x-amz-expected-bucket-owner</c>, so a bucket that someone else owns is refused with
    /// <see cref="ForbiddenError"/> instead of being used.
    /// </summary>
    public string? ExpectedBucketOwner { get; set; }

    // The smallest part the store accepts. Tests lower it to drive multipart uploads with small objects.
    internal long MinimumPartSize { get; set; } = MinimumPartSizeBytes;

    // A known length up to this size is sent with one PutObject. S3 allows 5 GB in a single request.
    internal long SinglePutThreshold { get; set; } = 5L * 1000 * 1000 * 1000;

    // How long an abort of a failed multipart upload may take, so it still runs when the caller cancelled.
    internal TimeSpan AbortTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
