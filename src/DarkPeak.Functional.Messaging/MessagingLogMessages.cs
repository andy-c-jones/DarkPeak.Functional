using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Source-generated log messages of the messaging runtime. The event IDs 201 to 299 are the runtime's, so they never collide with the ones in
/// <c>DarkPeak.Functional.Logging</c> (1 to 99), <c>DarkPeak.Functional.Mediator</c> (101 to 105) or the broker packages (301 and up).
/// Payloads and header values are never logged.
/// </summary>
internal static partial class MessagingLogMessages
{
    [LoggerMessage(EventId = 201, EventName = "ConsumerStarted", Level = LogLevel.Information,
        Message = "Consumer {Consumer} started on {Queue} (concurrency {Concurrency}, ordered {Ordered})")]
    internal static partial void ConsumerStarted(ILogger logger, string consumer, string queue, int concurrency, bool ordered);

    [LoggerMessage(EventId = 202, EventName = "ConsumerStopped", Level = LogLevel.Information, Message = "Consumer {Consumer} stopped")]
    internal static partial void ConsumerStopped(ILogger logger, string consumer);

    [LoggerMessage(EventId = 203, EventName = "MessageAcknowledged", Level = LogLevel.Debug,
        Message = "Handled {MessageId} from {Queue} on attempt {Attempt}")]
    internal static partial void MessageAcknowledged(ILogger logger, string messageId, string queue, int attempt);

    [LoggerMessage(EventId = 204, EventName = "MessageRedelivered", Level = LogLevel.Warning,
        Message = "{MessageId} from {Queue} failed on attempt {Attempt} with {ErrorType}; redelivering in {DelayMs} ms")]
    internal static partial void MessageRedelivered(ILogger logger, string messageId, string queue, int attempt, string errorType, double delayMs);

    [LoggerMessage(EventId = 205, EventName = "MessageDeadLettered", Level = LogLevel.Warning,
        Message = "{MessageId} from {Queue} dead-lettered on attempt {Attempt}: {Reason} ({ErrorType})")]
    internal static partial void MessageDeadLettered(ILogger logger, string messageId, string queue, int attempt, string reason, string errorType);

    [LoggerMessage(EventId = 206, EventName = "HandlerThrew", Level = LogLevel.Warning,
        Message = "The handler for {MessageId} from {Queue} threw {ExceptionType}; it is retried like any other failure")]
    internal static partial void HandlerThrew(ILogger logger, Exception exception, string messageId, string queue, string exceptionType);

    [LoggerMessage(EventId = 207, EventName = "MessagePublished", Level = LogLevel.Debug,
        Message = "Published {MessageId} to {Destination}")]
    internal static partial void MessagePublished(ILogger logger, string messageId, string destination);

    [LoggerMessage(EventId = 208, EventName = "PublishFailed", Level = LogLevel.Warning,
        Message = "Publishing {MessageId} to {Destination} failed with {ErrorType}: {ErrorMessage}")]
    internal static partial void PublishFailed(ILogger logger, string messageId, string destination, string errorType, string errorMessage);

    [LoggerMessage(EventId = 209, EventName = "DispositionFailed", Level = LogLevel.Error,
        Message = "Processing {MessageId} from {Queue} failed unexpectedly; the delivery is handed back")]
    internal static partial void DispositionFailed(ILogger logger, Exception exception, string messageId, string queue);

    [LoggerMessage(EventId = 210, EventName = "ShutdownGraceExceeded", Level = LogLevel.Warning,
        Message = "Consumer {Consumer} still had deliveries in flight after {GraceMs} ms; they are handed back")]
    internal static partial void ShutdownGraceExceeded(ILogger logger, string consumer, double graceMs);

    [LoggerMessage(EventId = 211, EventName = "TransportFaulted", Level = LogLevel.Error,
        Message = "Consumer {Consumer} could not start on {Queue}: {ErrorType} {ErrorMessage}")]
    internal static partial void TransportFaulted(ILogger logger, string consumer, string queue, string errorType, string errorMessage);

    [LoggerMessage(EventId = 212, EventName = "ConsumerPaused", Level = LogLevel.Information,
        Message = "Consumer {Consumer} paused: {Reason}")]
    internal static partial void ConsumerPaused(ILogger logger, string consumer, string reason);

    [LoggerMessage(EventId = 213, EventName = "ConsumerResumed", Level = LogLevel.Information, Message = "Consumer {Consumer} resumed")]
    internal static partial void ConsumerResumed(ILogger logger, string consumer);

