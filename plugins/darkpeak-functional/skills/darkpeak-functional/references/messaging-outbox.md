# Messaging: transactional outbox and inbox

Use when a business write and a message must not disagree: the order is saved and its `OrderPlaced` message is sent, or neither is. The message is staged in a table in the same database transaction as the business rows, and a dispatcher sends staged entries later, at least once. The consumer's inbox drops the duplicates that at-least-once delivery produces.

Add: `dotnet add package DarkPeak.Functional.Messaging.Dapper` (PostgreSQL) or `dotnet add package DarkPeak.Functional.Messaging.EntityFramework` (PostgreSQL and SQLite), next to `DarkPeak.Functional.Messaging` ([messaging](messaging.md)). They build on `ExecuteInTransactionAsync` from `DarkPeak.Functional.Dapper` and `DarkPeak.Functional.EntityFramework` ([dapper](dapper.md), [entityframework](entityframework.md)), so the transaction semantics are the ones you already use: commit on `Success`, roll back on `Failure`, an exception or cancellation.

| Need | API | Notes |
|---|---|---|
| Stage a message | `IOutbox.Stage(message, PublishOptions?)` | Pure: serializes, routes and captures the trace context, and returns an `OutboxEntry` to write inside your transaction. `DeliverAfter` is rejected with `DELIVER_AFTER_UNSUPPORTED` |
| Write the entry (Dapper) | `connection.AddToOutboxAsync(transaction, entry, ct)` | In the caller's transaction |
| Write the entry (EF Core) | `context.AddToOutboxAsync(entry, ct)` | Tracked until `SaveChangesAsync`, in the active transaction |
| Deduplicate a delivery (Dapper) | `connection.TryRecordInboxAsync(transaction, consumer, messageId, ct)` | Returns `InboxOutcome`: `FirstDelivery` or `Duplicate`. Do the handler's effects only for `FirstDelivery`, and commit them with the record |
| Deduplicate a delivery (EF Core) | `context.TryRecordInboxAsync(consumer, messageId, ct)` | Writes the row immediately, inside the active transaction, without saving other tracked changes |
| Create the tables (Dapper) | `DapperOutboxExtensions.CreateSchemaSql` | PostgreSQL 13+. Run it once, with your migrations |
| Create the tables (EF Core) | `modelBuilder.AddMessagingOutbox()` in `OnModelCreating`, then a migration | Maps `darkpeak_outbox` and `darkpeak_inbox` |
| Register the store | `UseDapperOutbox(() => connection)` or `UseEntityFrameworkOutbox<TContext>()` | The EF store needs `AddDbContextFactory<TContext>`: it opens one context per operation |
| Run the dispatcher | `AddOutboxDispatcher(o => o with { ... })` | A hosted service. `OutboxOptions`: `BatchSize` 20, `PollInterval` 1 s, `LeaseDuration` 30 s, `MaxAttempts` 20, `Backoff` (1 s, doubling, up to 5 min), `Resilience`, `RetainDispatchedFor` 1 day |
| Tests without a database | `UseInMemoryOutbox()`, `InMemoryOutboxStore` | `Add(entry)`, `Pending`, `Parked`, `TryRecordInbox(consumer, id)`. Same rules as the database stores |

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

Entity Framework Core:

