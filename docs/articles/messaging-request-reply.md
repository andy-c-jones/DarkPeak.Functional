# Messaging: request/reply and dead letters

Both features sit on the same runtime as [messaging](messaging.md) and work with every transport.

## Request/reply

Use it when a caller needs an answer from another service over the broker: a price lookup, a validation, a command with a result. The caller gets a `Result<TResponse, Error>` and the responder is an ordinary consumer.

```csharp
public sealed record PriceQuery(string Sku);
public sealed record Price(string Sku, decimal Amount);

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

services.AddDarkPeakMessaging(messaging => messaging
    .UseInMemory()
    .MapPublisher<PriceQuery>("prices")
    .AddRequester()
    .AddRequestHandler<PriceQuery, Price, PriceHandler>(options => options with { Queue = "prices" }));
```

### Semantics

- The requester sends the request with a fresh correlation id and a **reply address** that belongs to the requesting process, then waits. The reply is matched by the correlation id.
- No reply within `RequestOptions.Timeout` (default 30 seconds) is a `TimeoutError` with the code `REPLY_TIMEOUT`. The caller's `CancellationToken` cancels the wait.
- A request handler's failure is the **answer** unless it is a `TransientError`, a `RateLimitError`, a `CircuitBreakerOpenError` or an `InternalError`. So `NotFoundError`, `ValidationError`, `ConflictError`, `TimeoutError`, `UnauthorizedError` and a `PermanentError` are sent back as the reply and the caller sees the same error type. The four exceptions are retried by the consumer's ordinary redelivery while the caller keeps waiting; if the caller times out first, the late reply is acknowledged and dropped.
- A request that is dead-lettered (too many attempts, or a payload the responder cannot read) also gets an error reply, so the caller does not wait for its timeout. That reply is a courtesy and never decides the outcome: the dead letter is already decided and stays, the reply is sent once and bounded by 30 seconds and by the delivery's lifetime (a stop cancels it), and a reply that cannot be sent (the requester went away, the reply queue is gone) is logged with event 228 and not retried, so the request is never handled again because of it. The caller then runs into its timeout.
- Failure replies cross a service boundary, so they are prepared with `ForTheWire()`: the caller receives the error type and message, but an `InternalError` loses its message and stack trace, including when it is the `Cause` of a transient or permanent error. Those details stay in the responder's logs.
- A request consumer cannot be `Ordered`.

### Idempotency

The reply is sent and confirmed **before** the request is acknowledged, so a crash in between runs the handler a second time. A request handler must therefore be idempotent, or be a read. A requester that retries a command should send a stable message identity in the command itself, and let the responder use an [inbox](messaging-outbox.md).

### How each broker routes the reply

| Broker | Reply path | Cleanup | Notes |
|---|---|---|---|
| In-memory | An in-process reply channel per requester | Disposed with the requester | Used by every test of the feature |
| RabbitMQ | Direct reply-to: a pseudo-queue on the requester's channel | The channel's end | Needs permission for **one temporary exclusive queue per channel**, even when `declareQueues` is off. Direct replies are volatile, auto-acknowledged and not mandatory, so a lost reply is a `REPLY_TIMEOUT`, never a duplicate |
| Kafka | One shared reply topic (`darkpeak.replies`) on which each requester reads its own instance key | The requester's subscription ends with it; a newly declared reply topic keeps messages for five minutes | The topic is created when `DeclareTopology` is on; otherwise provision it |
| Azure Service Bus | A session-enabled reply queue (`ServiceBusTransportOptions.ReplyQueue`); each requester accepts a session with a unique id, and the responder sends the reply with that session id | The requester releases its session when it is disposed; replies nobody is listening for any more wait until the queue's time to live removes them | You provision the queue, with sessions enabled and a short time to live; without `ReplyQueue` a request fails with `REPLY_QUEUE_NOT_CONFIGURED` |
| Amazon SQS | One private standard queue per requester (`darkpeak-reply-<id>`), created when the reply channel opens; the request carries its address and the responder sends the reply straight to it | The requester deletes its queue when it is disposed; unread replies expire after `ReplyMessageRetention` (15 minutes), and a heartbeat tag lets a sweep delete the queue of a crashed process once the heartbeat is older than `ReplyQueueStaleAfter` (1 hour) | Needs `sqs:CreateQueue` **even when `CreateTopology` is off**, because a requester always owns its own queue; `sqs:TagQueue` for the sweep (without it the queue is created untagged and never swept), and `sqs:ListQueues`, `sqs:ListQueueTags` and `sqs:DeleteQueue` for the sweep itself. A reply that is dead-lettered is dropped: reply queues have no dead-letter queue. The responder needs `sqs:SendMessage` on those queues |

