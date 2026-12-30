using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>
/// The transport's log events, 401 to 499. A log line names the queue, the logical message id, the attempt, the failure reason and the exception type; it never
/// carries a payload, a header value, a session id, an ordering key or a correlation id, and it never carries the text of an SDK exception.
/// </summary>
internal static partial class ServiceBusLog
{
    [LoggerMessage(EventId = 401, Level = LogLevel.Information, Message = "Service Bus consumer {Consumer} started on queue {Queue} (ordered: {Ordered}, concurrency: {MaxConcurrency}, window per key: {Window}).")]
    public static partial void ConsumerStarted(this ILogger logger, string consumer, string queue, bool ordered, int maxConcurrency, int window);

    [LoggerMessage(EventId = 402, Level = LogLevel.Information, Message = "Service Bus consumer {Consumer} on queue {Queue} stopped.")]
    public static partial void ConsumerStopped(this ILogger logger, string consumer, string queue);

    [LoggerMessage(EventId = 403, Level = LogLevel.Information, Message = "Service Bus consumer {Consumer} on queue {Queue} paused.")]
    public static partial void ConsumerPaused(this ILogger logger, string consumer, string queue);

    [LoggerMessage(EventId = 404, Level = LogLevel.Information, Message = "Service Bus consumer {Consumer} on queue {Queue} resumed.")]
    public static partial void ConsumerResumed(this ILogger logger, string consumer, string queue);

    [LoggerMessage(EventId = 405, Level = LogLevel.Warning, Message = "Receiving from queue {Queue} failed ({Reason}, {ExceptionType}); trying again in {Delay}.")]
    public static partial void ReceiveFailed(this ILogger logger, string queue, string reason, string exceptionType, TimeSpan delay);

    [LoggerMessage(EventId = 406, Level = LogLevel.Information, Message = "Service Bus consumer {Consumer} on queue {Queue} receives messages again.")]
    public static partial void ConsumerRecovered(this ILogger logger, string consumer, string queue);

    [LoggerMessage(EventId = 407, Level = LogLevel.Error, Message = "Service Bus consumer {Consumer} on queue {Queue} faulted ({Reason}, {ExceptionType}) and stopped receiving; fix the cause, then resume or restart it.")]
    public static partial void ConsumerFaulted(this ILogger logger, string consumer, string queue, string reason, string exceptionType);

    [LoggerMessage(EventId = 408, Level = LogLevel.Debug, Message = "Accepted a session on queue {Queue}.")]
    public static partial void SessionAccepted(this ILogger logger, string queue);

    [LoggerMessage(EventId = 409, Level = LogLevel.Debug, Message = "Released a session on queue {Queue} ({Why}).")]
    public static partial void SessionReleased(this ILogger logger, string queue, string why);

    [LoggerMessage(EventId = 410, Level = LogLevel.Warning, Message = "The session lock on queue {Queue} was lost; its deliveries in flight are cancelled and the broker redelivers their messages.")]
    public static partial void SessionLockLost(this ILogger logger, string queue);

    [LoggerMessage(EventId = 411, Level = LogLevel.Warning, Message = "The lock on message {MessageId} (attempt {Attempt}) from queue {Queue} was lost; its delivery is cancelled and the broker redelivers it.")]
    public static partial void MessageLockLost(this ILogger logger, string messageId, int attempt, string queue);

    [LoggerMessage(EventId = 412, Level = LogLevel.Warning, Message = "Renewing the lock on message {MessageId} from queue {Queue} failed ({Reason}); trying again.")]
    public static partial void LockRenewalFailed(this ILogger logger, string messageId, string queue, string reason);

    [LoggerMessage(EventId = 413, Level = LogLevel.Warning, Message = "Stopped renewing the lock on message {MessageId} from queue {Queue} after {MaxDuration}; its delivery is cancelled when the lock lapses.")]
    public static partial void LockRenewalLimitReached(this ILogger logger, string messageId, string queue, TimeSpan maxDuration);

    [LoggerMessage(EventId = 414, Level = LogLevel.Debug, Message = "Scheduled the retry of message {MessageId} from queue {Queue} as attempt {Attempt} in {Delay}.")]
    public static partial void RetryScheduled(this ILogger logger, string messageId, string queue, int attempt, TimeSpan delay);

    [LoggerMessage(EventId = 415, Level = LogLevel.Error, Message = "Could not schedule the retry of message {MessageId} from queue {Queue} ({Reason}); the original stays locked and comes back when its lock expires.")]
    public static partial void RetryNotScheduled(this ILogger logger, string messageId, string queue, string reason);

