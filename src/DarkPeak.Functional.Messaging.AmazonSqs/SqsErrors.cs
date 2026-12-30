using System.Net;
using Amazon.Runtime;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

internal enum SettleOutcome
{
    Done,
    Retry,
    Gone,
}

// What an SQS failure means, in the codes the transport reports. A message from the SDK can carry the queue URL and the account
// number, so a transport error carries the operation and the code and never the SDK's text.
internal static class SqsErrors
{
    public const string QueueNotFound = "QUEUE_NOT_FOUND";
    public const string AccessDenied = "ACCESS_DENIED";
    public const string Throttled = "THROTTLED";
    public const string SendFailed = "SEND_FAILED";
    public const string MessageTooLarge = "MESSAGE_TOO_LARGE";
    public const string OrderingKeyRequired = "ORDERING_KEY_REQUIRED";
    public const string OrderBlocked = "ORDER_BLOCKED";
    public const string ServiceFailure = "SQS_ERROR";
    public const string ClientFailure = "SQS_CLIENT_ERROR";
    public const string TimedOut = "TIMEOUT";
    public const string Disposed = "TRANSPORT_DISPOSED";

    // What a call that arrives after the transport was disposed, or while it was being disposed, gets: it would create what the disposal
    // has already gone through, so nothing would ever stop or delete it.
    public static MessagingConfigurationError TransportDisposed() => new()
    {
        Message = "The Amazon SQS transport has been disposed.",
        Code = Disposed,
    };

    public static bool IsQueueMissing(Exception exception) =>
        exception is QueueDoesNotExistException || exception is AmazonServiceException { ErrorCode: { } code } && IsMissingCode(code);

