# Messaging providers

Use when connecting `DarkPeak.Functional.Messaging` ([messaging](messaging.md)) to a broker. The consumers, publishers, handlers and options are the same for every provider; only the `Use...` line and the broker's provisioning change. Every provider implements the same transport contract: consuming with per-message acknowledge, redelivery and dead-letter, publishing with `Result`, request/reply and dead-letter access. Retries are confirmed before the original message is settled, so a retry is never lost: if the copy cannot be confirmed, the original stays unsettled and the broker delivers it again.

| Package | Entry point | Broker needs |
|---|---|---|
| `DarkPeak.Functional.Messaging.RabbitMQ` | `UseRabbitMQ(IConnectionFactory, declareQueues = true, useQuorumQueues = false)` | RabbitMQ 4.x. Keep automatic connection and topology recovery enabled on the factory |
| `DarkPeak.Functional.Messaging.Kafka` | `UseKafka(bootstrapServers)` or `UseKafka(KafkaTransportOptions)` | A Kafka cluster. Source topics must already exist. The package uses `Confluent.Kafka`, which brings the native `librdkafka` |
| `DarkPeak.Functional.Messaging.AzureServiceBus` | `UseAzureServiceBus(connectionString)`, `UseAzureServiceBus(fullyQualifiedNamespace, TokenCredential)`, `UseAzureServiceBus(ServiceBusClient)` or `UseAzureServiceBus(Func<IServiceProvider, ServiceBusClient>)`, each with an optional `options => options with { ... }` | An Azure Service Bus namespace (or the emulator). Every queue, ordered (session-enabled) queue and the reply queue must already exist: the transport never creates one |

