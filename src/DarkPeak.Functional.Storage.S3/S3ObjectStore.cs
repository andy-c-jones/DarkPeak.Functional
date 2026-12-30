using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace DarkPeak.Functional.Storage.S3;

/// <summary>
/// An <see cref="IObjectStore"/> over one Amazon S3 bucket, using the AWS SDK client you supply. Objects are stored
/// under the bucket's <see cref="S3ObjectStoreOptions.BasePrefix"/> followed by the key.
/// </summary>
/// <remarks>
/// <para>
/// <b>Writes.</b> A write is never partial: the key holds the old object or the complete new one. Input of a known
/// length up to 5 GB is streamed with one <c>PutObject</c>, without buffering. Input of an unknown length is read one
/// part at a time: when it fits in one part (<see cref="S3ObjectStoreOptions.PartSize"/>) it is sent with one
/// <c>PutObject</c>, otherwise as a multipart upload whose parts are sent one after the other. A known length above
/// 5 GB is also a multipart upload. <see cref="WriteMode.CreateOnly"/> sends <c>If-None-Match: *</c> on the
/// <c>PutObject</c>, or on <c>CompleteMultipartUpload</c> for a multipart upload, which is the only request S3 checks
/// it on.
/// </para>
/// <para>
/// <b>Size and memory.</b> S3 allows an object of up to 48.8 TiB, as 10,000 parts of up to 5 GiB. This store holds a
/// whole part in memory while it sends it, so it caps a part at 1 GiB
/// (<see cref="S3ObjectStoreOptions.MaximumPartSizeBytes"/>) and writes at most 10,000 GiB, about 9.8 TiB
/// (<see cref="S3ObjectStoreOptions.MaximumObjectSizeBytes"/>). A declared length above that is refused with a
/// <see cref="ValidationError"/> coded <see cref="ContentTooLargeCode"/> before anything is sent. Parts are
/// <see cref="S3ObjectStoreOptions.PartSize"/> bytes, 8 MiB by default. A known length that would need more than 10,000
/// of them gets larger parts instead, up to the cap, so it buffers more than <c>PartSize</c>. An unknown length cannot
/// be planned for: it is limited to 10,000 parts of <c>PartSize</c> (about 78 GiB by default), and bytes beyond that
/// fail the write with the same error. Either way a write holds about one part at a time, in a pooled buffer that is rounded
/// up to a power of two; <see cref="S3ObjectStoreOptions.PartSize"/> says how much memory to budget.
/// </para>
/// <para>
/// <b>Failed uploads.</b> When a multipart upload fails, is cancelled or is refused for its length, the store aborts
/// it so that S3 discards the parts it has. That is best effort: the abort runs under its own time limit, so it still
/// runs after the caller cancelled, but the store makes one attempt (the retries of your client still apply), and a
/// process that stops in the middle of an upload does not run it at all. You always get the original failure or
/// cancellation. If the abort itself fails (for example without <c>s3:AbortMultipartUpload</c>, or when the connection
/// is down) the uploaded parts stay in the bucket, and are billed, until they are aborted or expire. The store reports
/// a failed abort in telemetry, without the key, bucket, upload id or message: the
/// <c>darkpeak.functional.storage.multipart.abort.failures</c> counter, and a <c>storage.multipart_abort_failed</c>
/// event on the current <c>DarkPeak.Functional</c> span, such as the one <c>WithTelemetry</c> starts. Add a lifecycle
/// rule with <c>AbortIncompleteMultipartUpload</c> to the bucket as the backstop that removes whatever is left.
/// </para>
/// <para>
/// <b>Missing versus denied.</b> S3 answers <c>404</c> for a missing key only when the caller may list the bucket
/// (<c>s3:ListBucket</c>); without that permission it answers <c>403</c>, so <see cref="FindAsync"/> and
/// <see cref="OpenReadAsync"/> return a <see cref="ForbiddenError"/> for a missing key. A <c>HEAD</c> answer has no body,
/// so a <c>404</c> to <see cref="FindAsync"/> does not say whether the key or the whole bucket is missing. The store
/// then makes one more request, a listing of at most one key under the exact object name, which fails for a missing
/// bucket and needs the same <c>s3:ListBucket</c> permission that made S3 answer <c>404</c>. A missing bucket is a
/// <see cref="NotFoundError"/> with <c>ResourceType</c> <c>bucket</c>, as in every other operation, and the key is
/// <c>None</c> only when the bucket exists. A denied or failed listing is an error, never <c>None</c>. Finding an
/// existing object, or being denied, costs the one <c>HEAD</c> request.
/// </para>
/// <para>
/// <b>Keys.</b> S3 stores <c>a</c> and <c>a/b</c> side by side, so unlike a file system it does not refuse a key that
/// is also a prefix of another. Do not store such keys. Deleting never deletes history: no version id is sent, so in a
/// versioned bucket a delete only adds a delete marker.
/// </para>
/// <para>
/// Wrap the store with <c>WithTelemetry("s3")</c>, or register it with <c>AddS3ObjectStore</c>, for spans and metrics.
/// The store is thread-safe, and does not dispose the client.
/// </para>
/// </remarks>
public sealed partial class S3ObjectStore : IObjectStore
{
    /// <summary>The provider name this store reports in <see cref="StorageError.Provider"/> and in telemetry.</summary>
    public const string ProviderName = "s3";

