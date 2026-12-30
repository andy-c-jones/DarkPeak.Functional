using System.Collections.Frozen;

namespace DarkPeak.Functional.Messaging;

/// <summary>Where a reply to a request must be sent.</summary>
/// <param name="Destination">The queue, topic or direct reply-to address that replies are sent to.</param>
/// <param name="Session">
/// A discriminator inside the destination when several requesters share it: the Service Bus session id the requester listens on, or the Kafka
/// reply-instance id. A responder sends the reply with it as the <see cref="OutboundMessage.OrderingKey"/>, and the reply arrives with it as
/// the <see cref="Delivery.OrderingKey"/>. <c>null</c> when the destination alone is the address (RabbitMQ direct reply-to, an SQS reply queue).
/// </param>
public sealed record ReplyAddress(string Destination, string? Session = null);

/// <summary>A message on its way to the broker.</summary>
public sealed record OutboundMessage
{
    /// <summary>Gets the queue, topic or exchange to send to.</summary>
    public required string Destination { get; init; }

    /// <summary>
    /// Gets the logical message id, stable across retries and replays. A transport that needs a different broker-level id for a copy
    /// (because the broker deduplicates) sets its own and keeps this one in a header.
    /// </summary>
    public required string MessageId { get; init; }

    /// <summary>Gets the stable wire name of the message type (never a CLR type name); <c>null</c> for a message of unknown type.</summary>
    public string? Type { get; init; }

    /// <summary>Gets the correlation id.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets the content type of <see cref="Body"/>, such as <c>application/json</c>.</summary>
    public required string ContentType { get; init; }

    /// <summary>Gets the serialized message.</summary>
    public required ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>Gets the headers, including the W3C trace context. Names starting with <c>darkpeak-</c> belong to the library.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>
    /// Gets how long the broker holds the message back before delivering it. A transport that cannot do that for this destination or this
    /// delay (RabbitMQ without a delay mechanism, Kafka, an SQS FIFO queue, an SQS delay beyond 15 minutes) fails the send with a
    /// <see cref="PublishError"/> whose <see cref="Error.Code"/> is <see cref="PublishError.DeliverAfterUnsupportedCode"/>; it never delivers
    /// the message early or silently without the delay. The delay of a <see cref="Redeliver"/> is a different matter: every transport
    /// supports it, because the runtime's retry backoff depends on it.
    /// </summary>
    public TimeSpan? DeliverAfter { get; init; }

    /// <summary>Gets where a reply must be sent, for a request.</summary>
    public ReplyAddress? ReplyTo { get; init; }

    /// <summary>
    /// Gets the key that groups messages that must reach an ordered consumer in publish order: a Service Bus session id, an SQS FIFO
    /// message group id, a Kafka message key. RabbitMQ and the in-memory transport carry it as a header.
    /// </summary>
    public string? OrderingKey { get; init; }
}

/// <summary>A message as the broker delivered it.</summary>
public sealed record Delivery
{
    /// <summary>Gets the logical message id, from the header the publisher set; the broker's own id only when the publisher set none.</summary>
    public required string MessageId { get; init; }

    /// <summary>Gets the stable wire name of the message type, when the sender gave one.</summary>
    public string? Type { get; init; }

    /// <summary>Gets the correlation id.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets the content type of <see cref="Body"/>.</summary>
    public string? ContentType { get; init; }

    /// <summary>Gets the queue or topic the delivery came from.</summary>
    public required string Source { get; init; }

    /// <summary>Gets the serialized message.</summary>
    public required ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>
    /// Gets how many times this message has been delivered, counting this one, so the first delivery is 1. A transport takes it from the
    /// broker's own counter where there is one, and from <see cref="MessagingHeaders.DeliveryAttempt"/> where it republishes.
    /// </summary>
    public required int DeliveryAttempt { get; init; }

    /// <summary>Gets when the broker accepted the message, when it says.</summary>
    public DateTimeOffset? EnqueuedAt { get; init; }

    /// <summary>Gets the headers, including the W3C trace context.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>Gets where a reply must be sent, for a request.</summary>
    public ReplyAddress? ReplyTo { get; init; }

    /// <summary>Gets the ordering key the message was published with.</summary>
    public string? OrderingKey { get; init; }
}

/// <summary>What the runtime asks of a transport for one consumer.</summary>
public sealed record ConsumeEndpoint
{
    /// <summary>Gets the queue, topic or subscription to consume.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the consumer's name, which a transport can use for a consumer tag, a Kafka group id or a log scope.</summary>
    public required string Name { get; init; }

    /// <summary>Gets how many deliveries may be in the processor at once.</summary>
    public int MaxConcurrency { get; init; } = 1;

    /// <summary>
    /// Gets a value indicating whether messages that share an ordering key must reach the processor in publish order, with at most
    /// <see cref="MaxInFlightPerKey"/> of a key in flight and the next one handed out only after one of them is settled. The runtime
    /// retries an ordered endpoint in place and settles a key's deliveries in order, so the transport never sees a delayed
    /// <see cref="Redeliver"/> for a handler failure there; a <see cref="Redeliver"/> it does see is a handback (the consumer is stopping),
    /// and the transport returns the delivery to its place in the key's sequence rather than republishing it behind later messages.
    /// </summary>
    public bool Ordered { get; init; }

    /// <summary>
    /// Gets how many deliveries of one ordering key may be in the processor at once on an ordered endpoint, 1 by default. A batch
    /// consumer asks for its batch size, so that a batch of one key can be assembled. Deliveries of a key must <em>enter</em> the processor
    /// (the call, not its completion) in publish order. Every transport supports a window above 1 (RabbitMQ with a single active consumer and a
    /// prefetch, Service Bus with a session receiver, SQS FIFO with several messages of a message group per receive, Kafka within a partition);
    /// one that cannot returns a <see cref="MessagingConfigurationError"/> from <see cref="IMessageTransport.StartConsumingAsync"/>.
    /// </summary>
    public int MaxInFlightPerKey { get; init; } = 1;

