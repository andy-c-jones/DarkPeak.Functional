using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>
/// Options of the Azure Service Bus transport. Every option has a default, so <c>UseAzureServiceBus(connectionString)</c> is enough for a
/// namespace whose queues exist. The transport never creates, updates or deletes an entity: queues, their dead-letter sub-queues, the
/// session-enabled queues of ordered consumers and the reply queue are provisioned by you, with the lock duration, the maximum delivery
/// count and the time to live that suit them.
/// </summary>
public sealed record ServiceBusTransportOptions
{
    /// <summary>
    /// Gets the name of the queue replies are sent to, for request/reply. The queue must exist and must be created with sessions enabled
    /// (<c>RequiresSession</c>): every reply channel listens on a session of its own, and a responder sends the reply with that session id.
    /// Give it a short default time to live (and dead-lettering on expiry switched off), so that a reply nobody is listening for any more
    /// does not accumulate. <c>null</c> (the default) means request/reply is not configured: <c>OpenReplyChannelAsync</c> then fails with a
    /// <see cref="MessagingConfigurationError"/>.
    /// </summary>
    public string? ReplyQueue { get; init; }

    /// <summary>
    /// Gets the longest a delivery's lock is renewed, 5 minutes by default (what the Service Bus SDK's own processor does). A handler that
    /// needs longer raises it. When the limit is reached the lock is no longer renewed, so the broker redelivers the message when the
    /// lock lapses, and the delivery's cancellation token is cancelled at that moment. On an ordered endpoint the session lock is renewed
    /// for as long as a delivery is in flight, so the limit only cancels the delivery's token and the handback follows. It also bounds how
    /// long a dead-letter lease is held without being removed or released.
    /// </summary>
    public TimeSpan MaxLockRenewalDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets how many messages the SDK may fetch ahead for an unordered consumer, 0 (nothing) by default. A prefetched message's lock
    /// starts to run when it is fetched, not when it reaches the processor, so raise it only for a queue whose lock duration is long
    /// compared with the time a handler takes. Ordered (session) consumers never prefetch: an abandoned message would not keep its place.
    /// </summary>
    public int PrefetchCount { get; init; }

    /// <summary>
    /// Gets how long one receive call waits for a message before it returns empty and the pump asks again, 10 seconds by default. It
    /// bounds how late a recovered connection is noticed on an idle queue. Pausing and stopping cancel a wait at once.
    /// </summary>
    public TimeSpan ReceiveWaitTime { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long an ordered consumer keeps a session without a message and without a delivery in flight before it releases the session
    /// for another receiver, 5 seconds by default.
    /// </summary>
    public TimeSpan SessionIdleTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets how long stopping a consumer waits, after its cancellation token has been cancelled, for the deliveries in flight to notice
    /// the cancelled token, be handed back and be settled, 10 seconds by default.
    /// </summary>
    public TimeSpan ShutdownGracePeriod { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long taking dead letters waits for the next one before it concludes that the dead-letter queue is drained, 1 second by
    /// default.
    /// </summary>
    public TimeSpan DeadLetterWaitTime { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets the options of the <see cref="ServiceBusClient"/> the transport creates, such as the transport type (AMQP over web sockets) or
    /// the retry options. They apply only to <c>UseAzureServiceBus</c> with a connection string or a credential; a client you pass in
    /// keeps the options you gave it.
    /// </summary>
    public ServiceBusClientOptions? ClientOptions { get; init; }

    internal void Validate()
    {
        Positive(MaxLockRenewalDuration, nameof(MaxLockRenewalDuration));
        Positive(ReceiveWaitTime, nameof(ReceiveWaitTime));
        Positive(SessionIdleTimeout, nameof(SessionIdleTimeout));
        Positive(ShutdownGracePeriod, nameof(ShutdownGracePeriod));
        Positive(DeadLetterWaitTime, nameof(DeadLetterWaitTime));
        ArgumentOutOfRangeException.ThrowIfNegative(PrefetchCount);
        if (ReplyQueue is not null && string.IsNullOrWhiteSpace(ReplyQueue))
            throw new ArgumentException("The reply queue name must not be empty; leave it null when request/reply is not used.", nameof(ReplyQueue));
    }

    private static void Positive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(name, value, "The value must be greater than zero.");
    }
}
