using System.Data;
using System.Data.Common;
using DarkPeak.Functional.Dapper;
using Microsoft.Data.Sqlite;

namespace DarkPeak.Functional.Dapper.Tests;

// Runs on in-memory SQLite, so it needs no Docker. Each test owns its own database.
public class DbConnectionCancellationShould
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    public sealed record DapperCall(string Name, Func<DbConnection, CancellationToken, Task<bool>> Run)
    {
        public override string ToString() => Name;
    }

    public static IEnumerable<Func<DapperCall>> Calls()
    {
        yield return () => new("QueryResultAsync", async (connection, token) =>
            (await connection.QueryResultAsync<long>(
                "SELECT balance FROM accounts", cancellationToken: token)).IsSuccess);
        yield return () => new("QuerySingleResultAsync", async (connection, token) =>
            (await connection.QuerySingleResultAsync<long>(
                "SELECT balance FROM accounts WHERE id = 1", cancellationToken: token)).IsSuccess);
        yield return () => new("QuerySingleOrDefaultResultAsync", async (connection, token) =>
            (await connection.QuerySingleOrDefaultResultAsync<long>(
                "SELECT balance FROM accounts WHERE id = 1", cancellationToken: token)).IsSuccess);
        yield return () => new("QueryFirstResultAsync", async (connection, token) =>
            (await connection.QueryFirstResultAsync<long>(
                "SELECT balance FROM accounts ORDER BY id", cancellationToken: token)).IsSuccess);
        yield return () => new("QueryFirstOrDefaultResultAsync", async (connection, token) =>
            (await connection.QueryFirstOrDefaultResultAsync<long>(
                "SELECT balance FROM accounts ORDER BY id", cancellationToken: token)).IsSuccess);
        yield return () => new("ExecuteResultAsync", async (connection, token) =>
            (await connection.ExecuteResultAsync(
                "UPDATE accounts SET balance = balance WHERE id = 1", cancellationToken: token)).IsSuccess);
        yield return () => new("ExecuteScalarResultAsync", async (connection, token) =>
            (await connection.ExecuteScalarResultAsync<long>(
                "SELECT COUNT(*) FROM accounts", cancellationToken: token)).IsSuccess);
    }

    [Test]
    [MethodDataSource(nameof(Calls))]
    public async Task Throw_when_the_token_is_already_cancelled(DapperCall call)
    {
        await using var connection = await OpenAsync();

        await Assert.That(() => call.Run(connection, Cancelled)).Throws<OperationCanceledException>();
    }

    [Test]
    [MethodDataSource(nameof(Calls))]
    public async Task Succeed_with_a_token_that_is_not_cancelled(DapperCall call)
    {
        await using var connection = await OpenAsync();
        using var cts = new CancellationTokenSource();

        await Assert.That(await call.Run(connection, cts.Token)).IsTrue();
    }

    [Test]
    public async Task Return_a_database_error_for_a_failing_query_when_the_token_is_not_cancelled()
    {
        await using var connection = await OpenAsync();
        using var cts = new CancellationTokenSource();

        var result = await connection.QueryResultAsync<long>("SELECT * FROM missing", cancellationToken: cts.Token);

        await Assert.That(result.IsFailure).IsTrue();
        await Assert.That(result.Match(_ => null!, error => error)).IsTypeOf<DatabaseError>();
    }

    [Test]
    public async Task Roll_back_and_throw_when_cancelled_inside_a_transaction()
    {
        await using var connection = await OpenAsync();
        using var cts = new CancellationTokenSource();

        await Assert.That(() => connection.ExecuteInTransactionAsync(async (conn, transaction) =>
        {
            var debit = await conn.ExecuteResultAsync(
                "UPDATE accounts SET balance = balance - 25 WHERE id = 1",
                transaction: transaction,
                cancellationToken: cts.Token);

            await cts.CancelAsync();

            return await debit.BindAsync(_ => conn.ExecuteResultAsync(
                "UPDATE accounts SET balance = balance + 25 WHERE id = 2",
                transaction: transaction,
                cancellationToken: cts.Token));
        }, cancellationToken: cts.Token)).Throws<OperationCanceledException>();

        await Assert.That(await BalancesAsync(connection)).IsEquivalentTo([100L, 50L]);
    }

    [Test]
    public async Task Roll_back_and_throw_when_cancelled_before_the_commit()
    {
        await using var connection = await OpenAsync();
        using var cts = new CancellationTokenSource();

        await Assert.That(() => connection.ExecuteInTransactionAsync(async (conn, transaction) =>
        {
            var debit = await conn.ExecuteResultAsync(
                "UPDATE accounts SET balance = 0 WHERE id = 1", transaction: transaction);

            await cts.CancelAsync();
            return debit;
        }, cancellationToken: cts.Token)).Throws<OperationCanceledException>();

        await Assert.That(await BalancesAsync(connection)).IsEquivalentTo([100L, 50L]);
    }

    [Test]
    public async Task Not_open_the_connection_or_run_the_operation_when_the_token_is_already_cancelled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var ran = false;

        await Assert.That(() => connection.ExecuteInTransactionAsync((_, _) =>
        {
            ran = true;
            return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
        }, cancellationToken: Cancelled)).Throws<OperationCanceledException>();

        await Assert.That(connection.State).IsEqualTo(ConnectionState.Closed);
        await Assert.That(ran).IsFalse();
    }

    [Test]
    public async Task Roll_back_and_return_a_failure_for_a_cancellation_the_caller_did_not_request()
    {
        await using var connection = await OpenAsync();
        using var cts = new CancellationTokenSource();

        var result = await connection.ExecuteInTransactionAsync<int>(async (conn, transaction) =>
        {
            await conn.ExecuteResultAsync("UPDATE accounts SET balance = 0 WHERE id = 1", transaction: transaction);
            throw new OperationCanceledException();
        }, cancellationToken: cts.Token);

        await Assert.That(result.Match(_ => null!, error => error)).IsTypeOf<DatabaseError>();
        await Assert.That(await BalancesAsync(connection)).IsEquivalentTo([100L, 50L]);
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        (await connection.ExecuteResultAsync("""
            CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL);
            INSERT INTO accounts (id, balance) VALUES (1, 100), (2, 50);
            """)).GetValueOrThrow();
        return connection;
    }

    private static async Task<long[]> BalancesAsync(DbConnection connection) =>
        [.. (await connection.QueryResultAsync<long>("SELECT balance FROM accounts ORDER BY id")).GetValueOrThrow()];
}
