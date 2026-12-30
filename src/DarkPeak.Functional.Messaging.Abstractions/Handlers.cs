namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Handles one message. The returned <c>Result</c> is the whole outcome: success acknowledges the message, and a failure
/// is classified by its error type to retry it or dead-letter it. A handler never touches the broker, and an exception it
/// throws is turned into an <see cref="InternalError"/> and retried like any other transient failure.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public interface IMessageHandler<in TMessage>
{
    /// <summary>Handles the message.</summary>
    /// <param name="message">The deserialized message.</param>
    /// <param name="context">What is known about the delivery.</param>
    /// <param name="cancellationToken">Cancelled when the consumer is stopping or the transport abandons the delivery.</param>
    /// <returns>Success to acknowledge, or the failure that decides retry or dead-letter.</returns>
    Task<Result<Unit, Error>> HandleAsync(TMessage message, MessageContext context, CancellationToken cancellationToken);
}

/// <summary>One message of a batch together with what is known about its delivery.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <param name="Message">The deserialized message.</param>
/// <param name="Context">What is known about the delivery.</param>
public sealed record BatchItem<TMessage>(TMessage Message, MessageContext Context);

/// <summary>
/// Handles several messages at once, for work that is cheaper in bulk such as a database insert. Messages are assembled in
/// arrival order, and a message that has failed before is handled in a batch of its own. On an ordered consumer a batch holds
/// messages of one ordering key only, in publish order, and the results are read as a sequence: the runtime acknowledges the successes
/// before the first failure, settles that failure (retrying it in place, alone), and ignores every result after it, so those items
/// are handled again, in order, once the failing one is settled. A handler for an ordered consumer should therefore stop at its first
/// failure and return a failure for the rest.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public interface IBatchMessageHandler<TMessage>
{
    /// <summary>Handles the batch.</summary>
    /// <param name="batch">The messages, in arrival order.</param>
    /// <param name="cancellationToken">Cancelled when the consumer is stopping.</param>
    /// <returns>
    /// One result per item, in the order of <paramref name="batch"/>. A failed item is settled on its own and the others
    /// are acknowledged; a different number of results fails every item.
    /// </returns>
    Task<IReadOnlyList<Result<Unit, Error>>> HandleAsync(IReadOnlyList<BatchItem<TMessage>> batch, CancellationToken cancellationToken);
}

/// <summary>
/// Handles a request and answers it. A <c>Failure</c> that is a final answer (not found, validation, conflict ...) is sent
/// to the caller as the reply; a transient failure is retried like a message failure, so the caller waits.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
public interface IRequestHandler<in TRequest, TResponse>
{
    /// <summary>Handles the request.</summary>
    /// <param name="request">The deserialized request.</param>
    /// <param name="context">What is known about the delivery.</param>
    /// <param name="cancellationToken">Cancelled when the consumer is stopping.</param>
    /// <returns>The response, or the failure to send back to the caller.</returns>
    Task<Result<TResponse, Error>> HandleAsync(TRequest request, MessageContext context, CancellationToken cancellationToken);
}
