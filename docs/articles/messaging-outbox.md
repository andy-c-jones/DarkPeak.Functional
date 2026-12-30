# Messaging: transactional outbox and inbox

A business write and the message that announces it must not disagree: the order is saved **and** `OrderPlaced` is sent, or neither happens. Publishing to a broker inside a database transaction cannot give that (the broker is not part of the transaction), and publishing after the commit can lose the message when the process dies in between.

The **outbox** solves the sending side. The message is staged as a row in the same database transaction as the business rows, and a dispatcher sends staged rows afterwards, at least once. The **inbox** solves the receiving side: at-least-once delivery produces duplicates, and an inbox row, committed together with the handler's effects, lets the handler recognise a duplicate and do nothing.

| Package | Database |
|---|---|
| `DarkPeak.Functional.Messaging.Dapper` | PostgreSQL 13 or later, with Dapper |
| `DarkPeak.Functional.Messaging.EntityFramework` | PostgreSQL and SQLite, with EF Core |

```bash
dotnet add package DarkPeak.Functional.Messaging.Dapper            # or .EntityFramework
```

Both build on `ExecuteInTransactionAsync` from the [Dapper](dapper.md) and [Entity Framework](entity-framework.md) packages, so the transaction semantics are the ones you already use: commit on `Success`, roll back on `Failure`, an exception or cancellation. The messaging stores depend on those packages and on the messaging abstractions; the core packages do not know about messaging.

## Staging a message

`IOutbox.Stage(message, options)` is pure: it serializes the message, resolves its destination, captures the current trace context and returns an `OutboxEntry`. It writes nothing. You write the entry inside your transaction:

```csharp
public sealed class DapperOrders(Func<DbConnection> connections, IOutbox outbox)
{
    public async Task<Result<Unit, Error>> PlaceAsync(OrderPlaced order, CancellationToken cancellationToken)
    {
        await using var connection = connections();
        return await connection.ExecuteInTransactionAsync(
            (conn, transaction) => conn
                .ExecuteResultAsync(
                    "INSERT INTO orders (id, customer, total) VALUES (@OrderId, @Customer, @Total)",
                    order,
                    transaction: transaction,
                    cancellationToken: cancellationToken)
                .Bind(_ => outbox.Stage(order, new PublishOptions { MessageId = order.OrderId, OrderingKey = order.Customer }))
                .BindAsync(entry => conn.AddToOutboxAsync(transaction, entry, cancellationToken)),
            cancellationToken: cancellationToken);
    }
}
```

With Entity Framework Core, call `modelBuilder.AddMessagingOutbox()` in `OnModelCreating` (it maps the `darkpeak_outbox` and `darkpeak_inbox` tables), create a migration, and write the entry through the context. `AddToOutboxAsync` is tracked until `SaveChangesAsync`, so the entry and the order are saved in one transaction:

```csharp
public sealed class OrdersContext(DbContextOptions<OrdersContext> options) : DbContext(options)
{
    public DbSet<OrderRow> Orders => Set<OrderRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OrderRow>().HasKey(order => order.Id);
        modelBuilder.AddMessagingOutbox();
    }
}

public sealed class EntityFrameworkOrders(OrdersContext db, IOutbox outbox)
{
    public Task<Result<Unit, Error>> PlaceAsync(OrderPlaced order, CancellationToken cancellationToken) =>
        db.ExecuteInTransactionAsync(
            context =>
            {
                context.Set<OrderRow>().Add(new OrderRow { Id = order.OrderId, Customer = order.Customer, Total = order.Total });
                return Task.FromResult(outbox.Stage(order, new PublishOptions { MessageId = order.OrderId, OrderingKey = order.Customer }))
                    .BindAsync(entry => context.AddToOutboxAsync(entry, cancellationToken))
                    .BindAsync(_ => context.SaveChangesResultAsync(cancellationToken))
                    .Map(_ => Unit.Value);
            },
            cancellationToken);
}
```

For Dapper, create the tables once with the `DapperOutboxExtensions.CreateSchemaSql` script, together with your other migrations.

`PublishOptions.DeliverAfter` is rejected when staging, with the code `DELIVER_AFTER_UNSUPPORTED`: not every broker can delay a message, and the outbox must work with all of them.

## Dispatching

```csharp
// Dapper
services.AddDarkPeakMessaging(messaging => messaging
    .UseRabbitMQ(factory)                 // or any transport
    .MapPublisher<OrderPlaced>("orders")
    .UseDapperOutbox(() => new NpgsqlConnection(connectionString))
    .AddOutboxDispatcher(options => options with { BatchSize = 50, MaxAttempts = 20 }));

// Entity Framework: the store opens one context per claim, so it needs a factory
services.AddDbContextFactory<OrdersContext>(options => options.UseNpgsql(connectionString));
services.AddDarkPeakMessaging(messaging => messaging
    .UseRabbitMQ(factory)
    .MapPublisher<OrderPlaced>("orders")
    .UseEntityFrameworkOutbox<OrdersContext>()
    .AddOutboxDispatcher());
```

