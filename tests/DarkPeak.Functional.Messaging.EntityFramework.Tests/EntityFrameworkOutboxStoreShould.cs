using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Testcontainers.PostgreSql;
using TUnit.Core.Interfaces;

namespace DarkPeak.Functional.Messaging.EntityFramework.Tests;

[InheritsTests]
[NotInParallel]
[ClassDataSource<PostgresFixture>(Shared = SharedType.PerClass)]
public sealed class EntityFrameworkOutboxStoreShould(PostgresFixture fixture) : RelationalStoreContract
{
    private protected override async Task<StoreHarness> CreateStoreAsync()
    {
        var harness = await StoreHarness.CreateAsync(options => options.UseNpgsql(fixture.ConnectionString));
        await using var db = await harness.OpenAsync();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE darkpeak_outbox, darkpeak_inbox, orders");
        return harness;
    }

    [Test]
    public async Task Skip_a_locked_head_but_not_let_its_successor_overtake_it()
    {
        await using var harness = await CreateStoreAsync();
        await harness.AddAsync(Entry("one"));
        await harness.AddAsync(Entry("two"));
        await harness.AddAsync(Entry("other") with { OrderingKey = null });
        await using var db = await harness.OpenAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SELECT sequence FROM darkpeak_outbox WHERE id = 'one' FOR UPDATE");
        var claims = (await harness.Store.ClaimAsync(10, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(claims.Single().Entry.Id).IsEqualTo("other");
        await transaction.RollbackAsync();
        var next = (await harness.Store.ClaimAsync(10, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(next.Single().Entry.Id).IsEqualTo("one");
    }
}

public sealed class PostgresFixture : IAsyncInitializer, IAsyncDisposable
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public string ConnectionString => _container.GetConnectionString();
    public Task InitializeAsync() => _container.StartAsync();
    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

[InheritsTests]
public sealed class SqliteOutboxStoreShould : RelationalStoreContract
{
    private protected override Task<StoreHarness> CreateStoreAsync() => CreateSqliteAsync();

    [Test]
    public async Task Never_hand_out_leases_when_the_application_suppresses_the_save()
    {
        var interceptor = new SuppressSave();
        await using var harness = await CreateSqliteAsync(interceptor);
        await harness.AddAsync(Entry("one"));

        interceptor.Enabled = true;
        var failed = await harness.Store.ClaimAsync(1, TimeSpan.FromMinutes(1), CancellationToken.None);
        await Assert.That(failed.IsFailure).IsTrue();

        interceptor.Enabled = false;
        var claimed = (await harness.Store.ClaimAsync(1, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(claimed.Single().Entry.Id).IsEqualTo("one");
    }

    private static Task<StoreHarness> CreateSqliteAsync(params IInterceptor[] interceptors)
    {
        var path = Path.Combine(Path.GetTempPath(), $"outbox-{Guid.NewGuid():N}.sqlite");
        return StoreHarness.CreateAsync(options => options.UseSqlite($"Data Source={path};Pooling=False")
            .AddInterceptors(interceptors), path);
    }

    private sealed class SuppressSave : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Enabled ? InterceptionResult<int>.SuppressWithResult(0) : result);
    }
}
