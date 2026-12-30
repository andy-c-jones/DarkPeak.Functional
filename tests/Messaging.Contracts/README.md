# Messaging contract suites

Reusable test suites that every messaging transport and every outbox store must pass. They test through the SPI in
`DarkPeak.Functional.Messaging.Abstractions` only, so the in-memory implementations and the real brokers run the same tests.

This folder is not a project. Test projects link the files:

```xml
<Compile Include="..\Messaging.Contracts\**\*.cs" LinkBase="Contracts" />
```

## Transports: `TransportContract`

1. Implement `ITransportHarness` for your broker: the transport under test, a fresh declared queue per test (`NewQueue`), a fresh queue that
   supports ordering by key (`NewOrderedQueue`: an SQS FIFO queue, a Service Bus queue with sessions; the same as `NewQueue` where every
   queue orders), a destination the broker must reject (`UnroutableDestination`, or `null` when destinations are created on demand), and
   the time the broker needs (`Patience`, `Quiet`, `ShortDelay`). Say `SupportsDeliverAfter => false` when the broker cannot hold a
   message back on send (RabbitMQ without a delay plugin, Kafka). Dispose the harness to delete what the test created.
2. Add a class that derives from `TransportContract`, marked `[InheritsTests]`, whose `CreateHarnessAsync` returns your harness.
3. `InMemoryTransportShould` in `DarkPeak.Functional.Messaging.Tests` is the reference.

What the suite pins down, and therefore what every transport must do:

| Area | Contract |
|---|---|
| Envelope | message id, type, correlation id, content type, source queue, body, headers (including `traceparent`) arrive as sent; the first delivery is attempt 1 |
| Acknowledge | an acknowledged message is never delivered again |
| Redeliver | the attempt count rises by one per redelivery, immediate redeliveries included; a delay is honoured to 80 percent |
| Dead-letter | the message leaves the queue; the dead letter keeps reason, error type name, error message, original queue, message id and body; peek, receive, remove and release work |
| Delay | `DeliverAfter` holds a message back, or, when the harness says `SupportsDeliverAfter => false`, the send fails with a `PublishError` coded `DELIVER_AFTER_UNSUPPORTED` and nothing is delivered (never an early delivery, never a skipped test); the delay of a `Redeliver` is always honoured |
| Concurrency | never more than `MaxConcurrency` deliveries in the processor, and the concurrency is used |
| Pause and stop | no delivery while paused; stop waits for the delivery in flight and takes no more; `Status` follows |
| Faults | an exception from the processor never loses the message; a failed send is a `Result`, not an exception |
| Ordering | on an ordered endpoint (a `NewOrderedQueue` queue) the processor is invoked in publish order per key, one at a time; with `MaxInFlightPerKey` above 1 up to that many of a key are in flight, still entering in publish order. The window test preloads the key's messages before the consumer starts, so a FIFO broker can really hand out several of one group together |
| Replies | every transport opens a reply channel; replies are routed by address and correlation id, reach only their channel, carry the `Session` as ordering key, and stop when the channel is disposed |

Things the suite cannot see (you test them in your own project, with fakes where there is no broker): settling the copy before the original,
broker-side limits above `MaxDeliveryAttempts`, lock renewal, reconnects, and anything that needs a broker fault.

## Stores: `OutboxStoreContract`

Implement `IOutboxStoreHarness` (add an entry inside a transaction that commits or rolls back, look entries up, record an inbox row) and
derive from `OutboxStoreContract`. `InMemoryOutboxStoreShould` is the reference. The suite pins down leases that exclude and expire, retry
with a delay, parking, one entry per ordering key at a time in staging order (a parked entry leaves a gap), atomicity with the caller's
transaction, and inbox deduplication per consumer.

Settlement is fenced by a lease token. `ClaimAsync` gives every claim a fresh, non-empty `OutboxClaim.LeaseToken`, and `CompleteAsync`,
`RescheduleAsync` and `ParkAsync` take it back. A store applies a settlement in one atomic step, only to an entry that is still pending and
whose unexpired lease carries that token, and then clears the lease; for a token that is stale (the entry was claimed again), expired,
never issued, empty, already used, or for an unknown entry it changes nothing and returns `OutboxStoreErrors.LeaseLost(id)`, a
`ConflictError` with code `OUTBOX_LEASE_LOST`. In SQL that is one `UPDATE ... WHERE id = @id AND lease_token = @token AND lease_until > @now
AND dispatched_at IS NULL AND parked_at IS NULL` and a check that one row was affected; the suite proves it for all three settlements.
