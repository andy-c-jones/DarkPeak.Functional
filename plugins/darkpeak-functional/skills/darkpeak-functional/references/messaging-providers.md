# Messaging providers

Use when connecting `DarkPeak.Functional.Messaging` ([messaging](messaging.md)) to a broker. The consumers, publishers, handlers and options are the same for every provider; only the `Use...` line and the broker's provisioning change. Every provider implements the same transport contract: consuming with per-message acknowledge, redelivery and dead-letter, publishing with `Result`, request/reply and dead-letter access. Retries are confirmed before the original message is settled, so a retry is never lost: if the copy cannot be confirmed, the original stays unsettled and the broker delivers it again.

| Package | Entry point | Broker needs |
|---|---|---|
| `DarkPeak.Functional.Messaging.RabbitMQ` | `UseRabbitMQ(IConnectionFactory, declareQueues = true, useQuorumQueues = false)` | RabbitMQ 4.x. Keep automatic connection and topology recovery enabled on the factory |
| `DarkPeak.Functional.Messaging.Kafka` | `UseKafka(bootstrapServers)` or `UseKafka(KafkaTransportOptions)` | A Kafka cluster. Source topics must already exist. The package uses `Confluent.Kafka`, which brings the native `librdkafka` |

Each package is added next to the runtime: `dotnet add package DarkPeak.Functional.Messaging.RabbitMQ` (or `.Kafka`).

```csharp
public static class ProviderRegistration
{
    // Start consumers before sending: the consumer declares its queue, and a send to a queue that does not exist yet
    // fails with a PublishError (mandatory publishing), it is never dropped silently.
    // With declareQueues: false, create the queues, the dead-letter queue and the retry queues yourself (see the providers reference).
    public static IServiceCollection AddRabbitMqMessaging(this IServiceCollection services, Uri broker) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseRabbitMQ(new ConnectionFactory { Uri = broker }, declareQueues: true, useQuorumQueues: true)
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));

    // Source topics must exist. With DeclareTopology (the default) the transport creates the retry topics, the
    // dead-letter topic and the reply topic. Kafka cannot delay a message, so DeliverAfter is rejected.
    public static IServiceCollection AddKafkaMessaging(this IServiceCollection services, string bootstrapServers) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseKafka(new KafkaTransportOptions
            {
                Client = new ClientConfig { BootstrapServers = bootstrapServers },
                GroupIdPrefix = "billing-",
            })
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));
}
```

## What each provider can do

| | RabbitMQ | Kafka |
|---|---|---|
| Delayed redelivery | TTL retry queues `<queue>.retry.<ms>` (250 ms, doubling; a delay is rounded up to a tier) that dead-letter back to the source | Retry topics `<topic>.retry.0` (immediate), `.1` (up to 30 s) and `.2` (longer) |
| `PublishOptions.DeliverAfter` | Rejected: `PublishError` code `DELIVER_AFTER_UNSUPPORTED`, nothing sent | Rejected the same way |
| Ordering source | A single-active-consumer queue, for an ordered consumer | A topic keyed by the ordering key |
| Dead letters | `<queue>.dead-letter` | `<topic>.dead-letter` |
| Request/reply | Direct reply-to | A shared reply topic, `darkpeak.replies` |
| Delivery count | Counted by the runtime in a header on every republish; quorum queues add the broker's own `delivery-limit` as a backstop (10 times `MaxDeliveryAttempts`) | Counted in a header on every republish. Kafka has no native count, so a crash before settlement can repeat an attempt |

## RabbitMQ

- The transport publishes through the default exchange with mandatory publishing and publisher confirms. A send to a queue that does not exist, or any unroutable message, returns a `PublishError`; it is never a silent drop. Every retry and dead-letter copy is also published mandatory with confirms, and the original is settled only after the confirm.
- With `declareQueues: true` the consumer declares its durable source queue and dead-letter queue at startup and the delay queues on demand, so **start consumers before sending**. `useQuorumQueues: true` declares quorum queues.
- With `declareQueues: false`, provision everything yourself: the source queue (single-active-consumer for an ordered consumer), `<queue>.dead-letter`, and quorum TTL queues `<queue>.retry.<milliseconds>` starting at 250 ms and doubling, each dead-lettering back to the source. Delays round up to a tier.
- Retries are republished with a counted attempt header, including zero-delay retries: RabbitMQ's `redelivered` flag cannot count repeated immediate retries.
- Request/reply uses direct reply-to. Opening the reply channel needs permission to create and delete one temporary exclusive queue **even with declarations off**. Direct replies are volatile, auto-acknowledged and at most once, so a lost reply is a `REPLY_TIMEOUT` for the caller, not a duplicate.
- Reading dead letters has no non-destructive peek in RabbitMQ: the transport reads without acknowledging and returns the messages by closing the channel, which can change their order and briefly hides them from other readers.
- Ordering: an ordered consumer needs a single-active-consumer queue. The runtime keeps one message per ordering key in flight (a window of `MaxBatchSize` for an ordered batch consumer) and retries a failure in place. A paused ordered consumer keeps its subscription, because cancelling it would promote a standby consumer that could process later messages first.

