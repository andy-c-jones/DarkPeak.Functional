# Messaging: providers

A provider package connects the [messaging runtime](messaging.md) to a broker. Handlers, consumers, publishers, options and tests are the same for every provider: only the `Use...` line and the broker's provisioning change. Every provider implements the same transport contract (consume with per-message acknowledge, redeliver and dead-letter; publish with `Result`; request/reply; dead-letter access), and passes the same shared contract suites as the in-memory transport.

| Package | Entry point | SDK | Licence |
|---|---|---|---|
| `DarkPeak.Functional.Messaging.RabbitMQ` | `UseRabbitMQ(IConnectionFactory, declareQueues = true, useQuorumQueues = false)` | `RabbitMQ.Client` 7.0.0 or later | Apache-2.0 / MPL-2.0 |
| `DarkPeak.Functional.Messaging.Kafka` | `UseKafka(bootstrapServers)` or `UseKafka(KafkaTransportOptions)` | `Confluent.Kafka` 2.5.0 or later (depends on the native `librdkafka.redist` package) | Apache-2.0 for the SDK (its repository's licence: the 2.5.0 package has no SPDX expression); `librdkafka` is BSD-2-Clause and ships a `LICENSES.txt` for its bundled parts |

The SDK floors are the oldest releases without a published GitHub security advisory that applies to the package, checked when the providers were added; Dependabot is configured to ignore minor and patch updates of these floors so that they only move deliberately. Each package is added next to the runtime:

```bash
dotnet add package DarkPeak.Functional.Messaging.RabbitMQ      # or .Kafka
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
```

## What differs between brokers

| | In-memory | RabbitMQ | Kafka |
|---|---|---|---|
| Delayed redelivery | Native | TTL retry queues `<queue>.retry.<ms>` | Retry topics `<topic>.retry.0` (immediate), `.1` (up to 30 s), `.2` (longer) |
| `PublishOptions.DeliverAfter` | Supported | **Rejected**: `PublishError`, code `DELIVER_AFTER_UNSUPPORTED`, nothing sent | **Rejected** the same way |
| Dead-letter | In process | `<queue>.dead-letter` | `<topic>.dead-letter` |
| Request/reply | In-process channel | Direct reply-to | Shared reply topic `darkpeak.replies` |
| Delivery counting | Runtime | A header counted by the runtime on every republish, including zero-delay retries (the broker's `redelivered` flag cannot count repeats); quorum queues add `delivery-limit` as a backstop at 10 times `MaxDeliveryAttempts` | A header counted on every republish. Kafka has no native count, so a crash before settlement can repeat an attempt |
| Ordering scope | A window per ordering key | A single-active-consumer queue, a window per key in flight | A partition, with the ordering key as the record key |
| Source declared by the library | n/a | Yes, unless `declareQueues` is false | **No**: you provision source topics |

Delayed *redelivery* of a failed message works on every broker. Only a **scheduled send** (`DeliverAfter`) is capability-limited: RabbitMQ and Kafka reject it explicitly rather than ignoring the delay. Use the [outbox](messaging-outbox.md) for work that should happen later.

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

## When a broker takes a delivery back

A delivery can be taken from the consumer that is handling it: RabbitMQ closes the channel (for example when a delivery outlives `consumer_timeout`) and returns every unacknowledged message to its queue, and Kafka revokes the partition at a rebalance. The runtime then abandons the work it still holds for those deliveries: the handler's token is cancelled, a held outage or an in-place retry stops, and the old owner settles nothing, so the broker's redelivery to another consumer is the only one that counts. What the redelivery does to `DeliveryAttempt` is the broker's, not the runtime's: RabbitMQ marks it redelivered and the runtime adds one to its counted header, and Kafka has no count of its own, so a record that was in flight can be handled again with the same attempt number. Handlers must be idempotent.

Several deliveries can share one batch handler call. When the broker takes back only some of them, the call is **not** cancelled: it runs on for the items still owned, and the result for a lost item is dropped without settling it. The call is cancelled only when every item of it is gone or the shutdown grace period ends.

## Ordering: what is and is not guaranteed

Ordering is **per ordering key** with `Ordered = true`, never global.

| | Guaranteed | Not guaranteed |
|---|---|---|
| In-memory | Messages of one key are handed out in publish order, one at a time (a window of `MaxBatchSize` for an ordered batch consumer, handled in order), and the queue counts what is in flight per key, so this holds across every consumer on the queue, not only within one; a failure is retried in place; a stopped consumer returns every unsettled delivery to its place in the queue, so a consumer started later gets them in publish order, ahead of anything published after | Order between keys; anything across process restarts |
| RabbitMQ | One message per key in flight in a single-active-consumer queue (a window of `MaxBatchSize` for an ordered batch consumer), in the order they reached the queue; retries on an ordered consumer happen in place, so nothing overtakes a failing message. A paused ordered consumer keeps its subscription, so a standby cannot take later messages first | Order between publishers or processes (messages interleave in arrival order); order after a dead-letter (the message leaves a gap: use `PauseOnDeadLetter`); order on an **unordered** consumer, where a retry goes behind later messages |
| Kafka | Order within a partition, so for one key while the topic's partition count does not change; an ordered consumer keeps one message per key in flight (a window of `MaxBatchSize` for an ordered batch consumer) and retries in place, and after a revocation puts the unfinished suffix of a key back in order | Order across partitions or keys; order after repartitioning; order of retries on an **unordered** consumer (separate retry topics, so a retry can overtake earlier records); no guarantee that a record is not repeated after a crash or a rebalance |

An unordered consumer with `MaxConcurrency` above 1 handles messages concurrently, and a redelivery can reorder on every broker. Use `Ordered` and an ordering key when order matters, and read the gap rule: a dead-lettered message in an ordered stream is a gap, which `PauseOnDeadLetter` turns into a stop.

## Testing and CI

The shared contract suites in `tests/Messaging.Contracts` define what a transport must do. They run against the in-memory transport on any developer machine, without Docker. Each provider runs the same suites against a **real broker through Testcontainers in CI**: RabbitMQ in `rabbitmq:4.2-alpine`, Kafka in `confluentinc/cp-kafka:7.7.1` in KRaft mode. The repository's CI runs on ubuntu-latest with Docker, so those suites need no extra configuration there.

What this means for trust:

- The provider's own offline tests prove its mapping and failure handling with fakes, not a live broker's behavior. The RabbitMQ and Kafka cases that need a broker were not run on the development machine, and the broker-dependent behaviors above (rebalances, redelivery counting, reply paths) are checked only by CI.
- Nothing has been run against a managed service (Amazon MQ, Confluent Cloud, Event Hubs' Kafka endpoint). Treat those as untested.
- A change to an adapter is trusted when the Docker-backed suites are green in CI.
