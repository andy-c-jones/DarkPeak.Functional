using DarkPeak.Functional.EntityFramework;
using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.EntityFramework.Tests;

internal sealed class StoreHarness : IOutboxStoreHarness
{
    private readonly ServiceProvider _services;
    private readonly string? _sqlitePath;

    private StoreHarness(Action<DbContextOptionsBuilder> configure, string? sqlitePath)
    {
        _sqlitePath = sqlitePath;
        var builder = new Builder();
        builder.Services.AddDbContextFactory<OrdersContext>(configure);
        builder.UseEntityFrameworkOutbox<OrdersContext>();
        _services = builder.Services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }

    public static async Task<StoreHarness> CreateAsync(Action<DbContextOptionsBuilder> configure, string? sqlitePath = null)
    {
        var harness = new StoreHarness(configure, sqlitePath);
        await using var context = await harness.OpenAsync();
        await context.Database.EnsureCreatedAsync();
        return harness;
    }

    public IOutboxStore Store => _services.GetRequiredService<IOutboxStore>();

    public Task<OrdersContext> OpenAsync() =>
        _services.GetRequiredService<IDbContextFactory<OrdersContext>>().CreateDbContextAsync();

    public Task AddAsync(OutboxEntry entry) =>
        WriteAsync(context => context.AddToOutboxAsync(entry), commit: true);

    public Task AddInRolledBackTransactionAsync(OutboxEntry entry) =>
        WriteAsync(context => context.AddToOutboxAsync(entry), commit: false);

    public Task<InboxOutcome> RecordInboxAsync(string consumer, string messageId) =>
        WriteAsync(context => context.TryRecordInboxAsync(consumer, messageId), commit: true);

    public Task<InboxOutcome> RecordInboxInRolledBackTransactionAsync(string consumer, string messageId) =>
        WriteAsync(context => context.TryRecordInboxAsync(consumer, messageId), commit: false);

    private async Task<T> WriteAsync<T>(Func<DbContext, Task<Result<T, Error>>> write, bool commit)
    {
        await using var db = await OpenAsync();
        if (commit)
        {
            var result = await db.ExecuteInTransactionAsync(async context =>
            {
                var staged = await write(context);
                return await staged.BindAsync(async value => (await context.SaveChangesResultAsync()).Map(_ => value));
            });
            return result.GetValueOrThrow();
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        var outcome = (await write(db)).GetValueOrThrow();
        await db.SaveChangesAsync();
        await transaction.RollbackAsync();
        return outcome;
    }

    public async Task<bool> ExistsAsync(string id)
    {
        await using var db = await OpenAsync();
        return await db.Database.SqlQuery<string>($"SELECT id FROM darkpeak_outbox WHERE id = {id}").AnyAsync();
    }

    public async Task<bool> IsParkedAsync(string id)
    {
        await using var db = await OpenAsync();
        return await db.Database.SqlQuery<string>(
            $"SELECT id FROM darkpeak_outbox WHERE id = {id} AND parked_at IS NOT NULL").AnyAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        if (_sqlitePath is not null)
            File.Delete(_sqlitePath);
    }

    private sealed class Builder : IMessagingBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
    }
}

internal sealed class OrdersContext : DbContext
{
    public OrdersContext(DbContextOptions<OrdersContext> options) : base(options)
    {
        ChangeTracker.AutoDetectChangesEnabled = false;
        ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>().ToTable("orders");
        modelBuilder.AddMessagingOutbox();
    }
}

internal sealed record Order(int Id);