    [LoggerMessage(EventId = 214, EventName = "RequestTimedOut", Level = LogLevel.Warning,
        Message = "No reply to a request to {Destination} within {TimeoutMs} ms")]
    internal static partial void RequestTimedOut(ILogger logger, string destination, double timeoutMs);

    [LoggerMessage(EventId = 215, EventName = "LateReplyDropped", Level = LogLevel.Debug,
        Message = "Dropped a reply for {CorrelationId}: nobody is waiting for it")]
    internal static partial void LateReplyDropped(ILogger logger, string correlationId);

    [LoggerMessage(EventId = 216, EventName = "ReplayCompleted", Level = LogLevel.Information,
        Message = "Replayed dead letters of {Queue}: {Examined} examined, {Replayed} replayed, {Skipped} skipped, {Failed} failed, {Duplicated} duplicated")]
    internal static partial void ReplayCompleted(ILogger logger, string queue, int examined, int replayed, int skipped, int failed, int duplicated);

    [LoggerMessage(EventId = 217, EventName = "OutboxDispatched", Level = LogLevel.Debug, Message = "Dispatched outbox entry {MessageId} to {Destination}")]
    internal static partial void OutboxDispatched(ILogger logger, string messageId, string destination);

    [LoggerMessage(EventId = 218, EventName = "OutboxRescheduled", Level = LogLevel.Warning,
        Message = "Dispatching outbox entry {MessageId} failed on attempt {Attempt} with {ErrorType}; trying again in {DelayMs} ms")]
    internal static partial void OutboxRescheduled(ILogger logger, string messageId, int attempt, string errorType, double delayMs);

    [LoggerMessage(EventId = 219, EventName = "OutboxParked", Level = LogLevel.Error,
        Message = "Outbox entry {MessageId} was parked after {Attempt} attempts: {ErrorType}")]
    internal static partial void OutboxParked(ILogger logger, string messageId, int attempt, string errorType);

    [LoggerMessage(EventId = 221, EventName = "UnknownMessageType", Level = LogLevel.Warning,
        Message = "{MessageId} on {Queue} names message type {TypeName}, which this consumer does not handle (attempt {Attempt})")]
    internal static partial void UnknownMessageType(ILogger logger, string messageId, string queue, string? typeName, int attempt);

    [LoggerMessage(EventId = 222, EventName = "BatchFailed", Level = LogLevel.Warning,
        Message = "Batch of {Count} from {Queue}: {Failed} failed")]
    internal static partial void BatchFailed(ILogger logger, int count, string queue, int failed);

    [LoggerMessage(EventId = 224, EventName = "LineStopped", Level = LogLevel.Warning,
        Message = "Consumer {Consumer} stopped the line after dead-lettering {MessageId}; resume it when the cause is fixed")]
    internal static partial void LineStopped(ILogger logger, string consumer, string messageId);

    [LoggerMessage(EventId = 225, EventName = "OutboxStoreFailed", Level = LogLevel.Error,
        Message = "The outbox store failed to {Operation} {MessageId}: {ErrorType} {ErrorMessage}")]
    internal static partial void OutboxStoreFailed(ILogger logger, string operation, string messageId, string errorType, string errorMessage);

    [LoggerMessage(EventId = 226, EventName = "ControlFailed", Level = LogLevel.Error,
        Message = "Pausing or resuming consumer {Consumer} failed")]
    internal static partial void ControlFailed(ILogger logger, Exception exception, string consumer);

    [LoggerMessage(EventId = 227, EventName = "OutboxDispatchFailed", Level = LogLevel.Error,
        Message = "The outbox dispatcher failed and will try again: {ErrorType}")]
    internal static partial void OutboxDispatchFailed(ILogger logger, Exception exception, string errorType);

    [LoggerMessage(EventId = 228, EventName = "DeadLetterNotificationFailed", Level = LogLevel.Warning,
        Message = "{MessageId} from {Queue} is dead-lettered, but the failure could not be sent to whoever waits for it ({ErrorType})")]
    internal static partial void DeadLetterNotificationFailed(ILogger logger, string messageId, string queue, string errorType);

    [LoggerMessage(EventId = 229, EventName = "DeadLetterReleaseFailed", Level = LogLevel.Warning,
        Message = "Could not put back the dead letter {MessageId} of {Queue} ({ErrorType}); it stays hidden until the broker's lock on it runs out")]
    internal static partial void DeadLetterReleaseFailed(ILogger logger, string messageId, string queue, string errorType);
}