    /// <summary>
    /// Gets the attempt at which the runtime dead-letters a failing message. A transport that declares topology uses it to set a broker-side
    /// delivery limit above it, as a backstop that the runtime's own decision normally never reaches.
    /// </summary>
    public int MaxDeliveryAttempts { get; init; } = 5;
}

/// <summary>
/// Handles one delivery and says what to do with it. The token is cancelled when the transport wants the delivery abandoned: when it is
/// stopping, when it lost the lock, when a partition was revoked. A transport must never let an exception from the processor lose the message,
/// and on an ordered endpoint it must invoke the processor for the deliveries of one key in publish order (the call, not its completion: the
/// processor may take a while to return, and a window of several deliveries of a key can be in flight). The processor can take long: it
/// holds a delivery while an outage lasts (an open circuit), so a transport should keep the delivery alive for as long as the processor
/// runs, by renewing the lock or extending the visibility where its broker needs that, and treat the broker taking the delivery back as
/// abandoning it (the token).
/// </summary>
/// <param name="delivery">The delivery.</param>
/// <param name="cancellationToken">Cancelled to abandon the delivery.</param>
/// <returns>The disposition the transport applies.</returns>
public delegate Task<Disposition> DeliveryProcessor(Delivery delivery, CancellationToken cancellationToken);

/// <summary>
/// What a broker package implements. There is no receive method that returns a <c>Result</c>: the transport owns the pump,
/// concurrency, prefetch and lock renewal, and applies the <see cref="Disposition"/> it is given. Settlement always confirms the
/// copy first and settles the original second (a crash duplicates a message, never loses one). Every transport implements this interface,
/// <see cref="IRequestReplyTransport"/> and <see cref="IDeadLetterTransport"/>.
/// </summary>
public interface IMessageTransport
{
    /// <summary>Gets the <c>messaging.system</c> value used in telemetry, such as <c>rabbitmq</c>, <c>servicebus</c>, <c>aws_sqs</c>, <c>kafka</c> or <c>in_memory</c>.</summary>
    string System { get; }

    /// <summary>Sends one message and returns success only once the broker has confirmed it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>Success once confirmed, or the failure; a broker error is never thrown.</returns>
    Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Sends several messages, one result each. Providers with a native batch send override this. It is for bulk senders: the outbox
    /// dispatcher and the replayer send one message at a time, so that every send runs under the resilience policy and settles on its own.
    /// </summary>
    /// <param name="messages">The messages.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>One result per message, in order.</returns>
    async Task<IReadOnlyList<Result<Unit, Error>>> SendBatchAsync(
        IReadOnlyList<OutboundMessage> messages, CancellationToken cancellationToken)
    {
        var results = new List<Result<Unit, Error>>(messages.Count);
        foreach (var message in messages)
            results.Add(await SendAsync(message, cancellationToken));

        return results;
    }

    /// <summary>Starts delivering the endpoint's messages to <paramref name="process"/>.</summary>
    /// <param name="endpoint">What to consume and how.</param>
    /// <param name="process">Called once per delivery, up to <see cref="ConsumeEndpoint.MaxConcurrency"/> at a time.</param>
    /// <param name="cancellationToken">Cancels starting, not the consumer; stop it through the handle.</param>
    /// <returns>A handle to pause, resume and stop the consumer, or why it could not start (a missing queue, a refused credential).</returns>
    Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken);
}

/// <summary>The state of a consumer as the transport sees it.</summary>
public enum ConsumerState
{
    /// <summary>Receiving messages.</summary>
    Running,

    /// <summary>Not receiving, because it was paused.</summary>
    Paused,

    /// <summary>The broker connection is down and the client is reconnecting (RabbitMQ recovery, every Kafka broker down).</summary>
    Recovering,

    /// <summary>The transport gave up: a fatal client error, an entity that does not exist, a credential that is refused.</summary>
    Faulted,

    /// <summary>Stopped.</summary>
    Stopped,
}

/// <summary>A consumer's state, since when, and the last error the transport saw.</summary>
/// <param name="State">The state.</param>
/// <param name="Since">When it entered that state.</param>
/// <param name="LastError">The last error the transport reported, if any.</param>
public sealed record ConsumerHandleStatus(ConsumerState State, DateTimeOffset Since, Error? LastError = null);

/// <summary>
/// Controls one running consumer. Pause and resume must not wait for the delivery that triggered them: the runtime calls them off the
/// delivery path, because a transport may wait for in-flight deliveries (Service Bus <c>StopProcessingAsync</c> does).
/// </summary>
public interface IConsumerHandle : IAsyncDisposable
{
    /// <summary>
    /// Gets the current state. The health check and the operations endpoints read it, so the transport keeps it up to date from its own
    /// error and reconnect callbacks.
    /// </summary>
    ConsumerHandleStatus Status { get; }

    /// <summary>
    /// Stops receiving new deliveries; deliveries already in the processor finish. The runtime repeats a call after a failure, so
    /// pausing a consumer that is already paused must be harmless.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when no new delivery will be handed out.</returns>
    Task PauseAsync(CancellationToken cancellationToken);

    /// <summary>Starts receiving again. Resuming a consumer that is already running must be harmless.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when deliveries flow again.</returns>
    Task ResumeAsync(CancellationToken cancellationToken);

    /// <summary>Stops receiving and returns once every in-flight delivery has been settled.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes when the consumer is stopped.</returns>
    Task StopAsync(CancellationToken cancellationToken);
}
