# Messaging: handlers, publishing, consumers

Use when a service consumes or publishes messages on a queue, topic or subscription (RabbitMQ, Azure Service Bus, Amazon SQS, Kafka), or needs request/reply, dead-letter replay, ordering or batching over one. A handler returns a `Result`; the runtime turns it into acknowledge, retry or dead-letter. The handler never touches the broker.

Add: `dotnet add package DarkPeak.Functional.Messaging`, plus one transport package ([messaging-providers](messaging-providers.md)). `DarkPeak.Functional.Messaging.Abstractions` holds the contracts, the error types and the transport and outbox-store SPI that providers compile against; the runtime package references it, so application code rarely adds it on its own. Both are .NET 11 only, like every other package here.

| Need | API | Notes |
|---|---|---|
| Handle one message | `IMessageHandler<TMessage>` | `HandleAsync(message, MessageContext, ct)` returns `Result<Unit, Error>`. Success acknowledges. A thrown exception becomes `InternalError` and is retried. The handler is resolved from a new scope per delivery, so it may use scoped services (a `DbContext`) |
| What the delivery looks like | `MessageContext` | `MessageId`, `Type`, `CorrelationId`, `Source`, `DeliveryAttempt` (1 on the first delivery), `IsRedelivery`, `EnqueuedAt`, `OrderingKey`, `Headers` |
| Name a message type on the wire | `[MessageType("order.placed")]` | Lower-case letters, digits, `.`, `_`, `-`, at most 128 characters. There is no fallback to the CLR type name. A consumer of several types on one queue needs a name for every type; `Aliases` accepts old names |
| Register the runtime | `services.AddDarkPeakMessaging(messaging => ...)` | Picks the transport (`UseInMemory()`, `UseRabbitMQ(...)`, `UseKafka(...)`, ...), maps publishers and adds consumers. Consumers are hosted services: they start and stop with the host |
| Publish | `IMessagePublisher.PublishAsync(message, PublishOptions?, ct)` | Returns `Result<Unit, Error>`. `MapPublisher<T>("queue")` sets the default destination. `PublishOptions`: `Destination`, `MessageId`, `CorrelationId`, `OrderingKey`, `DeliverAfter` |
| Consume one type | `AddConsumer<TMessage, THandler>(o => o with { Queue = "..." })` | `Queue` is required. `Name` (default: the queue name) must be unique per consumer |
| Consume several types on one queue | `AddConsumer(configure, routes => routes.Handle<A, HA>().Handle<B, HB>())` | Routed by wire name. A type with no handler is retried up to `MaxDeliveryAttempts` (the consumer may be deployed after the publisher), then dead-lettered |
| Consume in bulk | `AddBatchConsumer<TMessage, THandler>(o => o with { MaxBatchSize = 50 })` | `IBatchMessageHandler<T>` returns one result per item; a failed item is settled on its own. `MaxBatchSize` is at least 2; `MaxBatchWait` is 200 ms by default |
| Ask and wait | `AddRequester()`, `IMessageRequester.RequestAsync<TRequest, TResponse>(request, RequestOptions?, ct)` | Replies are routed by correlation id. No reply in `RequestOptions.Timeout` (30 s) is a `TimeoutError` with code `REPLY_TIMEOUT` |
| Answer requests | `AddRequestHandler<TRequest, TResponse, THandler>(...)`, `IRequestHandler<TRequest, TResponse>` | A failure is the reply (the caller sees the same error type) unless it is a `TransientError`, `RateLimitError`, `CircuitBreakerOpenError` or `InternalError`: those are retried while the caller waits. The reply is sent before the request is acknowledged, so a request handler can run twice: keep it idempotent. A request consumer cannot be `Ordered` |
| Move dead letters back | `AddDeadLetterReplay()`, `IDeadLetterReplayer.ReplayAsync(queue, ReplayOptions, ct)` | `ReplayOptions`: `Filter`, `Destination`, `MaxMessages` (100), `DryRun`, `Throttle`. `ReplayReport`: examined, replayed, skipped, failed, duplicated |
| Pause, resume, inspect a consumer | `IConsumerControl` | `PauseAsync`, `ResumeAsync`, `Status(name)` returning `ConsumerStatus` |
| Send what a transaction staged | `AddOutboxDispatcher(...)`, `IOutbox.Stage(...)` | See [messaging-outbox](messaging-outbox.md) |
| Health checks and operations endpoints | `DarkPeak.Functional.Messaging.HealthChecks`, `DarkPeak.Functional.Messaging.AspNet` | See [messaging-operations](messaging-operations.md) |

