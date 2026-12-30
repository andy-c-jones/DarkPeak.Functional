using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DarkPeak.Functional.EntityFramework.Tests;

public class DbContextCancellationShould
{
    private static TestDbContext CreateContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite("Data Source=:memory:")
            .AddInterceptors(interceptors)
            .Options);

    public sealed record EfCall(string Name, Func<TestDbContext, CancellationToken, Task> Run)
    {
        public override string ToString() => Name;
    }

    public static IEnumerable<Func<EfCall>> Calls()
    {
        yield return () => new("SaveChanges", (db, token) =>
        {
            db.Products.Add(new Product { Name = "Cancelled", Price = 1.00m });
            return db.SaveChangesResultAsync(token);
        });
        yield return () => new("Find", (db, token) => db.FindResultAsync<Product>([1], token));
        yield return () => new("ToList", (db, token) => db.Products.ToListResultAsync(token));
        yield return () => new("Count", (db, token) => db.Products.CountResultAsync(token));
        yield return () => new("Any", (db, token) => db.Products.AnyResultAsync(token));
        yield return () => new("FirstOrDefault", (db, token) => db.Products.FirstOrDefaultResultAsync(token));
        yield return () => new("SingleOrDefault", (db, token) => db.Products.SingleOrDefaultResultAsync(token));
        yield return () => new("First", (db, token) => db.Products.FirstResultAsync(token));
        yield return () => new("Single", (db, token) => db.Products.SingleResultAsync(token));
    }

    [Test]
    [MethodDataSource(nameof(Calls))]
    public async Task Propagate_cancellation_during_command_execution(EfCall call)
    {
        using var source = new CancellationTokenSource();
        await using var db = CreateContext(new CancelCommand(source));

        var exception = await Assert.That(() => call.Run(db, source.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(exception?.CancellationToken == source.Token).IsTrue();
    }

    [Test]
    public async Task Honour_pre_cancelled_tokens_even_for_a_tracked_entity_and_an_empty_save()
    {
        await using var db = CreateContext();
        db.Products.Attach(new Product { Id = 1, Name = "Widget" });
        var token = new CancellationToken(canceled: true);

        await Assert.That(() => db.FindResultAsync<Product>([1], token)).Throws<OperationCanceledException>();
        await Assert.That(() => db.SaveChangesResultAsync(token)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task Return_a_timeout_for_a_provider_cancellation_without_caller_cancellation()
    {
        await using var db = CreateContext(new CancelCommand());

        var result = await db.FindResultAsync<Product>(1);

        await Assert.That(result is Failure<Option<Product>, Error>(TimeoutError
        { Code: "TIMEOUT", Message: "Command cancelled" })).IsTrue();
    }

    [Test]
    public async Task Skip_the_operation_when_cancelled_before_begin()
    {
        await using var db = CreateContext();
        var ran = false;

        await Assert.That(() => db.ExecuteInTransactionAsync(_ =>
        {
            ran = true;
            return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
        }, new CancellationToken(canceled: true))).Throws<OperationCanceledException>();

        await Assert.That(ran).IsFalse();
        await Assert.That(db.Database.CurrentTransaction).IsNull();
    }

    [Test]
    public async Task Roll_back_once_before_rethrowing_the_delegates_cancellation()
    {
        var probe = new TransactionProbe();
        await using var db = CreateContext(probe);
        using var source = new CancellationTokenSource();
        var cancellation = new OperationCanceledException(source.Token);

        var exception = await Assert.That(() => db.ExecuteInTransactionAsync<int>(_ =>
        {
            source.Cancel();
            throw cancellation;
        }, source.Token)).Throws<OperationCanceledException>();

        await Assert.That(exception).IsSameReferenceAs(cancellation);
        await Assert.That(probe.Rollbacks).IsEquivalentTo([CancellationToken.None]);
        await Assert.That(probe.Commits).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Preserve_caller_cancellation_when_transaction_cleanup_fails(bool duringRollback)
    {
        var cleanupError = new InvalidOperationException("Cleanup failed");
        var probe = duringRollback
            ? new TransactionProbe { RollbackError = cleanupError }
            : new TransactionProbe { DisposeError = cleanupError };
        await using var db = CreateContext(probe);
        using var source = new CancellationTokenSource();

        var exception = await Assert.That(() => db.ExecuteInTransactionAsync<int>(async _ =>
        {
            await source.CancelAsync();
            throw new OperationCanceledException(source.Token);
        }, source.Token)).Throws<OperationCanceledException>();

        await Assert.That(exception?.CancellationToken == source.Token).IsTrue();
        await Assert.That(exception?.InnerException).IsSameReferenceAs(cleanupError);
        await Assert.That(probe.Rollbacks).IsEquivalentTo([CancellationToken.None]);
        await Assert.That(probe.Commits).IsEmpty();
    }

    [Test]
    public async Task Roll_back_a_successful_unit_operation_cancelled_before_commit()
    {
        var probe = new TransactionProbe();
        await using var db = CreateContext(probe);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE items (id INTEGER)");
        using var source = new CancellationTokenSource();

        await Assert.That(() => db.ExecuteInTransactionAsync(async context =>
        {
            await context.Database.ExecuteSqlRawAsync("INSERT INTO items VALUES (1)");
            await source.CancelAsync();
            return Result.Success<Unit, Error>(Unit.Value);
        }, source.Token)).Throws<OperationCanceledException>();

        await Assert.That(probe.Commits).IsEmpty();
        await Assert.That(probe.Rollbacks).IsEquivalentTo([CancellationToken.None]);
        await Assert.That(await db.Database.SqlQuery<int>($"SELECT id AS Value FROM items").AnyAsync()).IsFalse();
    }

    [Test]
    public async Task Finish_commit_without_the_callers_token()
    {
        var probe = new TransactionProbe();
        await using var db = CreateContext(probe);
        using var source = new CancellationTokenSource();

        var result = await db.ExecuteInTransactionAsync(_ => Task.FromResult(Result.Success<int, Error>(42)), source.Token);

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(42);
        await Assert.That(probe.Commits).IsEquivalentTo([CancellationToken.None]);
        await Assert.That(probe.Rollbacks).IsEmpty();
    }

    [Test]
    public async Task Preserve_a_returned_failure_even_if_the_token_was_cancelled()
    {
        var probe = new TransactionProbe();
        await using var db = CreateContext(probe);
        using var source = new CancellationTokenSource();
        var failure = Result.Failure<int, Error>(new ConflictError { Message = "Conflict" });

        var result = await db.ExecuteInTransactionAsync(_ =>
        {
            source.Cancel();
            return Task.FromResult(failure);
        }, source.Token);

        await Assert.That(result).IsEqualTo(failure);
        await Assert.That(probe.Rollbacks).IsEquivalentTo([CancellationToken.None]);
    }

    [Test]
    public async Task Map_a_failed_begin_without_running_the_operation_or_rolling_back_an_outer_transaction()
    {
        var probe = new TransactionProbe();
        await using var db = CreateContext(probe);
        await using var outer = await db.Database.BeginTransactionAsync();
        var ran = false;

        var result = await db.ExecuteInTransactionAsync(_ =>
        {
            ran = true;
            return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
        });

        await Assert.That(result is Failure<Unit, Error>(EntityFrameworkError { Code: "UNKNOWN" })).IsTrue();
        await Assert.That(ran).IsFalse();
        await Assert.That(db.Database.CurrentTransaction).IsSameReferenceAs(outer);
        await Assert.That(probe.Rollbacks).IsEmpty();
    }

    [Test]
    public async Task Map_a_provider_timeout_during_commit_and_roll_back()
    {
        var probe = new TransactionProbe { CommitError = new TimeoutException("Commit timed out") };
        await using var db = CreateContext(probe);

        var result = await db.ExecuteInTransactionAsync(_ => Task.FromResult(Result.Success<int, Error>(42)));

        await Assert.That(result is Failure<int, Error>(TimeoutError { Message: "Commit timed out" })).IsTrue();
        await Assert.That(probe.Rollbacks).IsEquivalentTo([CancellationToken.None]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Map_a_rollback_error_without_attempting_a_second_rollback(bool cancelBeforeReturningFailure)
    {
        var probe = new TransactionProbe { RollbackError = new InvalidOperationException("Rollback failed") };
        await using var db = CreateContext(probe);
        using var source = new CancellationTokenSource();

        var result = await db.ExecuteInTransactionAsync(_ =>
        {
            if (cancelBeforeReturningFailure)
                source.Cancel();
            return Task.FromResult(Result.Failure<int, Error>(new ConflictError { Message = "Conflict" }));
        }, source.Token);

        await Assert.That(result is Failure<int, Error>(EntityFrameworkError { Message: "Rollback failed" })).IsTrue();
        await Assert.That(probe.Rollbacks).Count().IsEqualTo(1);
    }

    private sealed class CancelCommand(CancellationTokenSource? source = null) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            source?.Cancel();
            throw new OperationCanceledException("Command cancelled", cancellationToken);
        }
    }

    private sealed class TransactionProbe : DbTransactionInterceptor
    {
        public List<CancellationToken> Commits { get; } = [];
        public List<CancellationToken> Rollbacks { get; } = [];
        public Exception? CommitError { get; init; }
        public Exception? RollbackError { get; init; }
        public Exception? DisposeError { get; init; }

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(DisposeError is null ? result : new ThrowOnDispose(result, DisposeError));

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Commits.Add(cancellationToken);
            if (CommitError is not null)
                throw CommitError;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Rollbacks.Add(cancellationToken);
            if (RollbackError is not null)
                throw RollbackError;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThrowOnDispose(DbTransaction inner, Exception error) : DbTransaction
    {
        protected override DbConnection? DbConnection => inner.Connection;
        public override System.Data.IsolationLevel IsolationLevel => inner.IsolationLevel;
        public override void Commit() => inner.Commit();
        public override void Rollback() => inner.Rollback();

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            throw error;
        }
    }
}