Each package is added next to the runtime: `dotnet add package DarkPeak.Functional.Messaging.RabbitMQ` (or `.Kafka`, `.AzureServiceBus`).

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

    // Every queue must exist: the transport never creates one. An ordered consumer reads a session-enabled queue, and request/reply
    // needs a session-enabled reply queue with a short time to live. The credential needs Send and Listen on the queues it uses.
    // DeliverAfter is scheduled natively, except for a message that has an ordering key, which is rejected.
    public static IServiceCollection AddServiceBusMessaging(this IServiceCollection services, string fullyQualifiedNamespace, TokenCredential credential) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseAzureServiceBus(fullyQualifiedNamespace, credential, options => options with { ReplyQueue = "replies" })
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));

    // With a connection string the transport creates the client; the defaults suit a namespace whose queues exist.
    public static IServiceCollection AddServiceBusMessaging(this IServiceCollection services, string connectionString) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseAzureServiceBus(connectionString)
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));
}
```

## What each provider can do

| | RabbitMQ | Kafka | Azure Service Bus |
|---|---|---|---|
| Delayed redelivery | TTL retry queues `<queue>.retry.<ms>` (250 ms, doubling; a delay is rounded up to a tier) that dead-letter back to the source | Retry topics `<topic>.retry.0` (immediate), `.1` (up to 30 s) and `.2` (longer) | A scheduled copy of the message under a new broker-level id; the original is completed only once the broker confirmed the copy. On an ordered (session) queue a retry happens in place instead |
| `PublishOptions.DeliverAfter` | Rejected: `PublishError` code `DELIVER_AFTER_UNSUPPORTED`, nothing sent | Rejected the same way | Scheduled natively. Rejected the same way when the message has an ordering key, because a scheduled message would be enqueued behind later messages of its session |
| Ordering source | A single-active-consumer queue, for an ordered consumer | A topic keyed by the ordering key | A session-enabled queue; the ordering key is the session id |
| Dead letters | `<queue>.dead-letter` | `<topic>.dead-letter` | The queue's own dead-letter sub-queue |
| Request/reply | Direct reply-to | A shared reply topic, `darkpeak.replies` | `ServiceBusTransportOptions.ReplyQueue`, a session-enabled queue; each requester listens on a session of its own |
| Delivery count | Counted by the runtime in a header on every republish; quorum queues add the broker's own `delivery-limit` as a backstop (10 times `MaxDeliveryAttempts`) | Counted in a header on every republish. Kafka has no native count, so a crash before settlement can repeat an attempt | The broker's delivery count plus the attempts a scheduled copy carries. An immediate redelivery abandons the message, which counts against the queue's maximum delivery count: set it at least to `MaxDeliveryAttempts` or the broker dead-letters first |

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

## Azure Service Bus

- **You provision every entity.** The transport never creates, updates or deletes a queue. Create the queues (with the lock duration and maximum delivery count that suit your handlers), a **session-enabled** queue for every ordered consumer, and, for request/reply, a session-enabled reply queue named in `ServiceBusTransportOptions.ReplyQueue` with a short time to live. A send to a missing queue is a `PublishError`; starting a consumer on one is a `MessagingConfigurationError`.
- It runs its own receive loop, not the SDK processors, and **renews the message lock while a handler runs**, up to `MaxLockRenewalDuration` (5 minutes). Past that the lock lapses, the delivery's token is cancelled and the broker redelivers; raise the limit for a longer handler. On an ordered endpoint the session lock is renewed while anything is in flight. An unordered consumer keeps one receiver for its whole run and recovers a failed receive on it, without waiting for the deliveries in flight.
- **Confirmed before settled.** A delayed redelivery first schedules a copy under a new broker-level message id (the logical id and the next attempt travel in application properties, so duplicate detection on the queue cannot swallow the retry) and completes the original only once the broker confirmed the copy. A crash in between duplicates the message and never loses it; when the copy cannot be scheduled, the original is left alone and the broker returns it when its lock lapses.
- Ordering: an ordered consumer reads a session-enabled queue, one session per ordering key, and the runtime keeps a window of messages of that key in flight (one message for a single-message consumer, `MaxBatchSize` for an ordered batch consumer). A retry happens in place, so nothing overtakes it; a handback abandons the message in place so it comes first again, and the consumer takes nothing newer until what is in flight has settled. Handback is best-effort for a window already running: a delivery inside the processor is not recalled, so the no-overtaking guarantee rests on the runtime keeping a key's window in order, not on the broker taking back a running delivery. If the broker does not confirm a complete, abandon or dead-letter, the consumer releases the session once what is in flight has finished, and backs off.
- A plain send uses the logical message id as the broker message id, so **duplicate detection** on the queue (if you enable it) absorbs an outbox re-send of the same message. A scheduled send (`DeliverAfter`) is native, except with an ordering key: that is rejected with `DELIVER_AFTER_UNSUPPORTED`. A queue the connection cannot reach is a `PublishError` result, not a thrown exception.
- `SendBatchAsync` returns one result per message in input order and sends natively per destination; a native batch never mixes ordering keys. The transport refuses a message before sending (`MESSAGE_ID_REQUIRED`, `HEADER_TOO_LARGE` over 32 KB per value, `HEADER_TOTAL_TOO_LARGE` over 64 KB in all, `ORDERING_KEY_TOO_LONG`, `MESSAGE_TOO_LARGE`) and that message fails alone. When the broker refuses a whole batch for a reason that can be about one message (too large, a non-transient general error, an invalid or unsupported message), the messages are sent again one at a time so only the offender fails; after a transient failure, a missing entity, a refused credential or a full entity the whole batch fails and nothing is re-sent.
- **Ordered sends stop at the first failure.** The messages of one ordering key to one destination in one call are sent in order; the first failure (the broker's or the transport's own refusal) is reported as it is, every later message of that key fails with `ORDER_BLOCKED` and is **not sent**, and the messages before it are sent. Other keys, the same key on another destination and unkeyed messages are not held back. If the destination cannot be reached, nothing of it is sent and a refused message still reports its own reason.
- **Request/reply** listens on a session of `ReplyQueue` with a unique id; the responder sends the reply to that queue with that session id. Replies for a requester that is gone wait until the queue's time to live removes them.
- **Dead letters** are read from the queue's dead-letter sub-queue: listing is a non-destructive peek; taking them leases them under a lock the transport renews, and the runtime removes a dead letter only after its replay was confirmed.
- Registration takes a connection string, a namespace with a `TokenCredential` (needs Send and Listen on the queues), a `ServiceBusClient` you own, or a factory over the `IServiceProvider`. Logs name the queue, the logical message id and the attempt, never a payload, header value, ordering key, session id, correlation id or SDK exception text.

## When a broker takes a delivery back

- RabbitMQ closes the channel (for example past `consumer_timeout`) and returns every unacknowledged message; Kafka revokes the partition at a rebalance; Service Bus loses a message or session lock. The runtime abandons the work it still holds (the handler's token is cancelled, a held outage or in-place retry stops) and the old owner settles nothing.
- What the redelivery does to `DeliveryAttempt` is the broker's: RabbitMQ marks it redelivered and the runtime adds one to its counted header; Service Bus counts the delivery; Kafka has no count, so a record in flight can be handled again with the same attempt number. Handlers must be idempotent.
- A batch handler call is shared by its items: if the broker takes back only some of them the call is not cancelled, it runs on for the rest, and a lost item's result is dropped unsettled. The call is cancelled only when every item is gone or the shutdown grace period ends.
- The in-memory transport tracks what is in flight per ordering key on the queue, together with the consumer that holds it: a key belongs to the consumer that holds its first delivery, and only that consumer may take more of it (up to its window) until nothing of the key is in flight. So ordering holds across every ordered consumer of the queue, a second consumer can never split a key into a lane of its own, and idle keys are forgotten.

## Testing and CI

Everything below `ITransportHarness` and the shared contract suites in `tests/Messaging.Contracts` runs against the in-memory transport on a developer machine without Docker. The real brokers run in CI only, through Testcontainers (`rabbitmq:4.2-alpine`, Kafka `cp-kafka:7.7.1` in KRaft mode) and, for Azure Service Bus, a throwaway Service Bus emulator with its SQL Server container in the `servicebus-emulator` job (the suite drains its queues, so it only accepts a local development-emulator connection string and fails, never skips, on anything else; the job reads its TRX with the shared `.github/scripts/Assert-TestResults.ps1` and fails unless at least 18 cases passed and none was skipped or failed). Offline tests of an adapter prove its mapping and failure handling (the Service Bus ones run against an in-process fake broker), not the behavior of a live broker. A change to an adapter needs the Docker-backed suites green in CI before it is trusted.

## Do not hand-roll

- Retry queues, TTL tiers, retry topics, scheduled copies, delay headers or a dead-letter exchange: the transport and the runtime own them.
- Direct use of `IModel`, `IChannel`, `IConsumer<,>`, `ServiceBusProcessor` or the SDK's acknowledgement calls next to the runtime on the same queue.
- A request/response pair of queues with correlation ids.

## Gotchas

- Start RabbitMQ consumers before publishers when `declareQueues` is on; a send to an undeclared queue is a `PublishError`.
- A Kafka source topic that does not exist is not created for you. Neither is any Service Bus queue.
- A Service Bus queue's maximum delivery count must be at least `MaxDeliveryAttempts`; an ordered consumer and the reply queue need session-enabled queues.
- Dead letters live on the broker the provider talks to: replay and the operations endpoints need that provider, not another.
- Never reuse one `Name` for two consumers of the same Kafka topic in one group unless you want them to share the work.
- `DeliverAfter` never reaches RabbitMQ or Kafka, and Service Bus rejects it with an ordering key. Use the outbox for scheduled work, and the consumer's backoff for delayed retry.
- A Service Bus `SendBatchAsync` result of `ORDER_BLOCKED` means the message was **not sent** because an earlier message of its ordering key failed in the same call: resend from the first failure, in order, not just the failed message.

Writing a transport yourself is possible but rarely right. The contract is `IMessageTransport` (`ConsumeEndpoint`, `Delivery`, `DeliveryProcessor`, `IConsumerHandle`, `ConsumerHandleStatus`, `ConsumerState`, `OutboundMessage`), with the optional capabilities `IRequestReplyTransport` (`IReplyChannel`, `ReplyAddress`) and `IDeadLetterTransport` (`IDeadLetterLease`). Run the shared suites in `tests/Messaging.Contracts` against it.

API index: `RabbitMqMessagingBuilderExtensions`, `UseRabbitMQ`, `RabbitMqTransport`, `KafkaMessagingBuilderExtensions`, `UseKafka`, `KafkaTransport`, `KafkaTransportOptions`, `ServiceBusMessagingBuilderExtensions`, `UseAzureServiceBus`, `ServiceBusTransport`, `ServiceBusTransportOptions`, `IMessageTransport`, `ConsumeEndpoint`, `Delivery`, `DeliveryProcessor`, `IConsumerHandle`, `ConsumerHandleStatus`, `ConsumerState`, `OutboundMessage`, `IRequestReplyTransport`, `IReplyChannel`, `ReplyAddress`, `IDeadLetterTransport`, `IDeadLetterLease`