## Failure model

The `Result` is the whole outcome. The runtime classifies the error by type:

| Failure | What happens |
|---|---|
| `PermanentError`, `DeserializationError`, `ValidationError`, `BadRequestError` | Dead-lettered at once. A payload that cannot be read never succeeds on a retry |
| Any other error, including `UnknownMessageTypeError`, `NotFoundError`, `ExternalServiceError`, `RateLimitError`, `TimeoutError`, `InternalError` and `TransientError` | Transient. Redelivered after `RedeliveryBackoff` (5 s, doubling, up to 5 min) or after the `RetryAfter` the error carries (`TransientError`, `RateLimitError`, `CircuitBreakerOpenError`). Dead-lettered with reason `MaxDeliveryAttemptsExceeded` once the attempt number reaches `MaxDeliveryAttempts` (5) |
| `CircuitBreakerOpenError` (only; change it with `IsOutage`) | An outage, not the message's fault. The consumer holds the delivery: it waits out the circuit's `RetryAfter` (or the backoff, never less than 10 ms) and for the consumer to be running, then handles the same delivery again. No attempt is counted, so it never dead-letters on its own, and `DeliveryAttempt` stays the physical broker count. With `PauseWhenCircuitOpen` (default `true`) the consumer also pauses so messages stay on the broker |

`Unauthorized` and `Forbidden` are transient: a permission can be granted, and a dead letter can be replayed but a dropped message cannot. Mark an error yourself with `AsTransient(retryAfter)` or `AsPermanent()`. `MessagingErrors` holds the same classification the runtime uses (`IsPermanent`, `RetryAfterOf`, `IsRetryableInProcess`, `Cause`), so your own code and tests agree with it.

```csharp
public static class Classification
{
    // "Come back in 30 seconds": a transient failure that carries the delay.
    public static Error GatewayBusy(Error cause) => cause.AsTransient(TimeSpan.FromSeconds(30));

    // A declined card is declined again: dead-letter at once, however many attempts are left.
    public static Error CardDeclined() => new ConflictError { Message = "The card was declined." }.AsPermanent();

    // The same answers the runtime uses, for your own code and tests.
    public static (bool Permanent, TimeSpan? RetryAfter) Describe(Error error) =>
        (MessagingErrors.IsPermanent(error), MessagingErrors.RetryAfterOf(error));
}
```

`ForTheWire()` prepares an error to leave the service (a failure reply, a dead-letter header): an `InternalError` loses its message, even when it is the `Cause` of a `TransientError` or `PermanentError`, and a stack trace in the metadata is dropped. Register the messaging errors for JSON with `AddMessagingErrorTypes()` (`messaging`, `deserialization`, `publish`, `unknownMessageType`, `messagingConfiguration`, `transient`, `permanent`); the discriminators never change.

## Handlers

```csharp
// The Result is the whole outcome. Success acknowledges the message; a failure is classified by its error type:
// validation and bad-request errors dead-letter at once, everything else is retried up to MaxDeliveryAttempts.
// The handler never touches the broker.
public sealed class OrderPlacedHandler(IBilling billing) : IMessageHandler<OrderPlaced>
{
    public Task<Result<Unit, Error>> HandleAsync(OrderPlaced message, MessageContext context, CancellationToken cancellationToken) =>
        message.Total <= 0
            ? Task.FromResult(Result.Failure<Unit, Error>(new ValidationError { Message = "The total must be positive." }))
            : billing.ChargeAsync(message, cancellationToken);
}
```

```csharp
public sealed class OrderPublisher(IMessagePublisher publisher)
{
    // Messages with the same ordering key are handled in publish order by an ordered consumer.
    public Task<Result<Unit, Error>> PlacedAsync(OrderPlaced order, CancellationToken cancellationToken) =>
        publisher.PublishAsync(
            order,
            new PublishOptions { MessageId = order.OrderId, OrderingKey = order.Customer },
            cancellationToken);
}
```

## Registration and options

