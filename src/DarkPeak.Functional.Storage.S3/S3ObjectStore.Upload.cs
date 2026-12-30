using Amazon.S3;
using Amazon.S3.Model;

namespace DarkPeak.Functional.Storage.S3;

public sealed partial class S3ObjectStore
{
    private const string ContentType = "application/octet-stream";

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
        if (mode is not (WriteMode.CreateOnly or WriteMode.Replace))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Choose CreateOnly or Replace.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetName(key, out var name, out var nameError))
        {
            return Result.Failure<Unit, Error>(nameError);
        }

        var source = new UploadSource(content, contentLength, cancellationToken);
        try
        {
            return await UploadAsync(source, name, mode, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The caller's own exception wins, then a wrong length; only then is it the service's.
            source.ThrowIfSourceFailed();
            if (source.LengthError is { } mismatch)
            {
                return Result.Failure<Unit, Error>(mismatch);
            }

            return Result.Failure<Unit, Error>(ToError(ex, key, cancellationToken));
        }
    }

    private async Task<Result<Unit, Error>> UploadAsync(
        UploadSource source, string name, WriteMode mode, CancellationToken cancellationToken)
    {
        if (source.ContentLength is { } length)
        {
            // The store's own limit, not S3's: it buffers each part, so it caps a part at 1 GiB.
            if (length > S3ObjectStoreOptions.MaximumObjectSizeBytes)
            {
                return Result.Failure<Unit, Error>(ContentTooLarge(
                    $"this store writes at most {S3ObjectStoreOptions.MaximumObjectSizeBytes} bytes ({S3ObjectStoreOptions.MaximumPartCount} parts of {S3ObjectStoreOptions.MaximumPartSizeBytes} bytes), and {length} bytes were declared"));
            }

            return length <= _singlePutThreshold
                ? await PutStreamedAsync(source, name, mode, length, cancellationToken).ConfigureAwait(false)
                : await PutMultipartAsync(
                        source, new PartReader(source), name, mode, first: null, PartSizeFor(_partSize, length), cancellationToken)
                    .ConfigureAwait(false);
        }

        // Unknown length: read one part, and one byte beyond it. Input that ends inside the part is one PutObject (an
        // empty object too), anything longer becomes a multipart upload that continues with this part.
        var reader = new PartReader(source);
        var partSize = (int)_partSize;
        using var first = await reader.ReadPartAsync(partSize, progressive: true, cancellationToken).ConfigureAwait(false);
        var more = first.Count == partSize && await reader.HasMoreAsync(cancellationToken).ConfigureAwait(false);
        return more
            ? await PutMultipartAsync(source, reader, name, mode, first, _partSize, cancellationToken).ConfigureAwait(false)
            : await PutBufferedAsync(first, name, mode, cancellationToken).ConfigureAwait(false);
    }

    // A known length: one PutObject that streams the source, with nothing buffered.
    private async Task<Result<Unit, Error>> PutStreamedAsync(
        UploadSource source, string name, WriteMode mode, long length, CancellationToken cancellationToken)
    {
        var body = (Stream)source;
        if (length == 0)
        {
            // An empty body is never read by the SDK, so the source is checked here: reading one byte proves it ends.
            // A source that has bytes fails with the length mismatch before anything is sent.
            await source.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);
            body = new MemoryStream([], writable: false);
        }

        var request = NewPutRequest(name, mode, body, length);
        await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);

        // The SDK sent every declared byte, so the source was confirmed to end. This is a safety net.
        return source.VerifyComplete() is { } mismatch
            ? Result.Failure<Unit, Error>(mismatch)
            : Result.Success<Unit, Error>(Unit.Value);
    }

    // An unknown length that fit in one part: one PutObject of the buffered bytes.
    private async Task<Result<Unit, Error>> PutBufferedAsync(
        PartBuffer buffer, string name, WriteMode mode, CancellationToken cancellationToken)
    {
        using var body = buffer.AsStream();
        await _client.PutObjectAsync(NewPutRequest(name, mode, body, buffer.Count), cancellationToken).ConfigureAwait(false);
        return Result.Success<Unit, Error>(Unit.Value);
    }

    private PutObjectRequest NewPutRequest(string name, WriteMode mode, Stream body, long length)
    {
        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = name,
            InputStream = body,
            ContentType = ContentType,
            ExpectedBucketOwner = _expectedBucketOwner,
            // The caller owns the source: it is never disposed or rewound.
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            IfNoneMatch = mode == WriteMode.CreateOnly ? "*" : null,
        };
        request.Headers.ContentLength = length;
        return request;
    }

    // A multipart upload. The create-only condition goes on the completion, the only request S3 evaluates it on, so a
    // large create-only write is never downgraded to an unconditional one. Any failure aborts the upload.
    private async Task<Result<Unit, Error>> PutMultipartAsync(
        UploadSource source,
        PartReader reader,
        string name,
        WriteMode mode,
        PartBuffer? first,
        long partSizeBytes,
        CancellationToken cancellationToken)
    {
        var partSize = (int)partSizeBytes;
        string? uploadId = null;
        try
        {
            var started = await _client.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest
                {
                    BucketName = _bucket,
                    Key = name,
                    ContentType = ContentType,
                    ChecksumAlgorithm = _multipartChecksum,
                    ExpectedBucketOwner = _expectedBucketOwner,
                },
                cancellationToken).ConfigureAwait(false);
            uploadId = started.UploadId;

            var parts = new List<PartETag>();
            Error? failure = null;
            for (var number = 1; failure is null; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var part = first ?? await reader.ReadPartAsync(partSize, progressive: false, cancellationToken).ConfigureAwait(false);
                first = null;
                if (part.Count == 0)
                {
                    break;
                }

                if (number > S3ObjectStoreOptions.MaximumPartCount)
                {
                    failure = TooManyParts(partSizeBytes);
                    break;
                }

                parts.Add(await UploadPartAsync(name, uploadId, number, part, cancellationToken).ConfigureAwait(false));
                if (part.Count < partSize)
                {
                    break;
                }
            }

            failure ??= source.VerifyComplete();
            if (failure is not null)
            {
                var abandoned = uploadId;
                uploadId = null;
                await TryAbortAsync(name, abandoned).ConfigureAwait(false);
                return Result.Failure<Unit, Error>(failure);
            }

            await _client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = _bucket,
                    Key = name,
                    UploadId = uploadId,
                    PartETags = parts,
                    IfNoneMatch = mode == WriteMode.CreateOnly ? "*" : null,
                    ExpectedBucketOwner = _expectedBucketOwner,
                },
                cancellationToken).ConfigureAwait(false);
            uploadId = null;
            return Result.Success<Unit, Error>(Unit.Value);
        }
        catch
        {
            if (uploadId is not null)
            {
                await TryAbortAsync(name, uploadId).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            first?.Dispose();
        }
    }

    private async Task<PartETag> UploadPartAsync(
        string name, string uploadId, int number, PartBuffer part, CancellationToken cancellationToken)
    {
        using var body = part.AsStream();
        var response = await _client.UploadPartAsync(
            new UploadPartRequest
            {
                BucketName = _bucket,
                Key = name,
                UploadId = uploadId,
                PartNumber = number,
                PartSize = part.Count,
                InputStream = body,
                ChecksumAlgorithm = _multipartChecksum,
                ExpectedBucketOwner = _expectedBucketOwner,
            },
            cancellationToken).ConfigureAwait(false);
        return new PartETag(response, copyChecksums: true) { PartNumber = number };
    }

    // Removes the incomplete upload so that S3 discards its parts. It is best effort: it runs under its own time limit,
    // because the caller may have cancelled, and it never throws, so the failure that made it necessary is never hidden.
    // When it fails the parts stay, and are billed, until something else aborts them, so the failure is reported
    // through telemetry (without the name or the upload id). An AbortIncompleteMultipartUpload lifecycle rule on the
    // bucket is the backstop.
    private async Task TryAbortAsync(string name, string uploadId)
    {
        using var timeout = new CancellationTokenSource(_abortTimeout);
        try
        {
            await _client.AbortMultipartUploadAsync(
                new AbortMultipartUploadRequest
                {
                    BucketName = _bucket,
                    Key = name,
                    UploadId = uploadId,
                    ExpectedBucketOwner = _expectedBucketOwner,
                },
                timeout.Token).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (S3Errors.IsUploadGone(ex))
        {
            // Completed, aborted or expired already, so no parts are left to abort or to bill.
        }
        catch (Exception ex)
        {
            var (errorType, status, code) = S3Errors.Describe(ex, _bucket);
            S3Telemetry.RecordAbortFailure(errorType, status, code);
        }
    }

    // A known length uses parts big enough to stay within the part limit, and never bigger than the part cap. The
    // length was checked against the largest object, so the cap only guards the conversion to an int.
    internal static long PartSizeFor(long configuredPartSize, long length) =>
        Math.Min(
            S3ObjectStoreOptions.MaximumPartSizeBytes,
            Math.Max(configuredPartSize, (length + S3ObjectStoreOptions.MaximumPartCount - 1) / S3ObjectStoreOptions.MaximumPartCount));

    // Only an unknown length gets here: a known one has parts sized to fit, and a source that is longer than declared
    // fails as a length mismatch first.
    internal static ValidationError TooManyParts(long partSize) =>
        ContentTooLarge(partSize < S3ObjectStoreOptions.MaximumPartSizeBytes
            ? $"input of unknown length is limited to {S3ObjectStoreOptions.MaximumPartCount} parts of {partSize} bytes, which is {partSize * S3ObjectStoreOptions.MaximumPartCount} bytes; raise PartSize or declare the content length"
            : $"this store writes at most {S3ObjectStoreOptions.MaximumObjectSizeBytes} bytes ({S3ObjectStoreOptions.MaximumPartCount} parts of {S3ObjectStoreOptions.MaximumPartSizeBytes} bytes)");

    private static ValidationError ContentTooLarge(string problem) =>
        new()
        {
            Message = $"The content is too large to upload to S3: {problem}.",
            Code = ContentTooLargeCode,
            Errors = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["content"] = [problem] },
        };
}