    [LoggerMessage(EventId = 416, Level = LogLevel.Warning, Message = "Could not {Action} message {MessageId} from queue {Queue} ({Reason}); the broker redelivers it.")]
    public static partial void SettleFailed(this ILogger logger, string action, string messageId, string queue, string reason);

    [LoggerMessage(EventId = 417, Level = LogLevel.Error, Message = "Could not dead-letter message {MessageId} from queue {Queue} ({Reason}); the broker redelivers it.")]
    public static partial void DeadLetterFailed(this ILogger logger, string messageId, string queue, string reason);

    [LoggerMessage(EventId = 418, Level = LogLevel.Warning, Message = "The processor threw {ExceptionType} for message {MessageId} (attempt {Attempt}) from queue {Queue}; the message is handed back.")]
    public static partial void ProcessorThrew(this ILogger logger, string exceptionType, string messageId, int attempt, string queue);

    [LoggerMessage(EventId = 419, Level = LogLevel.Debug, Message = "Handed message {MessageId} from queue {Queue} back to the broker.")]
    public static partial void HandedBack(this ILogger logger, string messageId, string queue);

    [LoggerMessage(EventId = 420, Level = LogLevel.Information, Message = "Did not settle message {MessageId} from queue {Queue}: its lock was lost, so the broker redelivers it.")]
    public static partial void SettlementSkipped(this ILogger logger, string messageId, string queue);

    [LoggerMessage(EventId = 421, Level = LogLevel.Information, Message = "Opened a reply channel on queue {Queue}.")]
    public static partial void ReplyChannelOpened(this ILogger logger, string queue);

    [LoggerMessage(EventId = 422, Level = LogLevel.Information, Message = "Closed a reply channel on queue {Queue}.")]
    public static partial void ReplyChannelClosed(this ILogger logger, string queue);

    [LoggerMessage(EventId = 423, Level = LogLevel.Warning, Message = "A dead letter taken from queue {Queue} was neither removed nor released and its lock lapsed; it returns to the dead-letter queue.")]
    public static partial void DeadLetterLeaseLapsed(this ILogger logger, string queue);

    [LoggerMessage(EventId = 424, Level = LogLevel.Debug, Message = "Closing a sender or receiver for queue {Queue} failed ({Reason}).")]
    public static partial void LinkCloseFailed(this ILogger logger, string queue, string reason);

    [LoggerMessage(EventId = 425, Level = LogLevel.Warning, Message = "Stopping consumer {Consumer} on queue {Queue}: deliveries did not finish within {GracePeriod} after cancellation.")]
    public static partial void ShutdownTimedOut(this ILogger logger, string consumer, string queue, TimeSpan gracePeriod);

    [LoggerMessage(EventId = 426, Level = LogLevel.Debug, Message = "Message {MessageId} from queue {Queue} arrived while the consumer was no longer taking deliveries and was handed back.")]
    public static partial void HandedBackUnstarted(this ILogger logger, string messageId, string queue);

    [LoggerMessage(EventId = 427, Level = LogLevel.Error, Message = "Handling message {MessageId} from queue {Queue} failed unexpectedly ({ExceptionType}); the broker redelivers it when its lock lapses.")]
    public static partial void HandlingFailed(this ILogger logger, string exceptionType, string messageId, string queue);

    [LoggerMessage(EventId = 428, Level = LogLevel.Warning, Message = "Renewing the session lock on queue {Queue} failed ({Reason}); trying again.")]
    public static partial void SessionLockRenewalFailed(this ILogger logger, string queue, string reason);

    [LoggerMessage(EventId = 429, Level = LogLevel.Warning, Message = "Message {MessageId} from queue {Queue} has been in its delivery for {MaxDuration}, the lock renewal limit; the delivery's token is cancelled and the message is handed back.")]
    public static partial void DeliveryTimeLimitReached(this ILogger logger, string messageId, string queue, TimeSpan maxDuration);

    [LoggerMessage(EventId = 430, Level = LogLevel.Warning, Message = "Checking queue {Queue} before starting its consumer failed ({Reason}, {ExceptionType}); the consumer starts anyway and retries.")]
    public static partial void StartProbeFailed(this ILogger logger, string queue, string reason, string exceptionType);

    [LoggerMessage(EventId = 431, Level = LogLevel.Warning, Message = "A message of an ordered session on queue {Queue} could not be settled; the session is released once its deliveries in flight have finished, so that the broker hands the message out again before any newer one.")]
    public static partial void SessionGivenUp(this ILogger logger, string queue);

    [LoggerMessage(EventId = 432, Level = LogLevel.Warning, Message = "Service Bus refused a batch of {Count} messages for queue {Queue} ({Reason}); its messages are sent one at a time, so that only the one the broker refuses fails.")]
    public static partial void BatchRefused(this ILogger logger, string queue, string reason, int count);
}