```csharp
public static class MessagingRegistration
{
    // The policy wraps each handler call. It is a ResiliencePolicy<Error>, because a handler can fail with any Error.
    // IsRetryableInProcess keeps permanent failures, and failures that asked for a later retry, out of the in-process retry.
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

    // UseInMemory() is the transport for tests. Replace it with the provider's Use... call (see the providers reference).
    // An open circuit pauses the consumer until the circuit may close, so messages wait on the broker.
    public static IServiceCollection AddOrderMessaging(this IServiceCollection services) =>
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

`ConsumerOptions` defaults: `MaxConcurrency` 1, `MaxDeliveryAttempts` 5, `RedeliveryBackoff` exponential from 5 s up to 5 min, `Resilience` none, `PauseWhenCircuitOpen` true, `IsOutage` open circuit only, `ShutdownGracePeriod` 20 s (deliveries still running after it are handed back to the broker), `Ordered` false, `PauseOnDeadLetter` false.

Two retries exist and they are different. `Resilience` is in-process: the `RetryPolicy`, `CircuitBreaker`, `Timeout`, `Bulkhead` and `RateLimit` from [core-resilience](core-resilience.md) wrap each handler call and must be a `ResiliencePolicy<Error>`. Redelivery is the runtime's: the message goes back to the broker (a copy is confirmed first, then the original is settled) and its attempt number rises. Do not write a retry loop in a handler, and do not give a consumer both a long in-process retry and a high `MaxDeliveryAttempts` without counting the product.

## Several types, ordering, batches

```csharp
    // Several message types on one queue: each needs a wire name, and a type with no handler is retried, then dead-lettered.
    public static IServiceCollection AddOrderEvents(this IServiceCollection services) =>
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

```csharp
    // Ordered: one message per ordering key at a time, in publish order. A failure is retried in place so nothing overtakes it.
    // PauseOnDeadLetter stops the line, so a person looks at the cause before more messages are taken.
    public static IServiceCollection AddOrderedOrders(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with
            {
                Queue = "orders",
                Ordered = true,
                PauseOnDeadLetter = true,
            }));
```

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
```

- **Ordering is per ordering key, never global.** `Ordered = true` keeps messages that share `PublishOptions.OrderingKey` in publish order (one at a time for a single-message consumer, a window of up to `MaxBatchSize` for an ordered batch consumer), and needs an ordered source (a Service Bus session queue, an SQS FIFO queue, a RabbitMQ single-active-consumer queue, a Kafka topic keyed by the ordering key). A failure is retried in place, with the consumer's backoff, so nothing overtakes it; the transport never sees a redelivery for a handler failure, but each in-place retry counts as an attempt, so `DeliveryAttempt` rises on an ordered consumer although the broker delivered once (only an outage is uncounted). A dead-lettered message still leaves a gap: set `PauseOnDeadLetter` to stop the line. What each broker guarantees is in [messaging-providers](messaging-providers.md).
- **Ordered batches** work on a window of one key in publish order, and the results are read as a sequence: the successes before the first failure are acknowledged, that failure is retried in place alone, and every result after it is ignored, so those items are handled again in order. A handler for an ordered batch consumer should stop at its first failure and return a failure for the rest. An unordered batch receives items in no set order.
- A message that has failed before is handled in a batch of its own. If the transport abandons a delivery (a revoked partition, a lost lock), it never enters a handler afterwards; on an ordered consumer the items behind it go back with it, also while a batch is still filling. A batch handler call is shared by its items, so it is cancelled only when every item of it is gone (or the shutdown grace period ends): when only some are lost it runs on for the rest, and the result for a lost item is dropped unsettled.

## Request/reply

```csharp
public sealed class PriceHandler(IPriceList prices) : IRequestHandler<PriceQuery, Price>
{
    // A final answer such as "not found" is sent back as the reply. TransientError, RateLimitError, CircuitBreakerOpenError and InternalError are retried while the caller waits.
    public async Task<Result<Price, Error>> HandleAsync(PriceQuery request, MessageContext context, CancellationToken cancellationToken)
    {
        var found = await prices.FindAsync(request.Sku, cancellationToken);
        return found.ToResult<Price, Error>(new NotFoundError
        {
            Message = $"No price for {request.Sku}.",
            ResourceType = "Price",
            ResourceId = request.Sku,
        });
    }
}

public sealed class PriceClient(IMessageRequester requester)
{
    public Task<Result<Price, Error>> PriceOfAsync(string sku, CancellationToken cancellationToken) =>
        requester.RequestAsync<PriceQuery, Price>(
            new PriceQuery(sku),
            new RequestOptions { Timeout = TimeSpan.FromSeconds(5) },
            cancellationToken);
}
```

```csharp
    public static IServiceCollection AddPricing(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<PriceQuery>("prices")
            .AddRequester()
            .AddRequestHandler<PriceQuery, Price, PriceHandler>(options => options with { Queue = "prices" }));
