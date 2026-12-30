using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.S3;

namespace DarkPeak.Functional.Storage.S3;

// Turns what the AWS SDK throws into the errors every store reports the same way. Caller cancellation and the caller's
// own stream failures are decided by the store before it gets here.
internal static class S3Errors
{
    internal const string NoSuchBucket = "NoSuchBucket";
    internal const string NoSuchKey = "NoSuchKey";
    internal const string NoSuchUpload = "NoSuchUpload";

    // Maps an exception from an SDK call, or returns null when it is not a storage failure and must propagate.
    internal static Error? Map(Exception exception, string bucket, StorageKey? key)
    {
        if (HasTimeout(exception))
        {
            return StorageErrors.Timeout("The request to S3 timed out.");
        }

        return exception switch
        {
            AmazonS3Exception s3 => FromService(s3, bucket, key),
            AmazonServiceException service => FromService(service, bucket, key),
            AmazonClientException client => IsNetwork(client)
                ? Network(client)
                : StorageErrors.Other(S3ObjectStore.ProviderName, $"The S3 client failed: {client.Message}"),
            HttpRequestException or IOException or SocketException => Network(exception),
            _ => null,
        };
    }

    // Maps a failure while reading an opened object, which can only surface as a StorageStreamException.
    internal static StorageError? MapRead(Exception exception) =>
        exception switch
        {
            AmazonServiceException service => StorageErrors.Other(
                S3ObjectStore.ProviderName,
                $"Reading the object from S3 failed: {service.Message}",
                service.ErrorCode,
                (int)service.StatusCode,
                IsTransient((int)service.StatusCode, service.ErrorCode)),
            AmazonClientException or HttpRequestException or IOException or SocketException or TimeoutException =>
                StorageErrors.Other(
                    S3ObjectStore.ProviderName,
                    $"Reading the object from S3 failed: {exception.Message}",
                    isTransient: true),
            _ => null,
        };

    // True for a 404 that means the key is missing, as opposed to a missing bucket or upload. It is only for requests
    // whose error carries a body, like a delete: a HEAD 404 has none, see IsAmbiguousNotFound.
    internal static bool IsMissingKey(AmazonServiceException exception) =>
        exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode is not (NoSuchBucket or NoSuchUpload);

    // True for a 404 that names the key as what is missing.
    internal static bool IsNoSuchKey(AmazonServiceException exception) =>
        exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode == NoSuchKey;

    // True for a 404 that does not say what is missing. A HEAD response has no body, so the SDK only gets the status
    // text (NotFound) and a missing key cannot be told from a missing bucket.
    internal static bool IsAmbiguousNotFound(AmazonServiceException exception) =>
        exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode is not (NoSuchBucket or NoSuchKey or NoSuchUpload);

    // True for the answer to an abort that means there is nothing left to abort: the upload was already completed or
    // aborted, or has expired.
    internal static bool IsUploadGone(AmazonServiceException exception) =>
        exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode == NoSuchUpload;

    // Describes a failure for diagnostics: the error type and, for a service answer, its status and code. It never
    // includes the message, request id, bucket, name or upload id.
    internal static (string ErrorType, int? Status, string? Code) Describe(Exception exception, string bucket)
    {
        var service = exception as AmazonServiceException;
        var errorType = Map(exception, bucket, null)?.GetType().Name
            ?? (exception is OperationCanceledException ? nameof(TimeoutError) : exception.GetType().Name);
        return (errorType, service is null ? null : (int)service.StatusCode, service?.ErrorCode);
    }

    private static Error FromService(AmazonServiceException exception, string bucket, StorageKey? key)
    {
        var status = (int)exception.StatusCode;
        var code = exception.ErrorCode;
        return WithRequestId(Classify(status, code, bucket, key), exception.RequestId);
    }

    private static Error Classify(int status, string? code, string bucket, StorageKey? key)
    {
        if (code == NoSuchBucket)
        {
            return StorageErrors.ScopeNotFound("bucket", bucket, code);
        }

        if (code == "KeyTooLongError" && key is not null)
        {
            return StorageErrors.KeyBudgetExceeded(key, "S3 refused the object name as too long");
        }

        if (status == 404 && key is not null && code is not NoSuchUpload)
        {
            return StorageErrors.ObjectNotFound(key, code);
        }

        if (status == 401 || code is "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "ExpiredToken" or "InvalidToken"
            or "TokenRefreshRequired" or "MissingSecurityHeader" or "RequestTimeTooSkewed" or "InvalidSecurity")
        {
            return StorageErrors.Unauthorized("S3 rejected the credentials.", code);
        }

        if (status == 403)
        {
            return StorageErrors.Forbidden("S3 denied the request.", key?.Value ?? bucket, code);
        }

        if (status is 409 or 412)
        {
            return key is not null
                ? StorageErrors.Conflict(key, providerCode: code)
                : StorageErrors.Other(S3ObjectStore.ProviderName, "S3 reported a conflict.", code, status);
        }

        if (status == 408 || code == "RequestTimeout")
        {
            return StorageErrors.Timeout("S3 timed out waiting for the request.", providerCode: code);
        }

        return StorageErrors.Other(
            S3ObjectStore.ProviderName,
            $"S3 returned {status}{(code is null ? string.Empty : $" ({code})")}.",
            code,
            status,
            IsTransient(status, code));
    }

    private static bool IsTransient(int status, string? code) =>
        status >= 500 || status == 429 || code is "SlowDown" or "InternalError" or "ServiceUnavailable" or "RequestTimeout";

    private static StorageError Network(Exception exception) =>
        StorageErrors.Other(
            S3ObjectStore.ProviderName,
            $"The connection to S3 failed: {Root(exception).Message}",
            isTransient: true);

    private static bool IsNetwork(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or IOException or SocketException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTimeout(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    private static Exception Root(Exception exception)
    {
        var current = exception;
        while (current.InnerException is { } inner)
        {
            current = inner;
        }

        return current;
    }

    private static Error WithRequestId(Error error, string? requestId) =>
        string.IsNullOrEmpty(requestId)
            ? error
            : error with
            {
                Metadata = new Dictionary<string, object>(error.Metadata ?? new Dictionary<string, object>(), StringComparer.Ordinal)
                {
                    ["requestId"] = requestId,
                },
            };
}