    // SQS answers throttling with HTTP 403 (ThrottlingException, RequestThrottled, OverLimit), so a 403 alone is not a denial: a request
    // that was throttled is to be tried again, and one that was denied is not.
    public static bool IsAccessDenied(Exception exception) =>
        !IsThrottled(exception)
        && (exception is AmazonServiceException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized }
            || exception is AmazonServiceException { ErrorCode: { } code } && IsAccessDeniedCode(code));

    public static bool IsThrottled(Exception exception) =>
        exception is RequestThrottledException or OverLimitException
        || exception is AmazonServiceException { StatusCode: HttpStatusCode.TooManyRequests }
        || exception is AmazonServiceException { ErrorCode: { } code }
            && (code.Contains("Throttl", StringComparison.OrdinalIgnoreCase) || code.Contains("OverLimit", StringComparison.OrdinalIgnoreCase));

    // The service answered and the answer was no, so the request did nothing. A failure that got no answer (a timeout, a dropped
    // connection, a server error) says nothing about whether the service did what was asked.
    public static bool IsRefused(Exception exception) =>
        exception is AmazonServiceException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError }
        && !IsThrottled(exception);

    public static bool IsReceiptGone(Exception exception) =>
        exception is ReceiptHandleIsInvalidException or MessageNotInflightException
        || exception is AmazonServiceException { ErrorCode: { } code } && (IsReceiptGoneCode(code) || IsExpiredHandleAnswer(exception, code));

    public static bool IsReceiptGoneCode(string? code) =>
        code is not null
        && (code.Contains("ReceiptHandle", StringComparison.OrdinalIgnoreCase)
            || code.Contains("MessageNotInflight", StringComparison.OrdinalIgnoreCase));

    // A FIFO queue answers a receipt handle that has expired with a plain InvalidParameterValue, and only the text says which parameter it is.
    private static bool IsExpiredHandleAnswer(Exception exception, string code) =>
        code.Equals("InvalidParameterValue", StringComparison.OrdinalIgnoreCase)
        && exception.Message.Contains("ReceiptHandle", StringComparison.OrdinalIgnoreCase);

    public static bool IsBatchTooLong(Exception exception) =>
        exception is BatchRequestTooLongException
        || exception is AmazonServiceException { ErrorCode: { } code } && code.Contains("BatchRequestTooLong", StringComparison.OrdinalIgnoreCase);

    public static string CodeOf(Exception exception) => exception switch
    {
        _ when IsQueueMissing(exception) => QueueNotFound,
        _ when IsAccessDenied(exception) => AccessDenied,
        _ when IsThrottled(exception) => Throttled,
        AmazonServiceException { ErrorCode: { Length: > 0 } code } => Sanitized(code),
        OperationCanceledException => TimedOut,
        AmazonClientException => ClientFailure,
        _ => ServiceFailure,
    };

    // A cancellation the caller asked for is the caller's own and goes back to them. One that nobody asked for, such as the timeout of the
    // HTTP client that the SDK uses, is a failure like any other: it is reported, and the background work that met it goes on.
    public static bool IsCancelledBy(Exception exception, CancellationToken token) =>
        exception is OperationCanceledException && token.IsCancellationRequested;

    public static Error ToError(Exception exception, string operation, string? resource = null)
    {
        var code = CodeOf(exception);
        return code switch
        {
            QueueNotFound => new NotFoundError
            {
                Message = $"The SQS queue {resource ?? "(unknown)"} does not exist.",
                Code = QueueNotFound,
                ResourceType = "queue",
                ResourceId = resource,
            },
            AccessDenied => new ForbiddenError
            {
                Message = $"Amazon SQS refused {operation}.",
                Code = AccessDenied,
                Resource = resource,
            },
            _ => new ExternalServiceError
            {
                Message = $"Amazon SQS {operation} failed ({code}).",
                Code = code,
                ServiceName = "aws_sqs",
            },
        };
    }

    public static PublishError Publish(string destination, string code, string message) =>
        new() { Message = message, Code = code, Destination = destination };

    // A message that was not sent because an earlier message of its ordering key was not accepted: a newer message must never overtake it.
    public static PublishError Blocked(string destination) => Publish(
        destination,
        OrderBlocked,
        $"Amazon SQS was not sent the message for {destination}: an earlier message with the same ordering key was not accepted, and a newer one must never overtake it.");

    public static PublishError ToPublishError(Exception exception, string destination)
    {
        var code = CodeOf(exception);
        var text = code switch
        {
            QueueNotFound => $"The SQS queue {destination} does not exist.",
            AccessDenied => $"Amazon SQS refused sending to {destination}.",
            Throttled => $"Amazon SQS throttled sending to {destination}.",
            _ => $"Amazon SQS could not accept the message for {destination} ({code}).",
        };

        return Publish(destination, code == ServiceFailure ? SendFailed : code, text);
    }

    public static SettleOutcome Classify(BatchResultErrorEntry? failure) => failure switch
    {
        null => SettleOutcome.Done,
        { SenderFault: true } => SettleOutcome.Gone,
        { Code: { } code } when IsReceiptGoneCode(code) => SettleOutcome.Gone,
        _ => SettleOutcome.Retry,
    };

    private static bool IsMissingCode(string code) =>
        code.Contains("NonExistentQueue", StringComparison.OrdinalIgnoreCase)
        || code.Equals("QueueDoesNotExist", StringComparison.OrdinalIgnoreCase);

    private static bool IsAccessDeniedCode(string code) =>
        code is "AccessDenied" or "AccessDeniedException" or "InvalidClientTokenId" or "UnrecognizedClientException"
            or "SignatureDoesNotMatch" or "ExpiredToken" or "ExpiredTokenException" or "AuthFailure" or "InvalidSecurity"
            or "MissingAuthenticationToken" or "InvalidAccessKeyId";

    public static string Sanitized(string code)
    {
        var text = code.Length > 64 ? code[..64] : code;
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = char.IsAsciiLetterOrDigit(source[i]) || source[i] is '.' or '_' or '-' ? source[i] : '_';
        });
    }
}

// Carries an Error out of the places that are easier to write with exceptions (topology setup), and into a Result at the boundary.
internal sealed class SqsFailureException(Error error) : Exception(error.Message)
{
    public Error Error { get; } = error;
}