```

Failure replies cross a service boundary, so they go through `ForTheWire()`: the caller gets the error type and message, but an unexpected exception's message and stack trace stay in the responder's logs. A request that is dead-lettered also gets an error reply. A reply that arrives after the caller gave up is acknowledged and dropped. All four brokers support it; see [messaging-providers](messaging-providers.md) for how each routes the reply and what it needs to be allowed to do.

## Dead letters

```csharp
public sealed class DeadLetterTools(IDeadLetterReplayer replayer, IConsumerControl control)
{
    // Look first (DryRun), then replay what the filter accepts. A replay publishes first and removes second,
    // so a crash in between duplicates a message and never loses one: keep consumers idempotent.
    public Task<Result<ReplayReport, Error>> DryRunAsync(CancellationToken cancellationToken) =>
        replayer.ReplayAsync("orders", new ReplayOptions { DryRun = true, MaxMessages = 50 }, cancellationToken);

    public Task<Result<ReplayReport, Error>> ReplayPlacedAsync(CancellationToken cancellationToken) =>
        replayer.ReplayAsync(
            "orders",
            new ReplayOptions { Filter = letter => letter.Delivery.Type == "order.placed", MaxMessages = 50 },
            cancellationToken);

    public Task<Result<Unit, Error>> StopTheLineAsync(CancellationToken cancellationToken) =>
        control.PauseAsync("orders", cancellationToken);

