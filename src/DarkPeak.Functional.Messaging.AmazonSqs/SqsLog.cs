using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

// Event ids 701 to 799 belong to this package. Nothing that reaches a message is ever logged: not the body, not a header value, not an
// error message from a handler. Queue names, logical message ids, counts and SQS error codes are all that appears here.
internal static partial class SqsLog
{
    [LoggerMessage(EventId = 701, EventName = "SqsConsumerStarted", Level = LogLevel.Information,
        Message = "Consuming SQS queue {Queue} with concurrency {Concurrency} (ordered: {Ordered}).")]
    public static partial void ConsumerStarted(ILogger logger, string queue, int concurrency, bool ordered);

    [LoggerMessage(EventId = 702, EventName = "SqsConsumerStopped", Level = LogLevel.Information,
        Message = "Stopped consuming SQS queue {Queue}.")]
    public static partial void ConsumerStopped(ILogger logger, string queue);

    [LoggerMessage(EventId = 703, EventName = "SqsReceiveFailed", Level = LogLevel.Warning,
        Message = "Receiving from SQS queue {Queue} failed ({Code}); trying again in {RetryInSeconds:F1}s.")]
    public static partial void ReceiveFailed(ILogger logger, string queue, string code, double retryInSeconds);

    [LoggerMessage(EventId = 704, EventName = "SqsConsumerFaulted", Level = LogLevel.Error,
        Message = "SQS queue {Queue} cannot be consumed ({Code}); the consumer keeps trying at a low rate.")]
    public static partial void ConsumerFaulted(ILogger logger, string queue, string code);

    [LoggerMessage(EventId = 705, EventName = "SqsQueueCreated", Level = LogLevel.Information,
        Message = "Created SQS queue {Queue}.")]
    public static partial void QueueCreated(ILogger logger, string queue);

    [LoggerMessage(EventId = 706, EventName = "SqsQueueKept", Level = LogLevel.Debug,
        Message = "SQS queue {Queue} already exists; its configuration is left unchanged.")]
    public static partial void QueueKept(ILogger logger, string queue);

    [LoggerMessage(EventId = 707, EventName = "SqsDeadLetterCopyFailed", Level = LogLevel.Error,
        Message = "Copying message {MessageId} of SQS queue {Queue} to the dead-letter queue failed ({Code}); the original is left on the queue and becomes visible again.")]
    public static partial void DeadLetterCopyFailed(ILogger logger, string queue, string messageId, string code);

    [LoggerMessage(EventId = 708, EventName = "SqsDeadLettered", Level = LogLevel.Debug,
        Message = "Message {MessageId} of SQS queue {Queue} was copied to {DeadLetterQueue}.")]
    public static partial void DeadLettered(ILogger logger, string queue, string messageId, string deadLetterQueue);

    [LoggerMessage(EventId = 709, EventName = "SqsSettlementFailed", Level = LogLevel.Warning,
        Message = "Settling a message of SQS queue {Queue} with {Operation} failed ({Code}); it may be delivered again.")]
    public static partial void SettlementFailed(ILogger logger, string queue, string operation, string code);

    [LoggerMessage(EventId = 710, EventName = "SqsVisibilityExtensionFailed", Level = LogLevel.Warning,
        Message = "Extending the visibility of messages of SQS queue {Queue} failed ({Code}).")]
    public static partial void VisibilityExtensionFailed(ILogger logger, string queue, string code);

    [LoggerMessage(EventId = 711, EventName = "SqsDeliveryLost", Level = LogLevel.Warning,
        Message = "Message {MessageId} of SQS queue {Queue} can no longer be held ({Reason}); its processor is told to abandon it and the broker delivers it again.")]
    public static partial void DeliveryLost(ILogger logger, string queue, string messageId, string reason);

    [LoggerMessage(EventId = 712, EventName = "SqsProcessorFailed", Level = LogLevel.Warning,
        Message = "The processor of SQS queue {Queue} threw {ExceptionType} for message {MessageId}; the message is handed back.")]
    public static partial void ProcessorFailed(ILogger logger, string queue, string messageId, string exceptionType);

    [LoggerMessage(EventId = 713, EventName = "SqsEnvelopeUnreadable", Level = LogLevel.Debug,
        Message = "SQS message {SqsMessageId} of queue {Queue} has an unreadable darkpeak envelope and is delivered as a plain message.")]
    public static partial void EnvelopeUnreadable(ILogger logger, string queue, string sqsMessageId);

