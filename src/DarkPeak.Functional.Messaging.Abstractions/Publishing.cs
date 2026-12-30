namespace DarkPeak.Functional.Messaging;

/// <summary>Per-message overrides for <see cref="IMessagePublisher.PublishAsync{TMessage}"/> and the outbox.</summary>
public sealed record PublishOptions
{
    /// <summary>Gets the queue or topic to send to; by default the one mapped for the message type.</summary>
    public string? Destination { get; init; }

    /// <summary>Gets the logical message id; by default a new one. A consumer's inbox deduplicates on it.</summary>
    public string? MessageId { get; init; }

    /// <summary>Gets the correlation id; by default the trace id of the current activity.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Gets the key that groups messages that must be handled in publish order: a Service Bus session id, an SQS FIFO message
    /// group id, a Kafka message key. Only an ordered consumer enforces it.
    /// </summary>
    public string? OrderingKey { get; init; }

    /// <summary>
    /// Gets how long the broker holds the message back before it is delivered. Not every broker can: a send to one that cannot fails with
    /// a <see cref="PublishError"/> coded <see cref="PublishError.DeliverAfterUnsupportedCode"/> (the outbox does not carry it at all, so
    /// staging a message with a delay fails the same way).
    /// </summary>
    public TimeSpan? DeliverAfter { get; init; }
}

/// <summary>Publishes messages. Every outcome is a <c>Result</c>: a broker that is down is a <see cref="PublishError"/>, not an exception.</summary>
public interface IMessagePublisher
{
    /// <summary>Serializes the message and sends it; the result is a success only once the broker has confirmed it.</summary>
    /// <typeparam name="TMessage">The message type, mapped to a destination at registration.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message overrides.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>Success once the broker confirmed the message, or the reason it did not.</returns>
    Task<Result<Unit, Error>> PublishAsync<TMessage>(
        TMessage message, PublishOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>Per-request options for <see cref="IMessageRequester.RequestAsync{TRequest, TResponse}"/>.</summary>
public sealed record RequestOptions
{
    /// <summary>Gets the queue to send the request to; by default the one mapped for the request type.</summary>
    public string? Destination { get; init; }

    /// <summary>Gets how long to wait for the reply, 30 seconds by default.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Sends a request and waits for the reply. Every transport supports it (see <see cref="IRequestReplyTransport"/>). The reply is routed by
/// correlation id; a reply that arrives after the caller gave up is acknowledged and dropped.
/// </summary>
public interface IMessageRequester
{
    /// <summary>Sends the request and waits for the response.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="options">Per-request options.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>
    /// The response; the error the handler replied with; or a <see cref="TimeoutError"/> with code <c>REPLY_TIMEOUT</c> when
    /// no reply arrived in time.
    /// </returns>
    Task<Result<TResponse, Error>> RequestAsync<TRequest, TResponse>(
        TRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default);
}
