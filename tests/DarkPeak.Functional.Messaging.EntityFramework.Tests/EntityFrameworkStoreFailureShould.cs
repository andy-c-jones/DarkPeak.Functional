using System.Data.Common;
using DarkPeak.Functional.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.EntityFramework.Tests;

public sealed class EntityFrameworkStoreFailureShould
{
    [Test]
    public async Task Translate_postgres_settlements_and_report_timeouts_without_database_or_message_details()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<OrdersContext>(options => options.UseNpgsql().AddInterceptors(new TimeoutInterceptor()));
        await using var provider = services.BuildServiceProvider();
        var logger = new TestLogger();
        var store = new EntityFrameworkOutboxStore<OrdersContext>(
            provider.GetRequiredService<IDbContextFactory<OrdersContext>>(), logger);

        var result = await store.RescheduleAsync("private id", Guid.NewGuid(), TimeSpan.FromMilliseconds(1500),
            new PublishError { Message = "private reason" }, CancellationToken.None);
        var purge = await store.PurgeAsync(TimeSpan.FromDays(1), CancellationToken.None);

        await Assert.That(result is Failure<Unit, Error>(EntityFrameworkError { Code: "TIMEOUT" })).IsTrue();
        await Assert.That(purge is Failure<int, Error>(EntityFrameworkError { Code: "TIMEOUT" })).IsTrue();
        await Assert.That(logger.Events).IsEquivalentTo([
            (551, "EF messaging store reschedule failed (TimeoutException)."),
            (551, "EF messaging store purge failed (TimeoutException)."),
        ]);
    }

    // Let Npgsql translate each real query, but never open a socket or execute the command.
    private sealed class TimeoutInterceptor : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new TimeoutException("private database detail");
    }

    private sealed class TestLogger : ILogger<EntityFrameworkOutboxStore<OrdersContext>>
    {
        public List<(int, string)> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Events.Add((eventId.Id, formatter(state, exception) + exception));
    }
}
