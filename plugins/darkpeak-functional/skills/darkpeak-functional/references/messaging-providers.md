# Messaging providers

Use when connecting `DarkPeak.Functional.Messaging` ([messaging](messaging.md)) to a broker. The consumers, publishers, handlers and options are the same for every provider; only the `Use...` line and the broker's provisioning change. Every provider implements the same transport contract: consuming with per-message acknowledge, redelivery and dead-letter, publishing with `Result`, request/reply and dead-letter access. Retries are confirmed before the original message is settled, so a retry is never lost: if the copy cannot be confirmed, the original stays unsettled and the broker delivers it again.

| Package | Entry point | Broker needs |
|---|---|---|
| `DarkPeak.Functional.Messaging.RabbitMQ` | `UseRabbitMQ(IConnectionFactory, declareQueues = true, useQuorumQueues = false)` | RabbitMQ 4.x. Keep automatic connection and topology recovery enabled on the factory |
| `DarkPeak.Functional.Messaging.Kafka` | `UseKafka(bootstrapServers)` or `UseKafka(KafkaTransportOptions)` | A Kafka cluster. Source topics must already exist. The package uses `Confluent.Kafka`, which brings the native `librdkafka` |
| `DarkPeak.Functional.Messaging.AzureServiceBus` | `UseAzureServiceBus(connectionString)`, `UseAzureServiceBus(fullyQualifiedNamespace, TokenCredential)`, `UseAzureServiceBus(ServiceBusClient)` or `UseAzureServiceBus(Func<IServiceProvider, ServiceBusClient>)`, each with an optional `options => options with { ... }` | An Azure Service Bus namespace (or the emulator). Every queue, ordered (session-enabled) queue and the reply queue must already exist: the transport never creates one |
| `DarkPeak.Functional.Messaging.AmazonSqs` | `UseAmazonSqs(configure?)`, `UseAmazonSqs(IAmazonSQS, configure?)` or `UseAmazonSqs(Func<IServiceProvider, IAmazonSQS>, configure?)`, with `configure` an `Action<SqsOptions>` | Amazon SQS (or an SQS-compatible endpoint such as ElasticMQ). A consumer creates its queue and dead-letter queue unless `CreateTopology = false`; an ordered consumer needs a FIFO queue (`.fifo`) |

