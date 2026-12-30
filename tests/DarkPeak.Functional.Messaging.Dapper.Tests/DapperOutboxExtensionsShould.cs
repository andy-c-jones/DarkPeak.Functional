using Dapper;
using DarkPeak.Functional.Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Dapper.Tests;

public sealed class DapperOutboxExtensionsShould
{
    [Test]
    public async Task Record_inbox_once_per_consumer_inside_the_callers_transaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
            CREATE TABLE darkpeak_inbox (consumer TEXT, message_id TEXT, PRIMARY KEY (consumer, message_id))
            """);

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var first = await connection.TryRecordInboxAsync(transaction, "one", "m");
            var duplicate = await connection.TryRecordInboxAsync(transaction, "one", "m");
            var other = await connection.TryRecordInboxAsync(transaction, "two", "m");
            await Assert.That(first.GetValueOrThrow()).IsTypeOf<FirstDelivery>();
            await Assert.That(duplicate.GetValueOrThrow()).IsTypeOf<Duplicate>();
            await Assert.That(other.GetValueOrThrow()).IsTypeOf<FirstDelivery>();
            await transaction.RollbackAsync();
        }

        await Assert.That(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM darkpeak_inbox")).IsEqualTo(0);
    }

    [Test]
    public async Task Reject_a_transaction_from_another_connection_before_writing()
    {
        await using var first = new SqliteConnection("Data Source=:memory:");
        await using var second = new SqliteConnection("Data Source=:memory:");
        await first.OpenAsync();
        await using var transaction = await first.BeginTransactionAsync();
        var result = await second.TryRecordInboxAsync(transaction, "consumer", "m");
        await Assert.That(result is Failure<InboxOutcome, Error>(MessagingConfigurationError)).IsTrue();
    }

    [Test]
    public async Task Register_a_dispatcher_that_reports_database_failure_without_logging_details()
    {
        var logger = new TestLogger();
        var builder = new Builder();
        builder.Services.AddSingleton<ILogger<DapperOutboxStore>>(logger);
        builder.UseDapperOutbox(() => throw new InvalidOperationException("sensitive detail"));
        await using var services = builder.Services.BuildServiceProvider();
        var store = services.GetRequiredService<IOutboxStore>();

        var result = await store.ClaimAsync(10, TimeSpan.FromSeconds(10), CancellationToken.None);
        await Assert.That(result is Failure<IReadOnlyList<OutboxClaim>, Error>(DatabaseError)).IsTrue();
        await Assert.That(logger.Events.Single()).IsEqualTo((501, "PostgreSQL messaging store claim failed (InvalidOperationException)."));
        await Assert.That(result.ToString()).DoesNotContain("sensitive detail");
    }

    private sealed class Builder : IMessagingBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
    }

    private sealed class TestLogger : ILogger<DapperOutboxStore>
    {
        public List<(int, string)> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Events.Add((eventId.Id, formatter(state, exception) + exception));
    }
}
