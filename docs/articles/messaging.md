# Messaging

`DarkPeak.Functional.Messaging` consumes and publishes messages on a queue or topic with the same railway-oriented style as the rest of the library. A handler returns a `Result<Unit, Error>`; the runtime turns that result into **acknowledge**, **retry** or **dead-letter**. The handler never touches the broker, and nothing throws for an expected failure.

| Package | Contains |
|---|---|
| `DarkPeak.Functional.Messaging.Abstractions` | The contracts application code and transports compile against: `IMessageHandler<T>`, `IMessagePublisher`, `MessageContext`, the `MessagingError` types, and the transport and outbox-store interfaces for provider authors |
| `DarkPeak.Functional.Messaging` | The runtime: hosted consumers, publisher, requester, redelivery and dead-letter, replay, the in-memory transport, the JSON serializer, telemetry and logging |
| [`...Messaging.RabbitMQ`, `...Messaging.Kafka`, `...Messaging.AzureServiceBus`, `...Messaging.AmazonSqs`](messaging-providers.md) | The broker transports |
| [`...Messaging.Dapper`, `...Messaging.EntityFramework`](messaging-outbox.md) | The transactional outbox and inbox stores |
| [`...Messaging.HealthChecks`, `...Messaging.AspNet`](messaging-operations.md) | Consumer health checks, and protected endpoints to pause consumers and replay dead letters |

Related articles: [request/reply and dead letters](messaging-request-reply.md), [transactional outbox](messaging-outbox.md), [health checks and operations](messaging-operations.md), [providers](messaging-providers.md).

## Installation

```bash
dotnet add package DarkPeak.Functional.Messaging
dotnet add package DarkPeak.Functional.Messaging.RabbitMQ   # or .Kafka, .AzureServiceBus, .AmazonSqs
```

All packages target .NET 11.

## A handler, a publisher and a consumer

```csharp
using DarkPeak.Functional;
using DarkPeak.Functional.Messaging;

[MessageType("order.placed")]
public sealed record OrderPlaced(string OrderId, string Customer, decimal Total);

// The Result is the whole outcome. Success acknowledges the message; a failure is classified by its error type:
// validation and bad-request errors dead-letter at once, everything else is retried up to MaxDeliveryAttempts.
public sealed class OrderPlacedHandler(IBilling billing) : IMessageHandler<OrderPlaced>
{
    public Task<Result<Unit, Error>> HandleAsync(OrderPlaced message, MessageContext context, CancellationToken cancellationToken) =>
        message.Total <= 0
            ? Task.FromResult(Result.Failure<Unit, Error>(new ValidationError { Message = "The total must be positive." }))
            : billing.ChargeAsync(message, cancellationToken);
}

public sealed class OrderPublisher(IMessagePublisher publisher)
{
    // Messages with the same ordering key are handled in publish order by an ordered consumer.
    public Task<Result<Unit, Error>> PlacedAsync(OrderPlaced order, CancellationToken cancellationToken) =>
        publisher.PublishAsync(
            order,
            new PublishOptions { MessageId = order.OrderId, OrderingKey = order.Customer },
            cancellationToken);
}

services.AddDarkPeakMessaging(messaging => messaging
    .UseInMemory()                       // replace with UseRabbitMQ(...), UseKafka(...), UseAzureServiceBus(...) or UseAmazonSqs(...)
    .MapPublisher<OrderPlaced>("orders")
    .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));
```

Consumers are hosted services: they start and stop with the host. The handler is resolved from a new scope for each delivery, so it can use scoped services such as a `DbContext`. A thrown exception is turned into an `InternalError` and retried; it is never an unhandled crash.

`MessageContext` describes the delivery: `MessageId`, `Type`, `CorrelationId`, `Source`, `DeliveryAttempt` (1 on the first delivery), `IsRedelivery`, `EnqueuedAt`, `OrderingKey` and `Headers`.

### Wire type names

Every message type that travels needs a stable name, never the CLR type name. `[MessageType("order.placed")]` names it (lower-case letters, digits, `.`, `_`, `-`, at most 128 characters; `Aliases` accepts old names). Renaming or moving the class never changes the wire contract. A type without a name carries no wire type, which is fine for a queue with one message type and rejected for a consumer that routes several types.