## Kafka

- `Client` is the Confluent `ClientConfig`: bootstrap servers, TLS and SASL belong there. The consumer's `Name` is its group id (with `GroupIdPrefix` in front), so give each consumer of a topic a distinct name when two services read the same topic.
- Source topics must be provisioned by you. With `DeclareTopology` (default `true`) the transport creates the missing `.retry.0`, `.retry.1`, `.retry.2`, `.dead-letter` and reply topics on first use.
- Offsets: the transport stores the offset of the contiguous prefix of settled records per partition (a watermark), so one failing record does not block the acknowledgement of its neighbours, and a retry or dead letter is confirmed on its own topic before the original offset moves. A crash before settlement repeats the delivery.
- Ordering is per partition and per key, and only while the partition count of the topic does not change. Ordered consumers keep one message per key in flight (a window of `MaxBatchSize` for an ordered batch consumer) and retry in place. Retries on unordered consumers use separate topics and can overtake earlier records.
- Rebalances: the in-flight handlers of a revoked partition are cancelled and given `RebalanceGracePeriod` (5 s) to report back. The new owner continues from the last stored offset, so a record that was in flight can be handled again: handlers must be idempotent.
- Request/reply: each requester listens on the shared reply topic for its own instance key; a newly declared reply topic keeps messages for five minutes.

## When a broker takes a delivery back

- RabbitMQ closes the channel (for example past `consumer_timeout`) and returns every unacknowledged message; Kafka revokes the partition at a rebalance. The runtime abandons the work it still holds (the handler's token is cancelled, a held outage or in-place retry stops) and the old owner settles nothing.
- What the redelivery does to `DeliveryAttempt` is the broker's: RabbitMQ marks it redelivered and the runtime adds one to its counted header; Kafka has no count, so a record in flight can be handled again with the same attempt number. Handlers must be idempotent.
- A batch handler call is shared by its items: if the broker takes back only some of them the call is not cancelled, it runs on for the rest, and a lost item's result is dropped unsettled. The call is cancelled only when every item is gone or the shutdown grace period ends.
- The in-memory transport counts what is in flight per ordering key on the queue, so ordering holds across every ordered consumer of the queue, and it forgets idle keys.

## Testing and CI

Everything below `ITransportHarness` and the shared contract suites in `tests/Messaging.Contracts` runs against the in-memory transport on a developer machine without Docker. The real brokers run in CI only, through Testcontainers (`rabbitmq:4.2-alpine`, Kafka `cp-kafka:7.7.1` in KRaft mode): offline tests of an adapter prove its mapping and failure handling, not the behavior of a live broker. A change to an adapter needs the Docker-backed suites green in CI before it is trusted.

## Do not hand-roll

- Retry queues, TTL tiers, retry topics, delay headers or a dead-letter exchange: the transport and the runtime own them.
- Direct use of `IModel`, `IChannel`, `IConsumer<,>` or the SDK's acknowledgement calls next to the runtime on the same queue.
- A request/response pair of queues with correlation ids.

## Gotchas

- Start RabbitMQ consumers before publishers when `declareQueues` is on; a send to an undeclared queue is a `PublishError`.
- A Kafka source topic that does not exist is not created for you.
- Dead letters live on the broker the provider talks to: replay and the operations endpoints need that provider, not another.
- Never reuse one `Name` for two consumers of the same Kafka topic in one group unless you want them to share the work.
- `DeliverAfter` never reaches RabbitMQ or Kafka. Use the outbox for scheduled work, and the consumer's backoff for delayed retry.

Writing a transport yourself is possible but rarely right. The contract is `IMessageTransport` (`ConsumeEndpoint`, `Delivery`, `DeliveryProcessor`, `IConsumerHandle`, `ConsumerHandleStatus`, `ConsumerState`, `OutboundMessage`), with the optional capabilities `IRequestReplyTransport` (`IReplyChannel`, `ReplyAddress`) and `IDeadLetterTransport` (`IDeadLetterLease`). Run the shared suites in `tests/Messaging.Contracts` against it.

API index: `RabbitMqMessagingBuilderExtensions`, `UseRabbitMQ`, `RabbitMqTransport`, `KafkaMessagingBuilderExtensions`, `UseKafka`, `KafkaTransport`, `KafkaTransportOptions`, `IMessageTransport`, `ConsumeEndpoint`, `Delivery`, `DeliveryProcessor`, `IConsumerHandle`, `ConsumerHandleStatus`, `ConsumerState`, `OutboundMessage`, `IRequestReplyTransport`, `IReplyChannel`, `ReplyAddress`, `IDeadLetterTransport`, `IDeadLetterLease`
