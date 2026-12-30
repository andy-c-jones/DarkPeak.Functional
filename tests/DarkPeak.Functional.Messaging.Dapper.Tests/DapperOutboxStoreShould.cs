using System.Data.Common;
using Dapper;
using DarkPeak.Functional.Dapper;
using DarkPeak.Functional.Messaging.Contracts;
using Npgsql;
using Testcontainers.PostgreSql;
using TUnit.Core.Interfaces;

namespace DarkPeak.Functional.Messaging.Dapper.Tests;

[InheritsTests]
[NotInParallel]
[ClassDataSource<PostgresFixture>(Shared = SharedType.PerClass)]
public sealed class DapperOutboxStoreShould(PostgresFixture fixture) : OutboxStoreContract
{
    protected override async Task<IOutboxStoreHarness> CreateHarnessAsync()
    {
        await using var connection = fixture.Connect();
        await connection.ExecuteAsync("TRUNCATE darkpeak_outbox, darkpeak_inbox, orders");
        return new Harness(fixture);
    }

    private static OutboxEntry Entry(string id) => new()
    {
        Id = id,
        Destination = "orders",
        ContentType = "application/octet-stream",
        Body = new byte[] { 1, 2 },
        OrderingKey = "account",
    };

    [Test]
    public async Task Roll_back_inbox_outbox_and_business_effect_on_a_failed_result()
    {
        await using var harness = await CreateHarnessAsync();
        await using var connection = fixture.Connect();
        var result = await connection.ExecuteInTransactionAsync(async (db, tx) =>
        {
            await db.ExecuteAsync("INSERT INTO orders VALUES (1)", transaction: tx);
            (await db.TryRecordInboxAsync(tx, "orders", "m")).GetValueOrThrow();
            (await db.AddToOutboxAsync(tx, Entry("a"))).GetValueOrThrow();
            return Result.Failure<Unit, Error>(new ConflictError { Message = "Abort" });
        });

        await Assert.That(result is Failure<Unit, Error>(ConflictError)).IsTrue();
        await Assert.That(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM orders")).IsEqualTo(0);
        await Assert.That(await harness.ExistsAsync("a")).IsFalse();
        await Assert.That(await harness.RecordInboxAsync("orders", "m")).IsTypeOf<FirstDelivery>();
    }

    [Test]
    public async Task Skip_a_locked_head_without_claiming_its_successor()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("z") with { CreatedAt = DateTimeOffset.UtcNow.AddDays(1) });
        await harness.AddAsync(Entry("a"));
        await harness.AddAsync(Entry("b") with { OrderingKey = "other" });

        await using var connection = fixture.Connect();
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync("SELECT sequence FROM darkpeak_outbox WHERE id = 'z' FOR UPDATE", transaction: transaction);
        var claims = (await harness.Store.ClaimAsync(5, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(claims.Select(c => c.Entry.Id)).IsEquivalentTo(["b"]);
        await transaction.RollbackAsync();
        var next = (await harness.Store.ClaimAsync(5, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(next.Single().Entry.Id).IsEqualTo("z");
    }

    [Test]
    public async Task Store_only_a_bounded_description_of_the_underlying_failure()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("a"));
        var claim = (await harness.Store.ClaimAsync(1, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow().Single();
        var cause = new PublishError { Message = new string('a', 600), Metadata = new Dictionary<string, object> { ["secret"] = "private" } };
        (await harness.Store.ParkAsync("a", claim.LeaseToken, cause.AsPermanent(), CancellationToken.None)).GetValueOrThrow();

        await using var connection = fixture.Connect();
        var description = await connection.QuerySingleAsync<string>("SELECT last_error FROM darkpeak_outbox");
        await Assert.That(description).IsEqualTo(("PublishError: " + cause.Message)[..500]);
    }

    [Test]
    public async Task Accept_only_one_concurrent_delivery_per_consumer()
    {
        await using var harness = await CreateHarnessAsync();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => harness.RecordInboxAsync("billing", "m")));
        await Assert.That(outcomes.OfType<FirstDelivery>().Count()).IsEqualTo(1);
        await Assert.That(outcomes.OfType<Duplicate>().Count()).IsEqualTo(4);
    }

    private sealed class Harness(PostgresFixture postgres) : IOutboxStoreHarness
    {
        public IOutboxStore Store { get; } = new DapperOutboxStore(postgres.Connect);

        public Task AddAsync(OutboxEntry entry) =>
            WriteAsync((db, tx) => db.AddToOutboxAsync(tx, entry), commit: true);

        public Task AddInRolledBackTransactionAsync(OutboxEntry entry) =>
            WriteAsync((db, tx) => db.AddToOutboxAsync(tx, entry), commit: false);

        public async Task<bool> ExistsAsync(string id)
        {
            await using var connection = postgres.Connect();
            return await connection.ExecuteScalarAsync<bool>(
                "SELECT EXISTS (SELECT 1 FROM darkpeak_outbox WHERE id = @id)", new { id });
        }

        public async Task<bool> IsParkedAsync(string id)
        {
            await using var connection = postgres.Connect();
            return await connection.QuerySingleAsync<bool>(
                "SELECT parked_at IS NOT NULL FROM darkpeak_outbox WHERE id = @id", new { id });
        }

        public Task<InboxOutcome> RecordInboxAsync(string consumer, string messageId) =>
            WriteAsync((db, tx) => db.TryRecordInboxAsync(tx, consumer, messageId), commit: true);

        public Task<InboxOutcome> RecordInboxInRolledBackTransactionAsync(string consumer, string messageId) =>
            WriteAsync((db, tx) => db.TryRecordInboxAsync(tx, consumer, messageId), commit: false);

        private async Task<T> WriteAsync<T>(Func<DbConnection, DbTransaction, Task<Result<T, Error>>> write, bool commit)
        {
            await using var connection = postgres.Connect();
            if (commit)
                return (await connection.ExecuteInTransactionAsync(write)).GetValueOrThrow();

            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var outcome = (await write(connection, transaction)).GetValueOrThrow();
            await transaction.RollbackAsync();
            return outcome;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public sealed class PostgresFixture : IAsyncInitializer, IAsyncDisposable
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public NpgsqlConnection Connect() => new(_container.GetConnectionString());

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await using var connection = Connect();
        await connection.ExecuteAsync(DapperOutboxExtensions.CreateSchemaSql);
        await connection.ExecuteAsync("CREATE TABLE orders (id integer PRIMARY KEY)");
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