    /// <summary>The <see cref="ValidationError"/> code for input too large for the multipart limits.</summary>
    public const string ContentTooLargeCode = "content_too_large";

    private readonly IAmazonS3 _client;
    private readonly string _bucket;
    private readonly StoragePrefix _basePrefix;
    private readonly FolderMarkerHandling _folderMarkers;
    private readonly int _listPageSize;
    private readonly long _partSize;
    private readonly Amazon.S3.ChecksumAlgorithm? _multipartChecksum;
    private readonly string? _expectedBucketOwner;
    private readonly long _singlePutThreshold;
    private readonly TimeSpan _abortTimeout;

    /// <summary>
    /// Creates the store. The settings are read once, here.
    /// </summary>
    /// <param name="options">The client, bucket and other settings.</param>
    /// <exception cref="ArgumentException">The client or bucket is missing, or a size is out of range.</exception>
    public S3ObjectStore(S3ObjectStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _client = options.Client ?? throw new ArgumentException("Set S3ObjectStoreOptions.Client.", nameof(options));
        _bucket = !string.IsNullOrWhiteSpace(options.Bucket)
            ? options.Bucket
            : throw new ArgumentException("Set S3ObjectStoreOptions.Bucket.", nameof(options));
        _basePrefix = options.BasePrefix ?? throw new ArgumentException("S3ObjectStoreOptions.BasePrefix cannot be null.", nameof(options));
        _folderMarkers = options.FolderMarkers;
        _listPageSize = options.ListPageSize is >= 1 and <= S3ObjectStoreOptions.MaximumListPageSize
            ? options.ListPageSize
            : throw new ArgumentException(
                $"S3ObjectStoreOptions.ListPageSize must be between 1 and {S3ObjectStoreOptions.MaximumListPageSize}.", nameof(options));
        _partSize = options.PartSize >= options.MinimumPartSize && options.PartSize <= S3ObjectStoreOptions.MaximumPartSizeBytes
            ? options.PartSize
            : throw new ArgumentException(
                $"S3ObjectStoreOptions.PartSize must be between {options.MinimumPartSize} and {S3ObjectStoreOptions.MaximumPartSizeBytes} bytes.",
                nameof(options));
        _multipartChecksum = options.MultipartChecksum;
        _expectedBucketOwner = options.ExpectedBucketOwner;
        _singlePutThreshold = Math.Max(0, options.SinglePutThreshold);
        _abortTimeout = options.AbortTimeout;
    }