## Failure model

The runtime classifies the error type of a failed `Result`:

| Failure | What happens |
|---|---|
| `PermanentError`, `DeserializationError`, `ValidationError`, `BadRequestError` | Dead-lettered at once: a payload that cannot be read, or input that is invalid, never succeeds on a retry |
| Any other error: `NotFoundError`, `ExternalServiceError`, `RateLimitError`, `TimeoutError`, `InternalError`, `TransientError`, `UnknownMessageTypeError`, `UnauthorizedError`, `ForbiddenError` | Transient. Redelivered after `RedeliveryBackoff` (5 s, doubling, up to 5 min), or after the `RetryAfter` the error carries. Dead-lettered with the reason `MaxDeliveryAttemptsExceeded` when the attempt number reaches `MaxDeliveryAttempts` (default 5) |
| `CircuitBreakerOpenError` (only; change it with `IsOutage`) | An outage, not the message's fault. The consumer **holds** the delivery: it waits out the circuit's `RetryAfter` (or the backoff) and for the consumer to be running, then handles the same delivery again. No attempt is counted, so it never dead-letters on its own. With `PauseWhenCircuitOpen` (default `true`) the consumer also pauses so messages stay on the broker |

`UnauthorizedError` and `ForbiddenError` are transient on purpose: a permission can be granted, and a dead letter can be replayed whereas a dropped message cannot. An unknown message type is retried up to the delivery limit (the consumer can be deployed after the publisher) and then dead-lettered; it is distinct from a malformed payload, which is dead-lettered at once. A `RateLimitError` honours its `RetryAfter` but is an ordinary failure that is counted; only an open circuit is an outage unless you change `IsOutage`. Mark an error yourself with `AsTransient(retryAfter)` or `AsPermanent()`:

```csharp
// "Come back in 30 seconds": a transient failure that carries the delay.
public static Error GatewayBusy(Error cause) => cause.AsTransient(TimeSpan.FromSeconds(30));

// A declined card is declined again: dead-letter at once, however many attempts are left.
public static Error CardDeclined() => new ConflictError { Message = "The card was declined." }.AsPermanent();
```

`MessagingErrors` holds the same classification the runtime uses (`IsPermanent`, `RetryAfterOf`, `IsRetryableInProcess`, `Cause`), so your own code and tests agree with it. The messaging errors serialize like every other error; register them with `AddMessagingErrorTypes()` (see [JSON serialization](json-serialization.md)).

## Retries and the resilience policies

Two retries exist, and they are different.

- **In process.** `ConsumerOptions.Resilience` is a `ResiliencePolicy<Error>` that wraps each handler call: [Retry](retry.md), [Timeout](timeout.md), [Circuit Breaker](circuit-breaker.md), [Bulkhead](bulkhead.md) and [Rate Limiting](rate-limiting.md), exactly as documented, with nothing reimplemented.
- **Redelivery.** The message goes back to the broker and its attempt number rises. A copy is **confirmed first**, then the original is settled: if the copy cannot be confirmed, the original stays unsettled and the broker delivers it again, so a retry is never lost.

An outage is neither: the consumer keeps the delivery and handles it again in place, so the broker is not involved and `DeliveryAttempt` stays the number of times the broker really delivered it. The wait before each new try is the circuit's `RetryAfter` (or the backoff), and never less than 10 ms, so a circuit that gives no delay cannot make a handler that fails at once spin a thread. That has a price to know about. While an outage is outlasted, each held delivery occupies a concurrency slot (`MaxConcurrency`, and for a batch consumer up to `MaxConcurrency` times `MaxBatchSize` items) and the broker's lock, visibility timeout or consumer timeout on it keeps running. How long an outage can be outlasted is therefore bounded by the broker: RabbitMQ closes a channel whose delivery outlives `consumer_timeout` (30 minutes by default), and Service Bus, SQS and Kafka have their own lock, visibility and poll limits. When the broker takes the delivery back, it is delivered again with its attempt counted, like after any lost lock, and a message that ends as a dead letter can be replayed. A stop hands a held delivery back and never dead-letters it.

