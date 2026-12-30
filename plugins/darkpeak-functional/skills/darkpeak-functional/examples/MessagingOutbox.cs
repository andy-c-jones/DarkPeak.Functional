using System.Data.Common;
using DarkPeak.Functional;
using DarkPeak.Functional.Dapper;
using DarkPeak.Functional.EntityFramework;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Messaging;
using DarkPeak.Functional.Messaging.Dapper;
using DarkPeak.Functional.Messaging.EntityFramework;
using DarkPeak.Functional.Messaging.InMemory;
using Examples.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Examples.MessagingOutbox;

// Dapper: the entry is written in the same transaction as the business row, so both commit or neither does.
// The dispatcher sends staged entries later; the consumer's inbox drops a message it has already handled.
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

public sealed class OrderRow
{
    public string Id { get; set; } = "";

    public string Customer { get; set; } = "";

    public decimal Total { get; set; }
}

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