    /// <inheritdoc />
    public async Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetName(key, out var name, out var nameError))
        {
            return Result.Failure<ObjectContent, Error>(nameError);
        }

        GetObjectResponse response;
        try
        {
            response = await _client.GetObjectAsync(
                new GetObjectRequest { BucketName = _bucket, Key = name, ExpectedBucketOwner = _expectedBucketOwner },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Result.Failure<ObjectContent, Error>(ToError(ex, key, cancellationToken));
        }

        var info = new ObjectInfo(key, response.ContentLength, ToDateTimeOffset(response.LastModified));
        var stream = new StorageReadStream(response.ResponseStream, S3Errors.MapRead);
        return Result.Success<ObjectContent, Error>(new ObjectContent(info, stream, new ResponseOwner(response)));
    }

    /// <inheritdoc />
    public async Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetName(key, out var name, out var nameError))
        {
            return Result.Failure<Option<ObjectInfo>, Error>(nameError);
        }

        try
        {
            var metadata = await _client.GetObjectMetadataAsync(
                new GetObjectMetadataRequest { BucketName = _bucket, Key = name, ExpectedBucketOwner = _expectedBucketOwner },
                cancellationToken).ConfigureAwait(false);
            return Result.Success<Option<ObjectInfo>, Error>(
                Option.Some(new ObjectInfo(key, metadata.ContentLength, ToDateTimeOffset(metadata.LastModified))));
        }
        catch (AmazonS3Exception ex) when (S3Errors.IsNoSuchKey(ex))
        {
            return Result.Success<Option<ObjectInfo>, Error>(Option.None<ObjectInfo>());
        }
        catch (AmazonS3Exception ex) when (S3Errors.IsAmbiguousNotFound(ex))
        {
            return await ProbeScopeAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Result.Failure<Option<ObjectInfo>, Error>(ToError(ex, key, cancellationToken));
        }
    }

    // A HEAD 404 has no body, so it cannot say whether the key or the whole bucket is missing. One listing of at most
    // one key under the exact object name tells them apart: it fails for a missing bucket, and a denied or failed
    // listing is an error, never "not found". Nothing the listing returns is used, so no object is read.
    private async Task<Result<Option<ObjectInfo>, Error>> ProbeScopeAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await _client.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = _bucket,
                    Prefix = name,
                    MaxKeys = 1,
                    ExpectedBucketOwner = _expectedBucketOwner,
                    // Same as a listing: a key the XML cannot carry (control characters) must not fail the probe.
                    Encoding = EncodingType.Url,
                },
                cancellationToken).ConfigureAwait(false);
            return Result.Success<Option<ObjectInfo>, Error>(Option.None<ObjectInfo>());
        }
        catch (Exception ex)
        {
            // No key: a bare 404 here is not "the object is missing", it is an answer the store cannot interpret.
            return Result.Failure<Option<ObjectInfo>, Error>(ToError(ex, null, cancellationToken));
        }
    }

    /// <inheritdoc />
    public async Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetName(key, out var name, out var nameError))
        {
            return Result.Failure<Unit, Error>(nameError);
        }

        try
        {
            // No version id is ever sent, so a versioned bucket only gets a delete marker.
            await _client.DeleteObjectAsync(
                new DeleteObjectRequest { BucketName = _bucket, Key = name, ExpectedBucketOwner = _expectedBucketOwner },
                cancellationToken).ConfigureAwait(false);
            return Result.Success<Unit, Error>(Unit.Value);
        }
        catch (AmazonS3Exception ex) when (S3Errors.IsMissingKey(ex))
        {
            return Result.Success<Unit, Error>(Unit.Value);
        }
        catch (Exception ex)
        {
            return Result.Failure<Unit, Error>(ToError(ex, key, cancellationToken));
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(
        StoragePrefix prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var providerPrefix = StorageNaming.ToProviderPrefix(_basePrefix, prefix);
        string? continuation = null;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (page, failure) = await FetchPageAsync(providerPrefix, continuation, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                yield return Result.Failure<ObjectInfo, Error>(failure);
                yield break;
            }

            var decode = page!.Encoding == EncodingType.Url;
            foreach (var entry in page.S3Objects ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = decode ? DecodeUrl(entry.Key) : entry.Key;
                var result = StorageListing.ToResult(
                    ProviderName, _basePrefix, name, entry.Size ?? 0, ToDateTimeOffset(entry.LastModified), _folderMarkers);
                if (result is not null)
                {
                    yield return result;
                }
            }

            continuation = page.IsTruncated == true ? page.NextContinuationToken : null;
            if (page.IsTruncated == true && string.IsNullOrEmpty(continuation))
            {
                yield return Result.Failure<ObjectInfo, Error>(StorageErrors.Other(
                    ProviderName, "S3 reported a truncated listing without a continuation token."));
                yield break;
            }
        }
        while (continuation is not null);
    }

    private async Task<(ListObjectsV2Response? Page, Error? Failure)> FetchPageAsync(
        string providerPrefix, string? continuation, CancellationToken cancellationToken)
    {
        try
        {
            var page = await _client.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = _bucket,
                    Prefix = providerPrefix,
                    MaxKeys = _listPageSize,
                    ContinuationToken = continuation,
                    ExpectedBucketOwner = _expectedBucketOwner,
                    // Keys that the XML cannot carry (control characters) come back encoded instead of breaking the page.
                    Encoding = EncodingType.Url,
                },
                cancellationToken).ConfigureAwait(false);
            return (page, null);
        }
        catch (Exception ex)
        {
            return (null, ToError(ex, null, cancellationToken));
        }
    }

    // S3 encodes a listed key as form data: a space is a plus sign and a literal plus sign is %2B.
    private static string DecodeUrl(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    // The object name is the base prefix and the key; it can be too long for S3 even though the key parsed.
    private bool TryGetName(StorageKey key, out string name, [NotNullWhen(false)] out Error? error)
    {
        switch (StorageNaming.ToProviderName(_basePrefix, key))
        {
            case Success<string, Error>(var value):
                name = value;
                error = null;
                return true;
            case Failure<string, Error>(var failure):
                name = string.Empty;
                error = failure;
                return false;
            default:
                throw new InvalidOperationException("The name result was neither a success nor a failure.");
        }
    }

    // Maps an SDK exception to an error, or throws: caller cancellation propagates, and so does anything that is not a
    // storage failure. Used where the exception was not raised by the caller's own stream.
    private Error ToError(Exception exception, StorageKey? key, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested && exception is not AmazonServiceException)
        {
            if (exception is OperationCanceledException)
            {
                ExceptionDispatchInfo.Throw(exception);
            }

            throw new OperationCanceledException(cancellationToken);
        }

        var error = S3Errors.Map(exception, _bucket, key);
        if (error is null)
        {
            ExceptionDispatchInfo.Throw(exception);
        }

        return error!;
    }

    private static DateTimeOffset ToDateTimeOffset(DateTime? value) =>
        value is { } time
            ? new DateTimeOffset(time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime())
            : DateTimeOffset.MinValue;

    private sealed class ResponseOwner(GetObjectResponse response) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            response.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