```csharp
public static ResiliencePolicy<Error> BillingPolicy() =>
    ResiliencePolicy.Create<Error>()
        .WithTimeout(TimeSpan.FromSeconds(10))
        .WithRetry(retry => retry
            .WithMaxAttempts(3)
            .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
            .WithRetryWhen(MessagingErrors.IsRetryableInProcess))
        .WithCircuitBreaker(breaker => breaker
            .WithFailureThreshold(5)
            .WithResetTimeout(TimeSpan.FromSeconds(30)))
        .Build();

services.AddDarkPeakMessaging(messaging => messaging
    .UseInMemory()
    .MapPublisher<OrderPlaced>("orders")
    .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with
    {
        Queue = "orders",
        MaxConcurrency = 8,
        MaxDeliveryAttempts = 5,
        Resilience = BillingPolicy(),
    }));
```

The consumer's policy must be a `ResiliencePolicy<Error>`, because a handler can fail with any `Error`. When the circuit breaker opens, the consumer **pauses itself** until the circuit may close, so messages wait on the broker instead of being thrown into a failing dependency. A rate-limit or bulkhead rejection from the policy is transient: a retry, not a dead letter. Do not combine a long in-process retry with a high `MaxDeliveryAttempts` without counting the product.

`ConsumerOptions` defaults: `MaxConcurrency` 1, `MaxDeliveryAttempts` 5, `RedeliveryBackoff` exponential from 5 s up to 5 min, `PauseWhenCircuitOpen` true, `IsOutage` open circuit only, `ShutdownGracePeriod` 20 s (deliveries still running after it are handed back to the broker), `Ordered` false, `PauseOnDeadLetter` false.

## Several message types on one queue

```csharp
services.AddDarkPeakMessaging(messaging => messaging
    .UseInMemory()
    .MapPublisher<OrderPlaced>("orders")
    .MapPublisher<OrderCancelled>("orders")
    .AddConsumer(
        options => options with { Queue = "orders", Name = "order-events" },
        routes => routes
            .Handle<OrderPlaced, OrderPlacedHandler>()
            .Handle<OrderCancelled, OrderCancelledHandler>()));
```

The dispatcher routes by wire name. A message type has one handler, and registering a different one for a type that already has one throws while the builder runs.

## Ordering

