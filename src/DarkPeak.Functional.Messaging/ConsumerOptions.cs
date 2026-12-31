namespace DarkPeak.Functional.Messaging;

/// <summary>
/// How one consumer behaves. Build it with a <c>with</c> expression in the <c>configure</c> callback of
/// <c>AddConsumer</c>, <c>AddBatchConsumer</c> or <c>AddRequestHandler</c>; every default is the safe one.
/// </summary>
public sealed record ConsumerOptions
{
    /// <summary>Gets the queue, topic or subscription to consume. Required.</summary>
    public string Queue { get; init; } = "";

    /// <summary>Gets the consumer's name, used for the operations endpoints, the health check and logs; the queue name by default. Names are unique.</summary>
    public string? Name { get; init; }

    /// <summary>Gets how many deliveries (or, for a batch consumer, batches) are handled at once, 1 by default.</summary>
    public int MaxConcurrency { get; init; } = 1;

    /// <summary>
    /// Gets the delivery attempt at which a failing message is dead-lettered, 5 by default. It counts the physical deliveries of the
    /// message: <see cref="MessageContext.DeliveryAttempt"/> is the number it is judged on. A failure caused by an outage (see
    /// <see cref="IsOutage"/>) is not a delivery attempt that failed: the consumer holds the delivery and handles it again in place once the
    /// delay has passed and the consumer is not paused, so the count does not move and an outage never dead-letters a message.
    /// </summary>
    public int MaxDeliveryAttempts { get; init; } = 5;

    /// <summary>Gets the delay before the next attempt, from the attempt that just failed: exponential from 5 seconds, doubling, up to 5 minutes.</summary>
    public Func<int, TimeSpan> RedeliveryBackoff { get; init; } = Backoff.Exponential(TimeSpan.FromSeconds(5), 2.0, TimeSpan.FromMinutes(5));

    /// <summary>
    /// Gets the resilience policy that wraps each handler call (retry, circuit breaker, timeout, bulkhead, rate limit). It must be a
    /// <c>ResiliencePolicy&lt;Error&gt;</c>, because a handler fails with any <see cref="Error"/>. Use
    /// <see cref="ResiliencePolicyName"/> to resolve a shared keyed policy from dependency injection instead.
    /// </summary>
    public ResiliencePolicy<Error>? Resilience { get; init; }

    /// <summary>Gets the name of a keyed <see cref="ResiliencePolicy{TError}"/> to resolve from dependency injection.</summary>
    public string? ResiliencePolicyName { get; init; }

    /// <summary>
    /// Gets a value indicating whether a failure caused by an open circuit pauses the consumer until the circuit may close; <c>true</c> by default.
    /// Messages are then left on the broker instead of being taken and failed one by one.
    /// </summary>
    public bool PauseWhenCircuitOpen { get; init; } = true;

    /// <summary>
    /// Gets which failures say that a local protection or the dependency, not the message, is at fault. The consumer keeps such a delivery:
    /// it waits for the delay the failure asked for (or the backoff, and never less than 10 milliseconds) and for the consumer to be running,
    /// then handles the same delivery again,
    /// without counting an attempt, so the failure never dead-letters the message. The default is an open circuit and nothing else
    /// (<see cref="CircuitBreakerOpenError"/>). A <see cref="RateLimitError"/> is an ordinary failure that honours its <c>RetryAfter</c> and
    /// counts towards <see cref="MaxDeliveryAttempts"/>. While held, the delivery occupies a concurrency slot and the broker's lock,
    /// visibility timeout or consumer timeout on it keeps running, so how long an outage can be outlasted is bounded by the broker: when
    /// the broker takes the delivery back it is delivered again with its attempt counted, like after any lost lock. A stop hands a held
    /// delivery back and never dead-letters it. Adding an error type here makes the consumer outlast that failure, at the price that a
    /// message that always crashes the dependency is no longer dead-lettered by this library (the broker's own limit still applies).
    /// </summary>
    public Func<Error, bool> IsOutage { get; init; } = static error => error is CircuitBreakerOpenError;

    /// <summary>Gets how long a stopping consumer waits for deliveries in flight before it hands them back, 20 seconds by default.</summary>
    public TimeSpan ShutdownGracePeriod { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Gets a value indicating whether messages that share an ordering key are handled one at a time, in publish order. A failed message
    /// is retried in place (the runtime waits for the backoff and calls the handler again) so that nothing overtakes it, and the transport
    /// never sees a <see cref="Redeliver"/> for a handler failure. Dead-lettering still leaves a gap: set <see cref="PauseOnDeadLetter"/> to
    /// stop the line instead. Needs an ordered queue (see the transport's documentation).
    /// </summary>
    public bool Ordered { get; init; }

    /// <summary>
    /// Gets a value indicating whether the consumer pauses itself when it dead-letters a message ("stop the line"), so that an operator
    /// looks at the cause before more messages are taken. Resume it with <see cref="IConsumerControl.ResumeAsync"/>.
    /// </summary>
    public bool PauseOnDeadLetter { get; init; }

    /// <summary>Gets the most messages a batch consumer hands to its handler at once. At least 2 for a batch consumer.</summary>
    public int MaxBatchSize { get; init; } = 1;

    /// <summary>Gets how long a batch consumer waits for a batch to fill, 200 milliseconds by default.</summary>
    public TimeSpan MaxBatchWait { get; init; } = TimeSpan.FromMilliseconds(200);

    internal string ConsumerName => Name ?? Queue;
}

/// <summary>Options of the outbox dispatcher that sends the entries staged in the outbox.</summary>
public sealed record OutboxOptions
{
    /// <summary>Gets how many entries are claimed at once, 20 by default.</summary>
    public int BatchSize { get; init; } = 20;

    /// <summary>Gets how long the dispatcher waits when there is nothing to send, 1 second by default.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how long a claim lasts before another dispatcher may take the entry over, 30 seconds by default.</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how many failed sends park an entry, 20 by default: with the default backoff (1 second, doubling, up to 5 minutes) that
    /// rides out a broker outage of about an hour before entries need a person.
    /// </summary>
    public int MaxAttempts { get; init; } = 20;

    /// <summary>Gets the delay before the next send, from the number of failed sends so far.</summary>
    public Func<int, TimeSpan> Backoff { get; init; } = Functional.Backoff.Exponential(TimeSpan.FromSeconds(1), 2.0, TimeSpan.FromMinutes(5));

    /// <summary>Gets the resilience policy that wraps each send.</summary>
    public ResiliencePolicy<Error>? Resilience { get; init; }

    /// <summary>Gets the name of a keyed <see cref="ResiliencePolicy{TError}"/> to resolve from dependency injection.</summary>
    public string? ResiliencePolicyName { get; init; }

    /// <summary>Gets how long sent entries are kept before they are purged, 1 day by default.</summary>
    public TimeSpan RetainDispatchedFor { get; init; } = TimeSpan.FromDays(1);
}
