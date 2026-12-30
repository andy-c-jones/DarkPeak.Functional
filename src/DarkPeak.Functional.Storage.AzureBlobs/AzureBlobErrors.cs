using System.Net;
using System.Net.Http;
using Azure;

namespace DarkPeak.Functional.Storage.AzureBlobs;

/// <summary>
/// Turns what the Azure SDK throws into the errors a store returns. Cancellation by the caller is not handled here:
/// the store rethrows it before it gets this far.
/// </summary>
internal static class AzureBlobErrors
{
    private const string ContainerNotFound = "ContainerNotFound";
    private const string BlobNotFound = "BlobNotFound";
    private const string SnapshotsPresent = "SnapshotsPresent";
    private const string OperationTimedOut = "OperationTimedOut";

    // Codes that mean "the write or delete collided with what is stored": a lost create-only race, a blob that is
    // leased or immutable, or one whose snapshots block the delete.
    private static readonly HashSet<string> ConflictCodes = new(StringComparer.Ordinal)
    {
        "BlobAlreadyExists",
        "ConditionNotMet",
        SnapshotsPresent,
        "BlobImmutableDueToPolicy",
        "LeaseIdMissing",
        "LeaseIdMismatchWithBlobOperation",
        "LeaseAlreadyPresent",
        "LeaseLost",
    };

    // Codes for a request that did not authenticate. The service answers 403 for a bad signature, so the status
    // alone cannot tell it from an authenticated caller that is not allowed.
    private static readonly HashSet<string> AuthenticationCodes = new(StringComparer.Ordinal)
    {
        "AuthenticationFailed",
        "NoAuthenticationInformation",
        "InvalidAuthenticationInfo",
        "MissingRequiredHeader",
    };

    private static readonly HashSet<string> TransientCodes = new(StringComparer.Ordinal)
    {
        "ServerBusy",
        "InternalError",
        OperationTimedOut,
    };

    /// <summary>
    /// Maps an exception thrown by an operation on one blob, or on the container when <paramref name="key"/> is
    /// <c>null</c>.
    /// </summary>
    /// <returns>The error, or <c>null</c> for an exception that is not a service or network failure (a bug, say), which the caller rethrows.</returns>
    internal static Error? Map(Exception exception, string container, StorageKey? key)
    {
        var inner = Unwrap(exception);
        return inner switch
        {
            RequestFailedException failure => FromService(failure, container, key),
            // The SDK abandoned the request because its own network timeout fired: the caller's token is not
            // cancelled, or the store would have rethrown before mapping.
            OperationCanceledException => StorageErrors.Timeout("The request to Azure Blob Storage timed out.", providerCode: "timeout"),
            IOException or HttpRequestException => StorageErrors.Other(
                AzureBlobObjectStore.ProviderName, $"The connection to Azure Blob Storage failed: {inner.Message}", "io_error", isTransient: true),
            _ => null,
        };
    }

    /// <summary>
    /// Maps an exception thrown by the download stream after the blob was opened. The result is always a
    /// <see cref="StorageError"/>, because that is what <see cref="StorageStreamException"/> carries.
    /// </summary>
    internal static StorageError? MapStreamFailure(Exception exception)
    {
        var inner = Unwrap(exception);
        return inner switch
        {
            RequestFailedException failure => StorageErrors.Other(
                AzureBlobObjectStore.ProviderName,
                Describe(failure),
                failure.ErrorCode,
                failure.Status == 0 ? null : failure.Status,
                // Reading again from the start can succeed after the blob changed under a resumed read, and after the others.
                IsTransient(failure) || failure.ErrorCode == "ConditionNotMet"),
            IOException or HttpRequestException => StorageErrors.Other(
                AzureBlobObjectStore.ProviderName, $"The connection to Azure Blob Storage failed: {inner.Message}", "io_error", isTransient: true),
            _ => null,
        };
    }

    // The SDK's retry policy throws an AggregateException of every failed attempt once it gives up. The last
    // attempt says what the service said at the end.
    private static Exception Unwrap(Exception exception)
    {
        while (exception is AggregateException aggregate)
        {
            var flat = aggregate.Flatten().InnerExceptions;
            if (flat.Count == 0)
            {
                break;
            }

            exception = flat[^1];
        }

        return exception;
    }

    private static Error FromService(RequestFailedException failure, string container, StorageKey? key)
    {
        var code = failure.ErrorCode;
        var status = failure.Status;
        var message = Describe(failure);

        if (code == ContainerNotFound)
        {
            return StorageErrors.ScopeNotFound("container", container, code);
        }

        // A HEAD answer has no body, but the code still arrives in a header; a 404 without one is the blob.
        if (key is not null && (code == BlobNotFound || (status == (int)HttpStatusCode.NotFound && code is null)))
        {
            return StorageErrors.ObjectNotFound(key, code ?? BlobNotFound);
        }

        if (key is not null && (code is not null && ConflictCodes.Contains(code) || status == (int)HttpStatusCode.PreconditionFailed))
        {
            return StorageErrors.Conflict(key, code == SnapshotsPresent ? SnapshotsMessage(key) : null, code);
        }

        if (status == (int)HttpStatusCode.Unauthorized || (code is not null && AuthenticationCodes.Contains(code)))
        {
            return StorageErrors.Unauthorized(message, code);
        }

        if (status == (int)HttpStatusCode.Forbidden)
        {
            return StorageErrors.Forbidden(message, key?.Value ?? container, code);
        }

        if (status == (int)HttpStatusCode.RequestTimeout || code == OperationTimedOut)
        {
            return StorageErrors.Timeout(message, providerCode: code);
        }

        if (code == "InvalidResourceName")
        {
            return new ValidationError
            {
                Message = message,
                Code = code,
                Errors = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["storage key"] = [message] },
            };
        }

        // A failure before any response arrived has no code of its own.
        return StorageErrors.Other(
            AzureBlobObjectStore.ProviderName, message, code ?? (status == 0 ? "io_error" : null), status == 0 ? null : status, IsTransient(failure));
    }

    private static string SnapshotsMessage(StorageKey key) =>
        $"The object '{key}' has snapshots, so it was not deleted. Delete never removes snapshots; remove them with the Azure SDK or tools first.";

    // Throttling, server faults and failures before a response arrived can succeed when repeated.
    private static bool IsTransient(RequestFailedException failure) =>
        failure.Status is 0 or 408 or 429 or 500 or 502 or 503 or 504
        || (failure.ErrorCode is { } code && TransientCodes.Contains(code));

    // The SDK message is the service's description, then a dump of the request id, time and response headers.
    private static string Describe(RequestFailedException failure)
    {
        var message = failure.Message;
        var firstLine = message.AsSpan();
        var newline = firstLine.IndexOfAny('\r', '\n');
        if (newline >= 0)
        {
            firstLine = firstLine[..newline];
        }

        var text = firstLine.Trim().ToString();
        return text.Length > 0 ? text : $"Azure Blob Storage returned {failure.Status}.";
    }
}