Each package is added next to the runtime: `dotnet add package DarkPeak.Functional.Messaging.RabbitMQ` (or `.Kafka`, `.AzureServiceBus`, `.AmazonSqs`).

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

    // A consumer creates its queue and its dead-letter queue ("orders-dead-letter") when they do not exist, and an ordered consumer
    // needs a FIFO queue ("orders.fifo"). The client comes from the AWS SDK's default credential chain, or from an IAmazonSQS that
    // is registered in the container.
    public static IServiceCollection AddSqsMessaging(this IServiceCollection services, string region) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseAmazonSqs(options => options.Region = region)
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));

    // When infrastructure code owns the queues (and their dead-letter queues), a consumer only resolves them. Request/reply still
    // creates a private "darkpeak-reply-" queue per requester, which needs sqs:CreateQueue and sqs:TagQueue. DeliverAfter is
    // SQS's native delay (up to 900 seconds, not on a FIFO queue, where it is rejected).
    public static IServiceCollection AddProvisionedSqsMessaging(this IServiceCollection services, IAmazonSQS client) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseAmazonSqs(client, options => options.CreateTopology = false)
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));
}
```

## What each provider can do

| | RabbitMQ | Kafka | Azure Service Bus | Amazon SQS |
|---|---|---|---|---|
| Delayed redelivery | TTL retry queues `<queue>.retry.<ms>` (250 ms, doubling; a delay is rounded up to a tier) that dead-letter back to the source | Retry topics `<topic>.retry.0` (immediate), `.1` (up to 30 s) and `.2` (longer) | A scheduled copy of the message under a new broker-level id; the original is completed only once the broker confirmed the copy. On an ordered (session) queue a retry happens in place instead | A visibility change on the same message: nothing is republished, so it keeps its place and its receive count |
| `PublishOptions.DeliverAfter` | Rejected: `PublishError` code `DELIVER_AFTER_UNSUPPORTED`, nothing sent | Rejected the same way | Scheduled natively. Rejected the same way when the message has an ordering key, because a scheduled message would be enqueued behind later messages of its session | Native `DelaySeconds`, rounded up, at most 900 s. Rejected the same way on a FIFO queue or above 900 s |
| Ordering source | A single-active-consumer queue, for an ordered consumer | A topic keyed by the ordering key | A session-enabled queue; the ordering key is the session id | A FIFO queue (`.fifo`); the ordering key is the message group id |
| Dead letters | `<queue>.dead-letter` | `<topic>.dead-letter` | The queue's own dead-letter sub-queue | `<queue>-dead-letter` (`<name>-dead-letter.fifo`), or the target of the queue's redrive policy |
| Request/reply | Direct reply-to | A shared reply topic, `darkpeak.replies` | `ServiceBusTransportOptions.ReplyQueue`, a session-enabled queue; each requester listens on a session of its own | A private queue per requester, `darkpeak-reply-<id>`, created even when `CreateTopology` is off |
| Delivery count | Counted by the runtime in a header on every republish; quorum queues add the broker's own `delivery-limit` as a backstop (10 times `MaxDeliveryAttempts`) | Counted in a header on every republish. Kafka has no native count, so a crash before settlement can repeat an attempt | The broker's delivery count plus the attempts a scheduled copy carries. An immediate redelivery abandons the message, which counts against the queue's maximum delivery count: set it at least to `MaxDeliveryAttempts` or the broker dead-letters first | SQS's receive count, which also counts a receive handed back unprocessed; the redrive `maxReceiveCount` of a queue the transport creates is 10 times `MaxDeliveryAttempts`, a backstop |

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
- Source topics must be provisioned by you. With `DeclareTopology` (default `true`) the transport creates the missing `.retry.0`, `.retry.1`, `.retry.2`, `.dead-letter` and reply topics on first use, then waits until cluster metadata lists them, because `CreateTopics` can complete before the brokers advertise them. Listing, creating and waiting share one `BrokerTimeout` (30 s); past it the start fails with `MessagingError` code `KAFKA_TOPICS_NOT_READY` (event 608; 607 logs the wait). An error that waiting cannot fix (authorization, an existing topic's partition count) and an unlisted source topic fail at once, and a source topic is never created. A failure the Kafka client reports while starting or consuming carries its `ErrorCode` name, such as `UnknownTopicOrPart`, in `Error.Code`.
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

## Amazon SQS

- **Registration.** `UseAmazonSqs(configure?)` uses an `IAmazonSQS` registered in the container if there is one, otherwise it builds a client from the AWS SDK's default credential chain with `SqsOptions.Region` and `ServiceUrl` (for ElasticMQ or LocalStack); `UseAmazonSqs(IAmazonSQS, configure?)` and `UseAmazonSqs(Func<IServiceProvider, IAmazonSQS>, configure?)` take a client you own. The transport disposes only a client it created. A destination is a queue name or a queue URL.
- **`CreateTopology` (default `true`).** A consumer creates its queue and its dead-letter queue (`<queue>-dead-letter`, `<name>-dead-letter.fifo` for FIFO) when they do not exist; a sender never creates anything and an existing queue is never modified. A created queue gets a redrive policy with `maxReceiveCount` = `MaxDeliveryAttempts` times `RedriveReceiveCountMultiplier` (10): a backstop above the attempt at which the runtime dead-letters, because SQS counts every receive. With `CreateTopology = false` a consumer only resolves the queues and fails to start with `QUEUE_NOT_FOUND` when the queue, or its dead-letter queue (the redrive target, or the conventional name), is missing. A send to a missing queue is a `PublishError` with `QUEUE_NOT_FOUND`.
- **`CreateTopology = false` does not stop request/reply from creating queues.** A requester always owns a private standard queue `darkpeak-reply-<id>` (`ReplyQueuePrefix`), created when its reply channel opens and deleted when it is disposed, so it needs `sqs:CreateQueue` and `sqs:TagQueue` (without the tag the queue is created untagged: it works, but is never refreshed or swept). The request carries the reply address and the responder needs `sqs:SendMessage` on it. SQS never expires an idle queue, so a live channel refreshes a heartbeat tag every 5 minutes and an instance sweeps, every 30 minutes, the queues that have the prefix, the `darkpeak-role=reply-queue` tag and a heartbeat older than `ReplyQueueStaleAfter` (1 hour). It never deletes by name alone, needs `sqs:ListQueues`, `sqs:ListQueueTags` and `sqs:DeleteQueue`, and quietly does nothing without them; `SweepReplyQueues = false` turns it off. Unread replies expire after `ReplyMessageRetention` (15 minutes); a reply that is dead-lettered is dropped, because a reply queue has no dead-letter queue.
- **Redelivery.** Settlement never republishes: acknowledge deletes the message, a retry changes its visibility to the delay (the message keeps its place and its receive count), and a dead letter is copied to the dead-letter queue, confirmed, and only then deleted from the source (a copy that cannot be confirmed leaves the original to come back). The consumer extends the visibility of every message it holds every third of `VisibilityTimeout` (30 s), up to SQS's 12 hours; a message whose extensions all fail is given up just before it would become visible to someone else, its processor is told to abandon it and nothing is settled for it. The delivery attempt is SQS's receive count, which also counts a handback: handlers must be idempotent.
- **FIFO and windows.** An ordered consumer needs a FIFO queue (`ORDERING_NEEDS_FIFO` otherwise). The ordering key is the message group id (a key SQS would not accept, or a long one, becomes `h-` and its SHA-256), the dedup id is the logical message id (SQS deduplicates for five minutes; a replay adds its replay count). The window `MaxInFlightPerKey` (`MaxBatchSize` of an ordered batch consumer) is at most 10, because SQS hands out at most 10 messages of a group per receive (`WINDOW_TOO_LARGE` otherwise). The runtime retries in place, and a handed-back message takes the later messages of its key back with it.
- **Sending.** One message is one SQS message: the body, and one attribute, `darkpeak-headers`, with the identity, type, correlation id, content type, reply address, ordering key and headers. A message larger than `MaxMessageBytes` (1 MiB) is a `MESSAGE_TOO_LARGE` `PublishError`. `DeliverAfter` is `DelaySeconds`, rounded up, at most 900 seconds and never on a FIFO queue: those are rejected with `DELIVER_AFTER_UNSUPPORTED`.
- **Batches.** `SendBatchAsync` returns one result per message in input order. On a standard queue it sends up to ten per call and each entry succeeds or fails on its own. On a **FIFO queue** a call is not atomic, so the transport sends the **first message of every key** (up to ten distinct keys per call), waits for each entry's confirmation, and only then sends the next round. A message that is refused before sending, refused by SQS, or not confirmed ends its key: it keeps its own error and every later message of that key to that queue fails with `ORDER_BLOCKED` and is **not sent**. Other keys, the same key on another queue, standard queues and unkeyed messages are not held back. **Throughput:** many keys cost one call per ten keys, but one busy key costs one round trip per message. If the queue cannot be reached, nothing is sent and a refused message still reports its own reason.
- **Dead letters.** Listing is a peek (receive and give back at once). Taking them hides them for `DeadLetterLease` (5 minutes), extended until the caller removes or releases them, up to `MaxDeadLetterLease` (1 hour). A created queue keeps dead letters for `DeadLetterRetention` (14 days).
- Logs use the event IDs 701 to 799 and never carry a payload or a header value. `SqsOptions` has `Region`, `ServiceUrl`, `CreateTopology`, `DeadLetterQueueSuffix`, `VisibilityTimeout`, `ReceiveWait`, `DeadLetterRetention`, `RedriveReceiveCountMultiplier`, `MaxMessageBytes`, `ReplyQueuePrefix`, `ReplyMessageRetention`, `ReplyConcurrency`, `SweepReplyQueues`, `ReplyQueueHeartbeat`, `ReplyQueueStaleAfter`, `ReplyQueueSweepInterval`, `ReplyPollWait`, `DeadLetterLease` and `MaxDeadLetterLease`.

## When a broker takes a delivery back

- RabbitMQ closes the channel (for example past `consumer_timeout`) and returns every unacknowledged message; Kafka revokes the partition at a rebalance; Service Bus loses a message or session lock; SQS makes a message visible again when its visibility could not be extended (the transport gives it up a moment earlier). The runtime abandons the work it still holds (the handler's token is cancelled, a held outage or in-place retry stops) and the old owner settles nothing.
- What the redelivery does to `DeliveryAttempt` is the broker's: RabbitMQ marks it redelivered and the runtime adds one to its counted header; Service Bus and SQS count the delivery; Kafka has no count, so a record in flight can be handled again with the same attempt number. Handlers must be idempotent.
- A batch handler call is shared by its items: if the broker takes back only some of them the call is not cancelled, it runs on for the rest, and a lost item's result is dropped unsettled. The call is cancelled only when every item is gone or the shutdown grace period ends.
- The in-memory transport tracks what is in flight per ordering key on the queue, together with the consumer that holds it: a key belongs to the consumer that holds its first delivery, and only that consumer may take more of it (up to its window) until nothing of the key is in flight. So ordering holds across every ordered consumer of the queue, a second consumer can never split a key into a lane of its own, and idle keys are forgotten.

## Testing and CI

Everything below `ITransportHarness` and the shared contract suites in `tests/Messaging.Contracts` runs against the in-memory transport on a developer machine without Docker. The real brokers run in CI only, through Testcontainers (`rabbitmq:4.2-alpine`, Kafka `cp-kafka:7.7.1` in KRaft mode, SQS `elasticmq-native:1.7.1`) and, for Azure Service Bus, a throwaway Service Bus emulator with its SQL Server container in the `servicebus-emulator` job (the suite drains its queues, so it only accepts a local development-emulator connection string and fails, never skips, on anything else). The `build` job reads the run's TRX with the shared `.github/scripts/Assert-TestResults.ps1` and fails unless every case of the RabbitMQ, Kafka, SQS, Dapper and EF suites ran and passed with none skipped, and the emulator job does the same for at least 18 Service Bus cases. The SQS suite creates only its own queues (a unique reply prefix, no sweep, cleanup that ignores only a missing queue) and refuses an endpoint on `amazonaws.com`. Offline tests of an adapter prove its mapping and failure handling (the Service Bus and SQS ones run against an in-process fake broker), not the behavior of a live broker. A change to an adapter needs the Docker-backed suites green in CI before it is trusted.

## Do not hand-roll

- Retry queues, TTL tiers, retry topics, scheduled copies, delay headers or a dead-letter exchange: the transport and the runtime own them.
- Direct use of `IModel`, `IChannel`, `IConsumer<,>`, `ServiceBusProcessor` or the SDK's acknowledgement calls next to the runtime on the same queue.
- A request/response pair of queues with correlation ids.

## Gotchas

- Start RabbitMQ consumers before publishers when `declareQueues` is on; a send to an undeclared queue is a `PublishError`.
- A Kafka source topic that does not exist is not created for you. Neither is any Service Bus queue. An SQS consumer creates its queue and dead-letter queue unless `CreateTopology = false`, but a requester always creates its own `darkpeak-reply-` queue.
- A Service Bus queue's maximum delivery count must be at least `MaxDeliveryAttempts`; an ordered consumer and the reply queue need session-enabled queues. An ordered SQS consumer needs a FIFO queue (`.fifo`) and a window of at most 10.
- Dead letters live on the broker the provider talks to: replay and the operations endpoints need that provider, not another.
- Never reuse one `Name` for two consumers of the same Kafka topic in one group unless you want them to share the work.
- `DeliverAfter` never reaches RabbitMQ or Kafka, Service Bus rejects it with an ordering key, and SQS rejects it on a FIFO queue and above 900 seconds. Use the outbox for scheduled work, and the consumer's backoff for delayed retry.
- A Service Bus or SQS (FIFO) `SendBatchAsync` result of `ORDER_BLOCKED` means the message was **not sent** because an earlier message of its ordering key failed in the same call: resend from the first failure, in order, not just the failed message. On SQS a single busy key is sent one message per round trip.

Writing a transport yourself is possible but rarely right. The contract is `IMessageTransport` (`ConsumeEndpoint`, `Delivery`, `DeliveryProcessor`, `IConsumerHandle`, `ConsumerHandleStatus`, `ConsumerState`, `OutboundMessage`), with the optional capabilities `IRequestReplyTransport` (`IReplyChannel`, `ReplyAddress`) and `IDeadLetterTransport` (`IDeadLetterLease`). Run the shared suites in `tests/Messaging.Contracts` against it.

API index: `RabbitMqMessagingBuilderExtensions`, `UseRabbitMQ`, `RabbitMqTransport`, `KafkaMessagingBuilderExtensions`, `UseKafka`, `KafkaTransport`, `KafkaTransportOptions`, `ServiceBusMessagingBuilderExtensions`, `UseAzureServiceBus`, `ServiceBusTransport`, `ServiceBusTransportOptions`, `AmazonSqsMessagingBuilderExtensions`, `UseAmazonSqs`, `SqsTransport`, `SqsOptions`, `IMessageTransport`, `ConsumeEndpoint`, `Delivery`, `DeliveryProcessor`, `IConsumerHandle`, `ConsumerHandleStatus`, `ConsumerState`, `OutboundMessage`, `IRequestReplyTransport`, `IReplyChannel`, `ReplyAddress`, `IDeadLetterTransport`, `IDeadLetterLease`
