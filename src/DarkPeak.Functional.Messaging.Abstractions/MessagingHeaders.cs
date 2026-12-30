namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Names of the headers the messaging packages put on a message. The <c>darkpeak-</c> prefix is reserved: application
/// headers must not use it, and transports must carry these headers through unchanged.
/// </summary>
public static class MessagingHeaders
{
    /// <summary>The prefix of every header this library owns.</summary>
    public const string Prefix = "darkpeak-";

    /// <summary>The W3C trace context of the publishing span.</summary>
    public const string TraceParent = "traceparent";

    /// <summary>The W3C trace state that goes with <see cref="TraceParent"/>.</summary>
    public const string TraceState = "tracestate";

    /// <summary>
    /// How many times a transport that redelivers by republishing has already delivered the message. The broker's own
    /// counter is used where there is one; this header is for transports without it.
    /// </summary>
    public const string DeliveryAttempt = "darkpeak-delivery-attempt";

    /// <summary>On a reply: <c>ok</c> when the body is the response, <c>error</c> when it is an <see cref="Error"/>.</summary>
    public const string ReplyStatus = "darkpeak-reply-status";

    /// <summary>How many times a dead letter has been replayed.</summary>
    public const string ReplayCount = "darkpeak-replay-count";

    /// <summary>The queue a dead-lettered message came from.</summary>
    public const string OriginalQueue = "darkpeak-original-queue";

    /// <summary>The <see cref="DeadLetter.Reason"/> of a dead-lettered message.</summary>
    public const string DeadLetterReason = "darkpeak-dead-letter-reason";

    /// <summary>The type name of the error that dead-lettered the message.</summary>
    public const string DeadLetterErrorType = "darkpeak-dead-letter-error-type";

    /// <summary>The message of the error that dead-lettered the message, cut to 200 characters.</summary>
    public const string DeadLetterErrorMessage = "darkpeak-dead-letter-error-message";
}