The SQS reply path, its permissions and its cleanup are described in full with that transport in [providers](messaging-providers.md#amazon-sqs).

## Dead letters

A message is dead-lettered by the runtime, never by the handler: a permanent failure goes there at once, any other failure after `MaxDeliveryAttempts`. The dead-lettered copy keeps the original body and headers and adds the reason (`MaxDeliveryAttemptsExceeded`, or `Permanent: <error type>`), the error type, a bounded error message and the original queue.

`IDeadLetterReplayer` moves dead letters back after the cause is fixed:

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

Register it with `AddDeadLetterReplay()`. `ReplayOptions` has `Filter`, `Destination` (default: the queue the message came from), `MaxMessages` (100), `DryRun` and `Throttle` (a pause between messages). The `ReplayReport` counts `Examined`, `Replayed`, `Skipped`, `Failed` (published nowhere, put back) and `Duplicated` (published but not removable, so it exists twice until the next replay).

- A replayed message is a **new** message with the same `MessageId`, a `darkpeak-replay-count` header and the dead-letter headers removed. Its attempt count starts again. A replayed **request** keeps its reply address, so it is answered like a new one; whoever asked has usually given up, so the answer is dropped by the requester (event 215) or by a reply queue nobody reads, and what matters is that the handler ran again.
- Replay publishes first and removes second. A crash in between duplicates a message and never loses one.
- The replayer releases every dead letter it did not finish with, also when the filter or the transport throws. A cancelled replay **throws** `OperationCanceledException` instead of returning a report: what was replayed before stays replayed, everything else is put back, and a dead letter that was replayed is never put back (that would send it twice). A release the transport refuses is logged with event 229 and the broker's lock puts the dead letter back later.
- `IConsumerControl` pauses and resumes a consumer by name (`PauseAsync`, `ResumeAsync`, `Status`). Both return a `Result`: a pause or resume that the transport refuses, or that is cancelled, is reported to the caller (`CONSUMER_CONTROL_FAILED`, never the exception text) and leaves the consumer's state as it was, so the call can simply be repeated; a call made while the consumer is stopping fails with `CONSUMER_STOPPED`. A transport that applies the pause asynchronously (RabbitMQ cancels its subscription on the broker) reports a broker failure through the same call, never as a success. Deliveries wait at the runtime while the consumer is paused, whatever the transport did, and they are let go only after a resume the transport accepted, never during a resume that is still running or that failed. A consumer with `PauseOnDeadLetter` stops taking messages once one is dead-lettered, which is how an ordered line is stopped for a person to look at it; if the transport refuses that pause (or the resume when a circuit closes), the consumer tries again every two seconds, until it stops.
- To do this over HTTP, with an authorization policy that cannot be forgotten, see [health checks and operations](messaging-operations.md).

### What the brokers allow

Reading dead letters is not equally natural everywhere. RabbitMQ has no non-destructive peek: the transport reads without acknowledging and returns the messages by closing the channel, which can change their order and briefly hides them from other readers. Kafka reads with manual assignment and never joins the replay group; only the owning group member can remove a record. Service Bus can peek a queue's dead-letter sub-queue without locking anything; taking dead letters locks them, and the transport renews that lock until the lease is removed or released, up to `MaxLockRenewalDuration`. SQS peeks by receiving and giving the messages back at once; taking dead letters hides them for `DeadLetterLease` (5 minutes), and the transport extends that lease until the caller removes or releases them, up to `MaxDeadLetterLease` (1 hour). See [providers](messaging-providers.md).

> **What is verified where.** Request/reply and replay run in the shared contract suites against the in-memory transport on any machine. The same suites run against RabbitMQ, Kafka and SQS (ElasticMQ) through Testcontainers, and against Azure Service Bus through its emulator, in CI only. The Service Bus and SQS adapters also run the contract against an in-process fake broker on every build, which proves their mapping, not the broker.
