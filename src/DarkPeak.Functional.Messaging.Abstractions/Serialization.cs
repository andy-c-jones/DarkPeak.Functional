using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Turns messages into bytes and back. Bad input is a <c>Result</c>, never an exception: a payload that cannot be read is a
/// <see cref="DeserializationError"/> and goes straight to the dead-letter queue.
/// </summary>
public interface IMessageSerializer
{
    /// <summary>Gets the content type of what <see cref="Serialize{TMessage}"/> produces.</summary>
    string ContentType { get; }

    /// <summary>Serializes a message.</summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="message">The message.</param>
    /// <returns>The bytes, or a <see cref="PublishError"/> when the message cannot be serialized.</returns>
    Result<ReadOnlyMemory<byte>, Error> Serialize<TMessage>(TMessage message);

    /// <summary>Reads a message.</summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="body">The bytes.</param>
    /// <returns>The message, or a <see cref="DeserializationError"/> that never contains the payload.</returns>
    Result<TMessage, Error> Deserialize<TMessage>(ReadOnlyMemory<byte> body);
}

/// <summary>What a provider's <c>UseXxx</c> extension method receives: only the service collection.</summary>
public interface IMessagingBuilder
{
    /// <summary>Gets the service collection to register the transport and its capabilities on.</summary>
    IServiceCollection Services { get; }
}
