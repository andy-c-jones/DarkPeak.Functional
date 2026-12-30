namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Base class for the errors the messaging packages produce. Like <c>EntityFrameworkError</c> it is not sealed, so
/// applications and other packages can derive their own, and every case is still an <see cref="Error"/>: it works with
/// <c>ResiliencePolicy&lt;Error&gt;</c>, pipelines and the JSON support unchanged. Register the cases with
/// <see cref="MessagingJsonSerializerOptionsExtensions.AddMessagingErrorTypes"/>.
/// </summary>
public record MessagingError : Error;

/// <summary>
/// The payload could not be read as the expected message. It never contains the payload itself, only where in it the
/// reader gave up, so it is safe to log and to dead-letter.
/// </summary>
public sealed record DeserializationError : MessagingError
{
    /// <summary>Gets the content type the payload claimed to have.</summary>
    public string? ContentType { get; init; }

    /// <summary>Gets the JSON path at which reading failed, when the serializer reports one.</summary>
    public string? Path { get; init; }

    /// <summary>Gets the line at which reading failed.</summary>
    public long? LineNumber { get; init; }

    /// <summary>Gets the byte position in that line at which reading failed.</summary>
    public long? BytePositionInLine { get; init; }
}

/// <summary>A message could not be handed to the broker: no route, a serialization failure, or a broker that refused it.</summary>
public sealed record PublishError : MessagingError
{
    /// <summary>The <see cref="Error.Code"/> of the failure for a message with a delivery delay that the transport cannot honour.</summary>
    public const string DeliverAfterUnsupportedCode = "DELIVER_AFTER_UNSUPPORTED";

    /// <summary>Gets the queue, topic or exchange the message was addressed to.</summary>
    public string? Destination { get; init; }
}

/// <summary>
/// The delivery names a message type this consumer has no handler for, or names none while the consumer handles several. It is a counted
/// transient failure: the message is retried with the consumer's backoff up to <c>MaxDeliveryAttempts</c>, in case the consumer is simply
/// deployed after the publisher, and then dead-lettered. Unlike a <see cref="DeserializationError"/> it says nothing about the payload.
/// </summary>
public sealed record UnknownMessageTypeError : MessagingError
{
    /// <summary>
    /// Gets the type name from the wire, cut to 128 characters. It is only as trustworthy as the sender, so it is never
    /// used as a metric tag.
    /// </summary>
    public string? TypeName { get; init; }
}

/// <summary>The transport or a registration cannot do what the endpoint asks, such as ordering on a queue without ordering support.</summary>
public sealed record MessagingConfigurationError : MessagingError;

/// <summary>
/// A handler's explicit "try again" intent, optionally after a delay. Any error that is not permanent is already
/// retried; this exists to attach a <see cref="RetryAfter"/> to a failure the handler knows will clear.
/// </summary>
public sealed record TransientError : MessagingError
{
    /// <summary>Gets the underlying failure.</summary>
    public required Error Cause { get; init; }

    /// <summary>Gets how long the broker should wait before redelivering, when the handler knows.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>A handler's explicit "this can never succeed" intent: the message is dead-lettered at once, with no further attempts.</summary>
public sealed record PermanentError : MessagingError
{
    /// <summary>Gets the underlying failure.</summary>
    public required Error Cause { get; init; }
}
