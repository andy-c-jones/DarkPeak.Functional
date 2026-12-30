using System.Collections.Frozen;

namespace DarkPeak.Functional.Messaging;

/// <summary>What a handler learns about the delivery it is handling.</summary>
public sealed record MessageContext
{
    /// <summary>Gets the logical id of the message. It is stable across redeliveries, retries and replays.</summary>
    public required string MessageId { get; init; }

    /// <summary>Gets the stable wire name of the message type, when the sender gave one.</summary>
    public string? Type { get; init; }

    /// <summary>Gets the correlation id, which defaults to the trace id of the publishing span.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets the queue or topic the message was received from.</summary>
    public required string Source { get; init; }

    /// <summary>Gets how many times this message has been delivered, starting at 1.</summary>
    public required int DeliveryAttempt { get; init; }

    /// <summary>Gets a value indicating whether this is not the first delivery, so the handler's effects may already have happened.</summary>
    public bool IsRedelivery => DeliveryAttempt > 1;

    /// <summary>Gets when the broker accepted the message, when it says.</summary>
    public DateTimeOffset? EnqueuedAt { get; init; }

    /// <summary>Gets the ordering key the message was published with.</summary>
    public string? OrderingKey { get; init; }

    /// <summary>Gets the message headers, including the trace context and the reserved <c>darkpeak-</c> ones.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = FrozenDictionary<string, string>.Empty;
}

/// <summary>
/// Gives a message type its stable wire name. There is no fallback to the CLR type name: a name is part of the contract
/// with every other service and must survive a rename. A type without a name carries no type on the wire, which only a consumer with a
/// single handler accepts; a consumer of several types on one queue rejects a type without a name when the application is built.
/// A name is lower-case letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, at most 128 characters.
/// </summary>
/// <param name="name">The wire name, such as <c>order.placed</c>.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false)]
public sealed class MessageTypeAttribute(string name) : Attribute
{
    /// <summary>Gets the wire name publishers send and consumers dispatch on.</summary>
    public string Name { get; } = name;

    /// <summary>Gets earlier names that old publishers may still send.</summary>
    public string[] Aliases { get; init; } = [];
}