    public Task<Result<Unit, Error>> ResumeAsync(CancellationToken cancellationToken) =>
        control.ResumeAsync("orders", cancellationToken);
}
```

A replayed message is a new message with the same `MessageId`, a `darkpeak-replay-count` header and the dead-letter headers removed; the attempt count starts again, and a replayed request keeps its reply address. The replayer releases every dead letter it did not finish with, also when the filter or the transport throws. A cancelled replay throws `OperationCanceledException` (it does not return a report): what was replayed stays replayed and the rest is put back. `IConsumerControl.PauseAsync` and `ResumeAsync` return a `Result`: a refusal by the transport (also a broker failure RabbitMQ meets while cancelling or restoring its subscription) is reported and leaves the state unchanged, so repeat the call; a call made while the consumer is stopping fails with `CONSUMER_STOPPED`. Deliveries waiting at the runtime are let go only after a resume the transport accepted.

## Serialization, telemetry, logging

- `JsonMessageSerializer` (System.Text.Json, web defaults, content type `application/json`) is the default `IMessageSerializer`; register your own as a singleton to use a source-generated context or another format. Bad input is a `Result`, never an exception: an unreadable payload is a `DeserializationError` that carries where the reader gave up, never the payload, and is dead-lettered at once.
- Telemetry uses the shared `DarkPeak.Functional` meter and activity source, so `WithDarkPeakFunctional()` subscribes to it ([observability](observability.md)). Spans: `publish {destination}` (producer) and `process {queue}` (consumer, a child of the publisher through the W3C `traceparent` and `tracestate` message headers; a batch is one span with a link per message). Tags follow the OpenTelemetry messaging conventions (`messaging.system`, `messaging.destination.name`, `messaging.operation.type`, `messaging.message.id`) and failures set `error.type`.
- Instruments: histograms `darkpeak.functional.messaging.publish.duration`, `.process.duration` (tag `darkpeak.functional.messaging.disposition` of `acknowledge`, `redeliver` or `dead_letter`; a batch uses `darkpeak.functional.messaging.result` instead), `.request.duration` and `.batch.size`; counters `.dead_letters` (tag `...dead_letter.reason` of `permanent`, `max_delivery_attempts` or `other`), `.consumer.pauses`, `.outbox.dispatch` and `.operations`. Message types, ids and error messages are never metric tags; the message id is a span attribute.
- Logging category `DarkPeak.Functional.Messaging`, event IDs 201 to 229 (runtime), with 301 to 399 for RabbitMQ, 401 to 499 reserved for Service Bus, 501 and 502 for the Dapper store, 551 and 552 for the EF store, 601 to 699 for Kafka, 701 to 799 reserved for SQS and 801 to 849 reserved for the AspNet endpoints, which log nothing today. Message bodies and headers are never logged. The logger comes from the `ILoggerFactory` in the container; no logging package is needed.
- The `darkpeak-` header prefix is reserved for the library. Application headers must not use it.

## Test it through a real container

```csharp
public static class MessagingTests
{
    // Tests resolve the consumers through a real container: ValidateOnBuild and ValidateScopes make a missing
    // transport, handler or lifetime mistake fail here, not when the first message arrives.
    public static ServiceProvider BuildForTests(IBilling billing)
    {
        var services = new ServiceCollection();
        services.AddSingleton(billing);
        services.AddOrderMessaging();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
```

`UseInMemory()` is a complete transport (consumers, retries, dead letters, ordering, request/reply and replay) for tests and prototypes: nothing leaves the process and nothing survives a restart. Resolve `InMemoryTransport` to count dead letters. The same `ConsumerOptions`, `Resilience` and handlers run unchanged against a real broker.

## Do not hand-roll

- A `while (true)` receive loop, `BasicAck`/`Complete`/`Abandon` calls, manual `try/catch` around a handler to pick ack or nack: return a `Result` and let the disposition follow.
- A retry loop, a delay or a "retry count" header in a handler: use `Resilience` for in-process retry and `MaxDeliveryAttempts` plus `RedeliveryBackoff` for redelivery.
- A dead-letter queue, a poison-message list or a replay script: dead-lettering is built in, and `IDeadLetterReplayer` moves messages back.
- Type names such as `typeof(T).FullName` in a header: use `[MessageType]`.
- A reply queue and a correlation dictionary for request/response: use `IMessageRequester`.
- A "paused" flag that a handler checks while a circuit is open: the consumer pauses itself.

## Gotchas

- A consumer of several types needs a wire name on every type (`[MessageType]` or `Handle<T, H>("name")`), and the type names are part of the contract with every other service: renaming a CLR type must not change them.
- A message type has one handler: registering a different handler for a type that already has one throws while the messaging builder runs.
- `ResiliencePolicy<Error>` is the only policy type a consumer or the outbox accepts. A policy with a narrower error type does not fit, because a handler fails with any `Error`.
- An outage (an open circuit) is held by the consumer and retried in place without counting an attempt, so a message that meets an open circuit still has all its attempts for ordinary failures. While it is held, the delivery occupies a concurrency slot and the broker's lock or consumer timeout on it keeps running; the broker's limits bound how long an outage can be outlasted.
- `PublishOptions.DeliverAfter` is not available on every broker. A transport that cannot delay a message returns a `PublishError` with code `DELIVER_AFTER_UNSUPPORTED`; the outbox never carries it.
- An unordered consumer with `MaxConcurrency` above 1 handles messages concurrently and in no set order, and a redelivery can reorder messages on every broker. Use `Ordered` and an ordering key when order matters.
- Exactly-once does not exist. Delivery is at least once: make handlers idempotent, or use an inbox ([messaging-outbox](messaging-outbox.md)).
- A message is dead-lettered by the runtime, not by the handler. Return a failure; do not call a broker.

API index: `IMessageHandler`, `IBatchMessageHandler`, `IRequestHandler`, `BatchItem`, `MessageContext`, `MessageTypeAttribute`, `IMessagePublisher`, `PublishOptions`, `IMessageRequester`, `RequestOptions`, `IMessageSerializer`, `JsonMessageSerializer`, `IMessagingBuilder`, `IConsumerRoutes`, `ConsumerOptions`, `OutboxOptions`, `IConsumerControl`, `ConsumerStatus`, `ConsumerState`, `IDeadLetterReplayer`, `ReplayOptions`, `ReplayReport`, `DeadLetteredMessage`, `MessagingServiceCollectionExtensions`, `AddDarkPeakMessaging`, `MapPublisher`, `AddConsumer`, `AddBatchConsumer`, `AddRequestHandler`, `AddRequester`, `AddDeadLetterReplay`, `AddOutboxDispatcher`, `Disposition`, `Acknowledge`, `Redeliver`, `DeadLetter`, `MessagingError`, `DeserializationError`, `PublishError`, `UnknownMessageTypeError`, `MessagingConfigurationError`, `TransientError`, `PermanentError`, `MessagingErrors`, `AsTransient`, `AsPermanent`, `Cause`, `IsPermanent`, `RetryAfterOf`, `IsRetryableInProcess`, `ForTheWire`, `MessagingJsonSerializerOptionsExtensions`, `AddMessagingErrorTypes`, `MessagingHeaders`, `InMemoryTransport`, `InMemoryMessagingBuilderExtensions`, `UseInMemory`, `InMemoryOutboxStore`, `UseInMemoryOutbox`