`Ordered = true` keeps the messages that share an `OrderingKey` in publish order and keeps different keys concurrent. A single-message consumer handles one message of a key at a time; an ordered batch consumer works on a window of up to `MaxBatchSize` messages of one key at a time (see [batches](#batches)). A failure is retried **in place** with the consumer's backoff, so nothing overtakes it. Such a retry counts as an attempt, so on an ordered consumer `DeliveryAttempt` rises although the broker delivered the message only once; only an outage is uncounted. A dead-lettered message still leaves a gap in the sequence: set `PauseOnDeadLetter = true` to stop the line until a person has looked at it. Ordering is per key and never global, and the source must be an ordered one (a Service Bus session queue, an SQS FIFO queue, a RabbitMQ single-active-consumer queue or a Kafka topic keyed by the ordering key). What each broker guarantees, and what it does not, is in [providers](messaging-providers.md).

## Batches

```csharp
public sealed class OrderImportHandler : IBatchMessageHandler<OrderPlaced>
{
    // One result per item, in order. A failed item is settled on its own; the others are acknowledged.
    public Task<IReadOnlyList<Result<Unit, Error>>> HandleAsync(
        IReadOnlyList<BatchItem<OrderPlaced>> batch, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Result<Unit, Error>>>(
        [
            .. batch.Select(item => item.Message.Total > 0
                ? Result.Success<Unit, Error>(Unit.Value)
                : Result.Failure<Unit, Error>(new ValidationError { Message = "The total must be positive." })),
        ]);
}

services.AddDarkPeakMessaging(messaging => messaging
    .UseInMemory()
    .AddBatchConsumer<OrderPlaced, OrderImportHandler>(options => options with
    {
        Queue = "orders",
        MaxBatchSize = 50,
        MaxBatchWait = TimeSpan.FromMilliseconds(500),
    }));
```

The batch handler returns one `Result` per item, and each item is settled by its own result, so a bad item never fails its neighbours. A message that has failed before is handled in a batch of its own. On an **ordered** batch consumer a batch is a window of up to `MaxBatchSize` messages of one key, in publish order: the successes before the first failure are acknowledged, that failure is retried in place alone, and every result after it is ignored, so those items are handled again in order. If the transport abandons a delivery (a revoked Kafka partition, a lost Service Bus lock), the item never enters a handler afterwards, and on an ordered consumer the items behind it are handed back with it, whether the batch was already running or still filling, so nothing runs without the item in front of it. A batch handler call is **shared** by its items, so it is cancelled only when every item of the call has been given up (or the shutdown grace period ends): when only some items are lost, the call runs on for the others and the result for a lost item is dropped without settling it, because another consumer owns that message now. An item held for an outage is retried in place, in order.

## Serialization

`JsonMessageSerializer` (System.Text.Json, web defaults, `application/json`) is the default `IMessageSerializer`; register your own as a singleton to use a source-generated context or another format. Bad input is a `Result`, never an exception: an unreadable payload is a `DeserializationError` that records where the reader gave up, never the payload, and goes straight to the dead-letter queue.

## Telemetry and logging

Messaging shares the library's `DarkPeak.Functional` meter and activity source, so [`WithDarkPeakFunctional()`](telemetry.md) already subscribes to it.

- **Spans**: `publish {destination}` (producer) and `process {queue}` (consumer, a child of the publisher through the W3C `traceparent` and `tracestate` message headers). A batch is one root span with a link per message. Tags follow the OpenTelemetry messaging semantic conventions (`messaging.system`, `messaging.destination.name`, `messaging.operation.type`, `messaging.message.id`), and failures set `error.type`.
- **Histograms**: `darkpeak.functional.messaging.publish.duration`, `process.duration` (with the tag `darkpeak.functional.messaging.disposition` of `acknowledge`, `redeliver` or `dead_letter`, or `darkpeak.functional.messaging.result` for a batch), `request.duration` and `batch.size`. The full list of instruments, units and tags is in [OpenTelemetry](telemetry.md#metrics).
- **Counters**: `darkpeak.functional.messaging.dead_letters` (reason `permanent`, `max_delivery_attempts` or `other`), `consumer.pauses`, `outbox.dispatch` and `operations`.
- **Logging**: category `DarkPeak.Functional.Messaging`, event IDs 201 to 229 for the runtime. The ranges for the providers and stores are listed in [logging](logging.md). Message bodies and headers are never logged, and message ids, types and error messages are never metric tags (the message id is a span attribute, as the OpenTelemetry messaging conventions have it).

## Testing

`UseInMemory()` is a complete transport (consumers, retries, dead letters, ordering, request/reply and replay): nothing leaves the process and nothing survives a restart. Build the provider through a real container, with `ValidateOnBuild` and `ValidateScopes`, so a missing transport, handler or lifetime mistake fails in the test and not on the first message:

```csharp
var services = new ServiceCollection();
services.AddSingleton(billing);
services.AddOrderMessaging();
var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
```

The same `ConsumerOptions`, `Resilience` and handlers run unchanged against a real broker. Resolve `InMemoryTransport` to count dead letters.

> **What is verified where.** The runtime, the in-memory transport and the in-memory outbox are covered by tests that run on a developer machine without Docker. The RabbitMQ, Kafka, SQS (ElasticMQ) and PostgreSQL behavior is covered by suites that run against real brokers through Testcontainers in CI only, and the Azure Service Bus behavior by its contract suite against the Service Bus emulator in a separate CI job; offline tests of an adapter prove its mapping and failure handling (the Service Bus and SQS adapters run the contract against an in-process fake broker), not a live broker's behavior.

## Delivery guarantees

Delivery is **at least once**. A crash between handling and settlement delivers the message again, so handlers must be idempotent, or use the [inbox](messaging-outbox.md). Exactly-once does not exist, and the library does not claim it.

`PublishOptions.DeliverAfter` (scheduled send) is not available on every broker. A transport that cannot delay a message returns a `PublishError` with the code `DELIVER_AFTER_UNSUPPORTED`; the delayed redelivery of failures works on every broker.
