namespace DarkPeak.Functional.Messaging;

/// <summary>
/// A transport capability: receiving replies. A provider registers the same singleton under this interface, so a missing capability fails
/// <c>ValidateOnBuild</c> instead of the first request. All four providers implement it, each with what its broker offers: RabbitMQ direct
/// reply-to, a session on a Service Bus reply queue, a private reply queue on SQS and a reply topic with an instance filter on Kafka.
/// A reply is routed by <see cref="Delivery.CorrelationId"/>, so a channel never needs to know what was asked.
/// </summary>
public interface IRequestReplyTransport
{
    /// <summary>
    /// Starts listening for replies addressed to this instance and returns where responders must send them. The channel owns every broker
    /// resource it creates (a temporary queue, a session, a consumer group) and removes it when disposed; a resource a crash leaves behind
    /// must expire on its own (a queue retention period, a topic's <c>retention.ms</c>) or be swept by a name prefix.
    /// </summary>
    /// <param name="onReply">Called for every reply; it acknowledges replies that nobody waits for any more.</param>
    /// <param name="cancellationToken">Cancels opening the channel.</param>
    /// <returns>The channel, whose <see cref="IReplyChannel.Address"/> goes into the request, or why it could not open.</returns>
    Task<Result<IReplyChannel, Error>> OpenReplyChannelAsync(DeliveryProcessor onReply, CancellationToken cancellationToken);
}

/// <summary>A listening reply channel. Disposing it stops listening.</summary>
public interface IReplyChannel : IAsyncDisposable
{
    /// <summary>Gets where responders must send their reply.</summary>
    ReplyAddress Address { get; }
}

/// <summary>A message that was dead-lettered, with why.</summary>
public sealed record DeadLetteredMessage
{
    /// <summary>Gets the message as it was delivered, with its headers.</summary>
    public required Delivery Delivery { get; init; }

    /// <summary>Gets the queue it was dead-lettered from.</summary>
    public required string OriginalQueue { get; init; }

    /// <summary>Gets the reason it was dead-lettered.</summary>
    public required string Reason { get; init; }

    /// <summary>Gets the type name of the failure that caused it.</summary>
    public string? ErrorType { get; init; }

    /// <summary>Gets the failure's message, cut to 200 characters.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets when it was dead-lettered, when the broker says.</summary>
    public DateTimeOffset? DeadLetteredAt { get; init; }
}

/// <summary>A dead-lettered message that has been taken off the dead-letter queue and must be settled one way or the other.</summary>
public interface IDeadLetterLease
{
    /// <summary>Gets the message.</summary>
    DeadLetteredMessage Message { get; }

    /// <summary>Removes the message from the dead-letter queue for good.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success once removed.</returns>
    Task<Result<Unit, Error>> RemoveAsync(CancellationToken cancellationToken);

    /// <summary>Gives the message back to the dead-letter queue untouched.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success once released.</returns>
    Task<Result<Unit, Error>> ReleaseAsync(CancellationToken cancellationToken);
}

/// <summary>
/// An optional transport capability: reading and moving dead letters. Dead-letter replay and the operations endpoints need it, and every
/// provider implements it: a dead-letter sub-queue (Service Bus), a dead-letter queue (RabbitMQ, SQS) or a dead-letter topic (Kafka).
/// </summary>
public interface IDeadLetterTransport
{
    /// <summary>Reads up to <paramref name="max"/> dead letters of a queue without removing or locking them.</summary>
    /// <param name="queue">The source queue, not the dead-letter queue.</param>
    /// <param name="max">The most to read.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The dead letters, oldest first where the broker allows.</returns>
    Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(string queue, int max, CancellationToken cancellationToken);

    /// <summary>Takes up to <paramref name="max"/> dead letters of a queue; each lease must be removed or released.</summary>
    /// <param name="queue">The source queue, not the dead-letter queue.</param>
    /// <param name="max">The most to take.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One lease per message taken.</returns>
    Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(string queue, int max, CancellationToken cancellationToken);
}