    [LoggerMessage(EventId = 714, EventName = "SqsHandedBack", Level = LogLevel.Debug,
        Message = "Handed {Count} messages back to SQS queue {Queue}.")]
    public static partial void HandedBack(ILogger logger, string queue, int count);

    [LoggerMessage(EventId = 715, EventName = "SqsReplyQueueCreated", Level = LogLevel.Debug,
        Message = "Created reply queue {Queue}.")]
    public static partial void ReplyQueueCreated(ILogger logger, string queue);

    [LoggerMessage(EventId = 716, EventName = "SqsReplyQueueDeleted", Level = LogLevel.Debug,
        Message = "Deleted reply queue {Queue}.")]
    public static partial void ReplyQueueDeleted(ILogger logger, string queue);

    [LoggerMessage(EventId = 717, EventName = "SqsReplyQueueDeleteFailed", Level = LogLevel.Warning,
        Message = "Deleting reply queue {Queue} failed ({Code}); a later sweep removes it once its heartbeat is stale.")]
    public static partial void ReplyQueueDeleteFailed(ILogger logger, string queue, string code);

    [LoggerMessage(EventId = 718, EventName = "SqsReplyQueueSwept", Level = LogLevel.Information,
        Message = "Deleted abandoned reply queue {Queue}, whose heartbeat was {AgeMinutes:F0} minutes old.")]
    public static partial void ReplyQueueSwept(ILogger logger, string queue, double ageMinutes);

    [LoggerMessage(EventId = 719, EventName = "SqsReplyQueueSweepFailed", Level = LogLevel.Warning,
        Message = "Sweeping abandoned reply queues failed ({Code}); abandoned queues stay until a later sweep succeeds.")]
    public static partial void ReplyQueueSweepFailed(ILogger logger, string code);

    [LoggerMessage(EventId = 720, EventName = "SqsReplyQueueUntagged", Level = LogLevel.Warning,
        Message = "Reply queue {Queue} was created without tags ({Code}), so no other instance can sweep it if this one crashes.")]
    public static partial void ReplyQueueUntagged(ILogger logger, string queue, string code);

    [LoggerMessage(EventId = 721, EventName = "SqsReplyQueueHeartbeatFailed", Level = LogLevel.Warning,
        Message = "Refreshing the heartbeat of reply queue {Queue} failed ({Code}).")]
    public static partial void ReplyQueueHeartbeatFailed(ILogger logger, string queue, string code);

    [LoggerMessage(EventId = 722, EventName = "SqsSendRejected", Level = LogLevel.Debug,
        Message = "Sending to SQS queue {Queue} failed ({Code}).")]
    public static partial void SendRejected(ILogger logger, string queue, string code);

    [LoggerMessage(EventId = 723, EventName = "SqsDeadLetterLeaseLost", Level = LogLevel.Warning,
        Message = "A dead-letter lease on SQS queue {Queue} could not be extended ({Code}); the message is visible again.")]
    public static partial void DeadLetterLeaseLost(ILogger logger, string queue, string code);

    [LoggerMessage(EventId = 724, EventName = "SqsConsumerRecovered", Level = LogLevel.Information,
        Message = "SQS queue {Queue} can be received from again.")]
    public static partial void ConsumerRecovered(ILogger logger, string queue);

    [LoggerMessage(EventId = 725, EventName = "SqsDeadLetterDropped", Level = LogLevel.Warning,
        Message = "A message of {Queue} was dead-lettered, but the queue has no dead-letter queue; it is dropped.")]
    public static partial void DeadLetterDropped(ILogger logger, string queue);

    [LoggerMessage(EventId = 726, EventName = "SqsStopAbandoned", Level = LogLevel.Warning,
        Message = "{Count} messages of SQS queue {Queue} were still being processed when the consumer stopped; they become visible again after the visibility timeout.")]
    public static partial void StopAbandoned(ILogger logger, string queue, int count);

    [LoggerMessage(EventId = 727, EventName = "SqsMessageSkipped", Level = LogLevel.Warning,
        Message = "A message of SQS queue {Queue} could not be turned into a delivery ({ExceptionType}); it stays with the broker, and on an ordered queue so do the messages of its group that came with it, and they are received again when their visibility runs out.")]
    public static partial void MessageSkipped(ILogger logger, string queue, string exceptionType);
}