```csharp
public sealed class OrdersContext(DbContextOptions<OrdersContext> options) : DbContext(options)
{
    public DbSet<OrderRow> Orders => Set<OrderRow>();

    // Add the outbox and inbox tables to the model, then create a migration for them like any other table.
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OrderRow>().HasKey(order => order.Id);
        modelBuilder.AddMessagingOutbox();
    }
}

// Entity Framework: AddToOutboxAsync is tracked until SaveChanges, so the entry and the order are saved in one transaction.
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

Registration:

```csharp
public static class OutboxRegistration
{
    // The dispatcher sends what the store holds, at least once, with the same message id every time. Entries that fail
    // MaxAttempts times are parked for a person. UseInMemory() stands for the real transport.
    public static IServiceCollection AddDapperOutbox(this IServiceCollection services, Func<DbConnection> connections) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<OrderPlaced>("orders")
            .UseDapperOutbox(connections)
            .AddOutboxDispatcher(options => options with { BatchSize = 50, MaxAttempts = 20 })
            .AddConsumer<OrderPlaced, DapperBilling>(options => options with { Queue = "orders" }));

    // The store opens its own context for each claim, so it needs a factory.
    public static IServiceCollection AddEntityFrameworkOutbox(this IServiceCollection services, Action<DbContextOptionsBuilder> configure)
    {
        services.AddDbContextFactory<OrdersContext>(configure);
        return services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<OrderPlaced>("orders")
            .UseEntityFrameworkOutbox<OrdersContext>()
            .AddOutboxDispatcher());
    }

    // Without a database (tests, prototypes): the in-memory store follows the same rules.
    public static IServiceCollection AddInMemoryOutbox(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .UseInMemoryOutbox()
            .MapPublisher<OrderPlaced>("orders")
            .AddOutboxDispatcher());
}
```

## How the dispatcher keeps its promises

- **At least once, never lost.** An entry is marked sent only after the broker confirmed it. A crash in between sends it again with the same message id, which is why a consumer needs the inbox (or an idempotent handler). The dispatch log line (217) and the `sent` count follow only a completion the store confirmed; a lost lease logs a store failure (225) and nothing else, and the entry is counted once, by the dispatcher that completes it.
- **Leases.** A claim lasts `LeaseDuration` and carries a fresh lease token. Every settlement (`CompleteAsync`, `RescheduleAsync`, `ParkAsync`) must present the token, and a stale, expired or reused one returns a `ConflictError` with code `OUTBOX_LEASE_LOST` (`OutboxStoreErrors.LeaseLost`) without changing the row, so a dispatcher that stalled cannot settle the entry of the one that took over.
- **Failures.** A failed send is rescheduled after `Backoff` and counts towards `MaxAttempts` (20, about an hour of broker outage with the default backoff); after that the entry is parked for a person. The send runs through `Resilience` when you configure a `ResiliencePolicy<Error>`. A verdict the store refuses (a lost lease) is logged as a store failure and never as parked or rescheduled.
- **Ordering.** Entries with the same ordering key are dispatched in the order they were staged. On PostgreSQL, writers lock the key until the transaction commits, so a transaction that stages several keys must take them in a consistent order or it can deadlock. SQLite relies on its immediate transaction.
- Dispatched entries are purged after `RetainDispatchedFor`. The inbox is never purged by the library, and neither is the list of parked entries: the application owns inbox retention and looking at parked entries.

## Do not hand-roll

- Publishing to the broker inside the business transaction, or after it commits with a catch block: stage the entry in the transaction instead.
- A polling table, a "sent" flag, a lease column or a retry counter of your own.
- A `processed_messages` table: use `TryRecordInboxAsync` in the handler's transaction.
- A second transaction for the staged message: it must be the same transaction as the business write.

## Gotchas

- The inbox record and the handler's effects must commit together. Write the record, do the effects only for `FirstDelivery`, and commit once.
- Staging a message does not publish it: nothing is sent until a dispatcher runs. Without `AddOutboxDispatcher` the table only grows.
- The Dapper store is PostgreSQL only (13 or later). The EF store supports PostgreSQL and SQLite; other providers are not covered.
- `UseEntityFrameworkOutbox<TContext>()` needs `AddDbContextFactory<TContext>`, and the context's model must call `AddMessagingOutbox()`.
- A cancelled call that reaches the EF store ends in `OperationCanceledException`, like any EF Core call, rather than in a `Failure`.

API index: `IOutbox`, `IOutboxStore`, `OutboxEntry`, `OutboxClaim`, `OutboxStoreErrors`, `LeaseLost`, `InboxOutcome`, `FirstDelivery`, `Duplicate`, `DapperOutboxExtensions`, `DapperOutboxStore`, `UseDapperOutbox`, `AddToOutboxAsync`, `TryRecordInboxAsync`, `EntityFrameworkOutboxExtensions`, `EntityFrameworkOutboxStore`, `AddMessagingOutbox`, `UseEntityFrameworkOutbox`
