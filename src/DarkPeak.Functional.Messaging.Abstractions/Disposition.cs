namespace DarkPeak.Functional.Messaging;

/// <summary>
/// What a transport must do with one delivery, as data. The runtime decides it from the handler's <c>Result</c> and the
/// transport applies it, so a handler never talks to the broker and the decision can be tested without one.
/// </summary>
public closed record Disposition;

/// <summary>The delivery was handled: remove it from the queue.</summary>
public sealed record Acknowledge : Disposition;

/// <summary>
/// Give the delivery back so it is delivered again, after <paramref name="Delay"/> when one is given, with its attempt
/// count increased by one. The transport must confirm the redelivery copy before it settles the original.
/// </summary>
/// <param name="Delay">How long to wait before the next delivery; <c>null</c> or zero means as soon as possible.</param>
public sealed record Redeliver(TimeSpan? Delay) : Disposition;

/// <summary>Move the delivery to the dead-letter destination and settle the original, keeping the reason with it.</summary>
/// <param name="Reason">A short, low-cardinality reason such as <c>MaxDeliveryAttemptsExceeded</c> or <c>Permanent: ValidationError</c>.</param>
/// <param name="Error">The failure that caused it; a transport stores its type name and a truncated message, never the payload.</param>
public sealed record DeadLetter(string Reason, Error Error) : Disposition;
