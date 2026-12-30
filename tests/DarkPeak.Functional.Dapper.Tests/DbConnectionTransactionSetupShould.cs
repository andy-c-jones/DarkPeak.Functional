using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace DarkPeak.Functional.Dapper.Tests;

public class DbConnectionTransactionSetupShould
{
    [Test]
    public async Task Preserve_database_details_when_open_fails_and_leave_the_connection_reusable()
    {
        await using var connection = new TestConnection { OpenError = new OpenException() };
        var ran = false;

        var result = await connection.ExecuteInTransactionAsync((_, _) =>
        {
            ran = true;
            return Task.FromResult(Result.Success<int, Error>(42));
        });

        await Assert.That(result is Failure<int, Error>(DatabaseError
        { Code: "DATABASE", Message: "Cannot open", SqlState: "08001", ErrorNumber: 123 })).IsTrue();
        await Assert.That(ran).IsFalse();
        await Assert.That(connection.BeginAttempts).IsEqualTo(0);
        await Assert.That(connection.State).IsEqualTo(ConnectionState.Closed);

        connection.OpenError = null;
        var retry = await connection.ExecuteInTransactionAsync((db, tx) =>
            db.ExecuteScalarResultAsync<long>("SELECT 42", transaction: tx));
        await Assert.That(retry.GetValueOrThrow()).IsEqualTo(42L);
        await Assert.That(connection.State).IsEqualTo(ConnectionState.Open);
    }

    [Test]
    public async Task Map_a_begin_timeout_for_unit_and_leave_the_auto_opened_connection_open()
    {
        await using var connection = new TestConnection { BeginError = new TimeoutException("Begin timed out") };
        var ran = false;

        var result = await connection.ExecuteInTransactionAsync((_, _) =>
        {
            ran = true;
            return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
        });

        await Assert.That(result is Failure<Unit, Error>(DatabaseError
        { Code: "TIMEOUT", Message: "Begin timed out" })).IsTrue();
        await Assert.That(ran).IsFalse();
        await Assert.That(connection.BeginAttempts).IsEqualTo(1);
        await Assert.That(connection.State).IsEqualTo(ConnectionState.Open);
    }

    [Test]
    public async Task Map_an_unrequested_cancellation_during_begin_without_touching_an_existing_transaction()
    {
        await using var connection = new TestConnection();
        await connection.OpenAsync();
        await using var outer = await connection.BeginTransactionAsync();
        connection.BeginError = new OperationCanceledException("Provider cancelled");

        var result = await connection.ExecuteInTransactionAsync<int>((_, _) =>
            throw new InvalidOperationException("Should not run"));

        await Assert.That(result is Failure<int, Error>(DatabaseError
        { Code: "DATABASE", Message: "Provider cancelled" })).IsTrue();
        await outer.CommitAsync();
        await Assert.That(connection.State).IsEqualTo(ConnectionState.Open);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Propagate_caller_cancellation_during_setup(bool duringOpen)
    {
        using var source = new CancellationTokenSource();
        await using var connection = new TestConnection { CancelDuringSetup = source };
        if (!duringOpen)
            connection.Open();

        var exception = await Assert.That(() => connection.ExecuteInTransactionAsync<Unit>((_, _) =>
            throw new InvalidOperationException("Should not run"), cancellationToken: source.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(exception?.CancellationToken == source.Token).IsTrue();
        await Assert.That(connection.State).IsEqualTo(duringOpen ? ConnectionState.Closed : ConnectionState.Open);
        await Assert.That(connection.BeginAttempts).IsEqualTo(duringOpen ? 0 : 1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Preserve_caller_cancellation_when_transaction_cleanup_fails(bool duringRollback)
    {
        var cleanupError = new InvalidOperationException("Cleanup failed");
        var probe = new CleanupProbe(cleanupError, duringRollback);
        await using var connection = new TestConnection { TransactionProbe = probe };
        using var source = new CancellationTokenSource();

        var exception = await Assert.That(() => connection.ExecuteInTransactionAsync((_, _) =>
        {
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        }, cancellationToken: source.Token)).Throws<OperationCanceledException>();

        await Assert.That(exception?.CancellationToken == source.Token).IsTrue();
        await Assert.That(exception?.InnerException).IsSameReferenceAs(cleanupError);
        await Assert.That(probe.Rollbacks).IsEquivalentTo([CancellationToken.None]);
        await Assert.That(probe.Disposals).IsEqualTo(1);
    }

    [Test]
    public async Task Map_rollback_failure_after_a_non_caller_cancellation()
    {
        var probe = new CleanupProbe(new TimeoutException("Rollback timed out"), duringRollback: true);
        await using var connection = new TestConnection { TransactionProbe = probe };

        var result = await connection.ExecuteInTransactionAsync<int>((_, _) =>
            throw new OperationCanceledException("Provider cancelled"));

        await Assert.That(result is Failure<int, Error>(DatabaseError
        { Code: "TIMEOUT", Message: "Rollback timed out" })).IsTrue();
        await Assert.That(probe.Rollbacks).IsEquivalentTo([CancellationToken.None]);
        await Assert.That(probe.Disposals).IsEqualTo(1);
    }

    [Test]
    public async Task Map_a_connection_error_when_dapper_opens_for_a_command()
    {
        await using var connection = new TestConnection { OpenError = new OpenException() };

        var result = await connection.ExecuteScalarResultAsync<long>("SELECT 42");

        await Assert.That(result is Failure<long, Error>(DatabaseError
        { Code: "DATABASE", SqlState: "08001", ErrorNumber: 123 })).IsTrue();
    }

    private sealed class OpenException() : DbException("Cannot open", 123)
    {
        public override string SqlState => "08001";
    }

    private sealed class CleanupProbe(Exception error, bool duringRollback) : DbTransaction
    {
        public List<CancellationToken> Rollbacks { get; } = [];
        public int Disposals { get; private set; }
        protected override DbConnection? DbConnection => null;
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        public override void Commit() => throw new NotSupportedException();
        public override void Rollback() => throw new NotSupportedException();

        public override Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            Rollbacks.Add(cancellationToken);
            return duringRollback ? Task.FromException(error) : Task.CompletedTask;
        }

        public override ValueTask DisposeAsync()
        {
            Disposals++;
            return duringRollback ? ValueTask.CompletedTask : ValueTask.FromException(error);
        }
    }

    private sealed class TestConnection() : SqliteConnection("Data Source=:memory:")
    {
        public DbTransaction? TransactionProbe { get; init; }
        public Exception? OpenError { get; set; }
        public Exception? BeginError { get; set; }
        public CancellationTokenSource? CancelDuringSetup { get; init; }
        public int BeginAttempts { get; private set; }

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            CancelDuringSetup?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return OpenError is null ? base.OpenAsync(cancellationToken) : Task.FromException(OpenError);
        }

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel,
            CancellationToken cancellationToken)
        {
            BeginAttempts++;
            CancelDuringSetup?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (TransactionProbe is not null)
                return ValueTask.FromResult(TransactionProbe);
            return BeginError is null
                ? base.BeginDbTransactionAsync(isolationLevel, cancellationToken)
                : ValueTask.FromException<DbTransaction>(BeginError);
        }
    }
}