`AddOutboxDispatcher` is a hosted service. `OutboxOptions` defaults: `BatchSize` 20, `PollInterval` 1 s, `LeaseDuration` 30 s, `MaxAttempts` 20, `Backoff` 1 s doubling up to 5 min, `RetainDispatchedFor` 1 day, and an optional `Resilience` (`ResiliencePolicy<Error>`) around each send.

How the dispatcher keeps its promises:

- **At least once, never lost.** An entry is marked sent only after the broker confirmed it. A crash in between sends it again with the same message id. That is why the consumer needs the inbox (or an idempotent handler). The log line (event 217) and the `outbox.dispatch` count for `sent` are written only after the store confirmed the completion: a dispatcher whose lease was lost has put the message on the broker but reports a store failure (event 225) and nothing else, and the dispatch is reported once, by the dispatcher whose completion was confirmed.
- **Leases.** A claim lasts `LeaseDuration` and carries a fresh lease token. Every settlement (`CompleteAsync`, `RescheduleAsync`, `ParkAsync`) must present it, and a stale, expired or reused token returns a `ConflictError` with the code `OUTBOX_LEASE_LOST` without changing the row. A dispatcher that stalled cannot settle the entry of the one that took over.
- **Failures.** A failed send is rescheduled after `Backoff` and counts towards `MaxAttempts` (20 attempts is roughly an hour of broker outage with the default backoff). After that the entry is **parked** for a person. Nothing is dropped. The log line and the `outbox.dispatch` count for `rescheduled` or `parked` are written only after the store accepted the verdict; a store that refuses it (a lost lease, a failed write) is logged as a store failure (event 225) and the entry is claimed again later.
- **Ordering.** Entries with the same ordering key are dispatched in the order they were staged. On PostgreSQL the writer takes a transaction-scoped advisory lock on the key and holds it until commit, so a transaction that stages several keys must take them in a consistent order or it can deadlock. SQLite relies on its immediate transaction.
- **Retention.** Dispatched entries are purged after `RetainDispatchedFor`. The library never purges the inbox or the parked entries; the application owns inbox retention and looking at parked entries.

## The inbox

Record the message in the handler's transaction, do the effects only for the first delivery, and commit once:

```csharp
public sealed class DapperBilling(Func<DbConnection> connections) : IMessageHandler<OrderPlaced>
{
    // The inbox row and the invoice commit together: a redelivery sees the row and does nothing.
    public async Task<Result<Unit, Error>> HandleAsync(OrderPlaced message, MessageContext context, CancellationToken cancellationToken)
    {
        await using var connection = connections();
        return await connection.ExecuteInTransactionAsync(
            (conn, transaction) => conn
                .TryRecordInboxAsync(transaction, "billing", context.MessageId, cancellationToken)
                .BindAsync(outcome => outcome switch
                {
                    FirstDelivery => conn
                        .ExecuteResultAsync(
                            "INSERT INTO invoices (order_id, total) VALUES (@OrderId, @Total)",
                            message,
                            transaction: transaction,
                            cancellationToken: cancellationToken)
                        .Map(_ => Unit.Value),
                    Duplicate => Task.FromResult(Result.Success<Unit, Error>(Unit.Value)),
                }),
            cancellationToken: cancellationToken);
    }
}
```

`TryRecordInboxAsync` returns `FirstDelivery` or `Duplicate`. The key is the consumer name together with the message id. With Entity Framework Core, `context.TryRecordInboxAsync(consumer, messageId, ct)` writes the row immediately, inside the active transaction, without saving other tracked changes.

## Without a database

`UseInMemoryOutbox()` and `InMemoryOutboxStore` follow the same rules (leases, ordering, parking) for tests and prototypes. They are not durable, which is the point of using them only in tests.

> **What is verified where.** The dispatcher, the lease rules and the in-memory store run in the shared contract suites on any machine. The PostgreSQL behavior of the Dapper and Entity Framework stores (44 cases) runs through Testcontainers in CI only; the EF store's SQLite cases run locally. Neither store has been run against a managed PostgreSQL service.

## Gotchas

- The inbox record and the handler's effects must commit together; recording first and doing the effects later in another transaction loses messages.
- Staging does not publish. Without `AddOutboxDispatcher` the table only grows.
- The Dapper store is PostgreSQL only (13 or later). The EF store supports PostgreSQL and SQLite; other EF providers are not covered.
- `UseEntityFrameworkOutbox<TContext>()` needs `AddDbContextFactory<TContext>`, and the context's model must call `AddMessagingOutbox()`.
- A cancelled call that reaches the EF store ends in `OperationCanceledException`, like any EF Core call, rather than in a `Failure`.
