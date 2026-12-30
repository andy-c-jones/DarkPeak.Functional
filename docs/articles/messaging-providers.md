# Messaging: providers

A provider package connects the [messaging runtime](messaging.md) to a broker. Handlers, consumers, publishers, options and tests are the same for every provider: only the `Use...` line and the broker's provisioning change. Every provider implements the same transport contract (consume with per-message acknowledge, redeliver and dead-letter; publish with `Result`; request/reply; dead-letter access), and passes the same shared contract suites as the in-memory transport.

| Package | Entry point | SDK | Licence |
|---|---|---|---|
| `DarkPeak.Functional.Messaging.RabbitMQ` | `UseRabbitMQ(IConnectionFactory, declareQueues = true, useQuorumQueues = false)` | `RabbitMQ.Client` 7.0.0 or later | Apache-2.0 / MPL-2.0 |
| `DarkPeak.Functional.Messaging.Kafka` | `UseKafka(bootstrapServers)` or `UseKafka(KafkaTransportOptions)` | `Confluent.Kafka` 2.5.0 or later (depends on the native `librdkafka.redist` package) | Apache-2.0 for the SDK (its repository's licence: the 2.5.0 package has no SPDX expression); `librdkafka` is BSD-2-Clause and ships a `LICENSES.txt` for its bundled parts |
| `DarkPeak.Functional.Messaging.AzureServiceBus` | `UseAzureServiceBus(connectionString)`, `UseAzureServiceBus(fullyQualifiedNamespace, TokenCredential)`, `UseAzureServiceBus(ServiceBusClient)` or `UseAzureServiceBus(Func<IServiceProvider, ServiceBusClient>)`, each with an optional `options => options with { ... }` | `Azure.Messaging.ServiceBus` 7.17.1 or later | MIT |

The SDK floors are the oldest releases without a published GitHub security advisory that applies to the package, checked when the providers were added; Dependabot is configured to ignore minor and patch updates of these floors so that they only move deliberately. Each package is added next to the runtime:

```bash
dotnet add package DarkPeak.Functional.Messaging.RabbitMQ      # or .Kafka, .AzureServiceBus
```

```csharp
// Start consumers before sending: the consumer declares its queue, and a send to a queue that does not exist yet
// fails with a PublishError (mandatory publishing), it is never dropped silently.
services.AddDarkPeakMessaging(messaging => messaging
    .UseRabbitMQ(new ConnectionFactory { Uri = broker }, declareQueues: true, useQuorumQueues: true)
    .MapPublisher<OrderPlaced>("orders")
    .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));

// Source topics must exist. With DeclareTopology (the default) the transport creates the retry topics, the
// dead-letter topic and the reply topic. Kafka cannot delay a message, so DeliverAfter is rejected.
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
services.AddDarkPeakMessaging(messaging => messaging
    .UseAzureServiceBus("contoso.servicebus.windows.net", credential, options => options with { ReplyQueue = "replies" })
    .MapPublisher<OrderPlaced>("orders")
    .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));
```

## What differs between brokers

| | In-memory | RabbitMQ | Kafka | Azure Service Bus |
|---|---|---|---|---|
| Delayed redelivery | Native | TTL retry queues `<queue>.retry.<ms>` | Retry topics `<topic>.retry.0` (immediate), `.1` (up to 30 s), `.2` (longer) | A scheduled copy under a new broker-level id, completed-before-settled; in place on an ordered (session) queue |
| `PublishOptions.DeliverAfter` | Supported | **Rejected**: `PublishError`, code `DELIVER_AFTER_UNSUPPORTED`, nothing sent | **Rejected** the same way | Scheduled natively; **rejected** the same way when the message has an ordering key |
| Dead-letter | In process | `<queue>.dead-letter` | `<topic>.dead-letter` | The queue's dead-letter sub-queue |
| Request/reply | In-process channel | Direct reply-to | Shared reply topic `darkpeak.replies` | A session-enabled `ReplyQueue`, one session per requester |
| Delivery counting | Runtime | A header counted by the runtime on every republish, including zero-delay retries (the broker's `redelivered` flag cannot count repeats); quorum queues add `delivery-limit` as a backstop at 10 times `MaxDeliveryAttempts` | A header counted on every republish. Kafka has no native count, so a crash before settlement can repeat an attempt | The broker's delivery count plus the attempts a scheduled copy carries; the queue's maximum delivery count must be at least `MaxDeliveryAttempts` |
| Ordering scope | A window per ordering key | A single-active-consumer queue, a window per key in flight | A partition, with the ordering key as the record key | A session per ordering key, a window per key in flight |
| Source declared by the library | n/a | Yes, unless `declareQueues` is false | **No**: you provision source topics | **No**: you provision every queue, session queue and the reply queue |

Delayed *redelivery* of a failed message works on every broker. Only a **scheduled send** (`DeliverAfter`) is capability-limited: RabbitMQ and Kafka reject it explicitly rather than ignoring the delay, and Service Bus rejects it for a message with an ordering key. Use the [outbox](messaging-outbox.md) for work that should happen later.

## RabbitMQ

- The transport publishes through the default exchange with **mandatory publishing and publisher confirms**. A send to a queue that does not exist, or any unroutable message, returns a `PublishError`; it is never a silent drop. Every retry and dead-letter copy is also published mandatory with confirms, and the original is settled only after the confirm.
- With `declareQueues: true` the consumer declares its durable source queue and dead-letter queue at startup and the delay queues on demand, so **start consumers before sending**. `useQuorumQueues: true` declares quorum queues, with a `delivery-limit` of 10 times `MaxDeliveryAttempts`.
- With `declareQueues: false`, provision everything yourself: the source queue (single-active-consumer for an ordered consumer), `<queue>.dead-letter`, and quorum TTL queues `<queue>.retry.<milliseconds>` starting at 250 ms and doubling, each dead-lettering back to the source. A delay is rounded up to the next tier.
- Keep **automatic connection and topology recovery** enabled on the factory. The transport uses separate connections for publishing and receiving, created on first use, and the transport owns them: stop consumers before disposing it.
- **Request/reply** uses direct reply-to. Opening the reply channel needs permission to create and delete one temporary exclusive queue **even with declarations off**. Direct replies are volatile, auto-acknowledged and at most once, so a lost reply is a `REPLY_TIMEOUT` for the caller, never a duplicate.
- **Dead letters**: RabbitMQ has no non-destructive peek. The transport reads without acknowledging and returns the messages by closing the channel, which can change their order and briefly hides them from other readers.

## Kafka

- `Client` is the Confluent `ClientConfig`: bootstrap servers, TLS and SASL belong there. The consumer's `Name` is its group id (behind `GroupIdPrefix`), so give each consumer of a topic a distinct name when two services read the same topic.
- You provision **source topics**. With `DeclareTopology` (the default) the transport creates the missing `.retry.0`, `.retry.1`, `.retry.2`, `.dead-letter` and reply topics on first use; a newly declared reply topic keeps messages for five minutes.
- **Offsets and disposition.** Settlement is per message, but Kafka commits offsets per partition. The transport keeps a watermark of the contiguous prefix of settled records per partition and stores only that offset, so one failing record does not stop its neighbours from being acknowledged, and a retry or dead letter is confirmed on its own topic before the original offset moves. A crash before settlement repeats the delivery.
- **Rebalances.** The in-flight handlers of a revoked partition are cancelled and given `RebalanceGracePeriod` (5 seconds) to report back. The new owner continues from the last stored offset, so a record that was in flight can be handled again: handlers must be idempotent.
- **Request/reply**: each requester listens on the shared reply topic for its own instance key.
- **Dead letters**: the transport reads with manual assignment and never joins the replay group; a receive keeps its member alive until the last lease is settled, so Kafka can fence a stale commit and only the owning member can remove records.
- `librdkafka` is a native library that `Confluent.Kafka` brings as the `librdkafka.redist` package. Check that your runtime identifier and base image (for example Alpine, or ARM) are covered before deploying.

## Azure Service Bus

- **You provision every entity.** The transport never creates, updates or deletes a queue. Create the queues (with the lock duration and maximum delivery count that suit your handlers), a **session-enabled** queue for each ordered consumer, and, for request/reply, a session-enabled reply queue named in `ServiceBusTransportOptions.ReplyQueue` with a short time to live and dead-lettering on expiry switched off. A send to a missing queue returns a `PublishError`; starting a consumer on one returns a `MessagingConfigurationError`. Without a `ReplyQueue`, opening a reply channel fails with `REPLY_QUEUE_NOT_CONFIGURED`.
- **Registration.** `UseAzureServiceBus` takes a connection string, a namespace plus a `TokenCredential` (it needs the Send and Listen rights on the queues it uses), a `ServiceBusClient` you own, or a factory over the `IServiceProvider`. The transport disposes only a client it created. `ServiceBusTransportOptions` has `ReplyQueue`, `MaxLockRenewalDuration` (5 minutes), `PrefetchCount` (0), `ReceiveWaitTime` (10 s), `SessionIdleTimeout` (5 s), `ShutdownGracePeriod` (10 s), `DeadLetterWaitTime` (1 s) and `ClientOptions`.
- **Receiving.** Each consumer runs its own receive loop, not the SDK's processors. It bounds the deliveries in flight, enters the handler in sequence order for a window of messages of one ordering key, and **renews the message lock while a handler runs**, for at most `MaxLockRenewalDuration`. When that limit is reached the lock lapses, the delivery's token is cancelled and the broker redelivers it, so a handler that needs longer needs a larger limit and a queue lock that can be renewed that long. Ordered (session) consumers never prefetch, because an abandoned message would not keep its place.
- **Confirmed before settled.** A delayed redelivery first schedules a copy under a new broker-level message id (the logical id and the next attempt travel in application properties, so duplicate detection on the queue cannot swallow the retry) and completes the original only once the broker confirmed the copy. A crash in between duplicates the message and never loses it; when the copy cannot be scheduled, the original is left alone and the broker returns it when its lock lapses. An immediate redelivery abandons the message, which counts against the queue's maximum delivery count: keep that count at least `MaxDeliveryAttempts`, or the broker dead-letters a message before the runtime would.
- **Ordering.** An ordered consumer reads a session-enabled queue, one session per ordering key, and the runtime keeps a window of messages of that key in flight (one message for a single-message consumer, `MaxBatchSize` for an ordered batch consumer). A retry happens in place, so nothing overtakes it, and a handback is abandoned in place so that it comes back first. When the broker does not confirm a complete, an abandon or a dead-lettering, the consumer gives the session up once what is in flight has finished and backs off, so a message that could not be settled comes back before anything newer is processed.
- **Publishing.** A plain send uses the logical message id as the broker message id, so the queue's duplicate detection, when you turn it on, absorbs an outbox re-send of the same message. `DeliverAfter` schedules the message natively; with an ordering key it is rejected (`DELIVER_AFTER_UNSUPPORTED`), because a scheduled message is enqueued when it is due, behind the messages of its session sent after it. Batches use the native batch per destination and ordering key.
- **Request/reply** listens on a session with a unique id on `ReplyQueue`; the responder sends the reply to that queue with that session id, so it reaches only that requester. Replies for a requester that has gone wait until the queue's time to live removes them.
- **Dead letters.** Listing a queue's dead-letter sub-queue is a non-destructive peek. Taking dead letters leases them under a lock the transport renews (up to `MaxLockRenewalDuration`); the runtime removes one only after its replay was confirmed. Dead-lettered messages carry the reason, the failure type and the message of the cause, with the text of an unexpected exception replaced as the other transports do.
- **Logging** uses the event IDs 401 to 499 (category `DarkPeak.Functional.Messaging.AzureServiceBus`). Logs name the queue, the logical message id and the attempt, and never carry a payload, a header value, an ordering key, a session id, a correlation id or the text of an SDK exception.

## When a broker takes a delivery back

A delivery can be taken from the consumer that is handling it: RabbitMQ closes the channel (for example when a delivery outlives `consumer_timeout`) and returns every unacknowledged message to its queue, Kafka revokes the partition at a rebalance, and Service Bus loses a message or session lock (for example when a handler outlives `MaxLockRenewalDuration`, or the connection drops). The runtime then abandons the work it still holds for those deliveries: the handler's token is cancelled, a held outage or an in-place retry stops, and the old owner settles nothing, so the broker's redelivery to another consumer is the only one that counts. What the redelivery does to `DeliveryAttempt` is the broker's, not the runtime's: RabbitMQ marks it redelivered and the runtime adds one to its counted header, Service Bus counts the delivery, and Kafka has no count of its own, so a record that was in flight can be handled again with the same attempt number. Handlers must be idempotent.

Several deliveries can share one batch handler call. When the broker takes back only some of them, the call is **not** cancelled: it runs on for the items still owned, and the result for a lost item is dropped without settling it. The call is cancelled only when every item of it is gone or the shutdown grace period ends.

## Ordering: what is and is not guaranteed

Ordering is **per ordering key** with `Ordered = true`, never global.

| | Guaranteed | Not guaranteed |
|---|---|---|
| In-memory | Messages of one key are handed out in publish order, one at a time (a window of `MaxBatchSize` for an ordered batch consumer, handled in order), and the queue tracks what is in flight per key and which consumer holds it, so this holds across every consumer on the queue, not only within one: a key belongs to the consumer that holds its first delivery, and only that consumer may fill its window with more of it; a failure is retried in place; a stopped consumer returns every unsettled delivery to its place in the queue, so a consumer started later gets them in publish order, ahead of anything published after | Order between keys; anything across process restarts |
| RabbitMQ | One message per key in flight in a single-active-consumer queue (a window of `MaxBatchSize` for an ordered batch consumer), in the order they reached the queue; retries on an ordered consumer happen in place, so nothing overtakes a failing message. A paused ordered consumer keeps its subscription, so a standby cannot take later messages first | Order between publishers or processes (messages interleave in arrival order); order after a dead-letter (the message leaves a gap: use `PauseOnDeadLetter`); order on an **unordered** consumer, where a retry goes behind later messages |
| Kafka | Order within a partition, so for one key while the topic's partition count does not change; an ordered consumer keeps one message per key in flight (a window of `MaxBatchSize` for an ordered batch consumer) and retries in place, and after a revocation puts the unfinished suffix of a key back in order | Order across partitions or keys; order after repartitioning; order of retries on an **unordered** consumer (separate retry topics, so a retry can overtake earlier records); no guarantee that a record is not repeated after a crash or a rebalance |
| Azure Service Bus | Order within a session, one session per ordering key in a session-enabled queue; an ordered consumer keeps one message per key in flight (a window of `MaxBatchSize` for an ordered batch consumer), retries in place, and abandons a handback in place so that it comes first again; a message the broker did not confirm as settled makes the consumer give the session up, so nothing newer is processed past it | Order between keys; order of retries on an **unordered** consumer (a scheduled copy is enqueued behind later messages); order of a scheduled send (so it is rejected with an ordering key); no guarantee that a message is not repeated after a lost lock |

An unordered consumer with `MaxConcurrency` above 1 handles messages concurrently, and a redelivery can reorder on every broker. Use `Ordered` and an ordering key when order matters, and read the gap rule: a dead-lettered message in an ordered stream is a gap, which `PauseOnDeadLetter` turns into a stop.

## Testing and CI

The shared contract suites in `tests/Messaging.Contracts` define what a transport must do. They run against the in-memory transport on any developer machine, without Docker. Each provider runs the same suites against a **real broker in CI**: RabbitMQ in `rabbitmq:4.2-alpine` and Kafka in `confluentinc/cp-kafka:7.7.1` (KRaft mode) through Testcontainers, which the ordinary `build` job runs on ubuntu-latest with Docker and no extra configuration. Azure Service Bus runs against the **Service Bus emulator** in its own `servicebus-emulator` job, which starts `mcr.microsoft.com/azure-messaging/servicebus-emulator` with its SQL Server container and the entities in `tests/DarkPeak.Functional.Messaging.AzureServiceBus.Tests/emulator/Config.json`, runs only `ServiceBusTransportShould`, and then reads the run's TRX with the shared `.github/scripts/Assert-TestResults.ps1` (the same script the storage jobs use), so it **fails unless every contract case ran and passed**: at least 18 passed, none skipped or failed, five named cases (delivery, per-key order, delayed redelivery, dead letters, reply routing) present, and a missing TRX is a failure. It never parses console text, and it has to, because `dotnet test` reports an all-skipped run as passed. In the `build` job the same cases are skipped, because `DARKPEAK_SERVICEBUS_CONNECTION_STRING` is set only in the emulator job.

The Service Bus suite **drains the queues it uses** (and their dead-letter queues) when a test ends, so it must never be pointed at a live namespace. It refuses, and fails the run rather than skipping, any connection string that is not `UseDevelopmentEmulator=true` with an `sb://localhost` or `sb://127.0.0.1` endpoint. The emulator is documented by Microsoft as meant for sequential testing, with limits that matter here (no partitioned entities, AMQP over TCP only, 256 KB messages, one hour maximum time to live, ten concurrent connections by default, and its entities are the ones in its configuration file), and the suite is serialized for that reason.

What this means for trust:

- The provider's own offline tests prove its mapping and failure handling with fakes (the Service Bus adapter has an in-process fake broker that runs the whole contract plus its own cases on every build), not a live broker's behavior. The RabbitMQ, Kafka and Service Bus cases that need a broker were not run on the development machine, and the broker-dependent behaviors above (rebalances, lock loss, redelivery counting, reply paths) are checked only by CI.
- The `servicebus-emulator` job has never run as of this change, and whether the emulator reproduces every behavior the contract needs (sessions, scheduled messages, lock renewal, dead-letter peeks) is unverified until it does. A failure there may be the emulator's fidelity rather than the adapter.
- Nothing has been run against a managed service (Amazon MQ, Confluent Cloud, Event Hubs' Kafka endpoint, a live Azure Service Bus namespace). Treat those as untested.
- A change to an adapter is trusted when its broker-backed suites are green in CI.
