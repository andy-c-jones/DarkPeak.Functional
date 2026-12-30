using System.Data;
using System.Data.Common;

namespace DarkPeak.Functional.Dapper;

/// <summary>
/// Provides functional transaction support for <see cref="DbConnection"/>, enabling
/// railway-oriented transactional workflows that automatically commit on success
/// and roll back on failure or exception.
/// </summary>
/// <remarks>
/// <para>
/// These methods manage the full transaction lifecycle: opening the connection (if needed),
/// beginning a transaction, executing the provided delegate, and committing or rolling back
/// based on the result. If the delegate returns a <see cref="Failure{T, TError}"/>, the
/// transaction is rolled back and the failure is propagated. Exceptions, including failures
/// to open the connection or begin the transaction, are mapped to <see cref="DatabaseError"/>
/// except for caller cancellation, which propagates as <see cref="OperationCanceledException"/>.
/// Only a transaction successfully started here is rolled back. If cleanup fails during
/// cancellation, the cancellation exception carries the cleanup error as its inner exception.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var result = await connection.ExecuteInTransactionAsync(async (conn, tx) =>
/// {
///     var debit = await conn.ExecuteResultAsync(
///         "UPDATE accounts SET balance = balance - @Amount WHERE id = @Id",
///         new { Amount = 100m, Id = fromAccount }, tx);
///
///     return await debit.BindAsync(async _ =>
///         await conn.ExecuteResultAsync(
///             "UPDATE accounts SET balance = balance + @Amount WHERE id = @Id",
///             new { Amount = 100m, Id = toAccount }, tx));
/// });
///
/// // result is Success: both updates committed
/// // result is Failure: both updates rolled back
/// </code>
/// </example>
public static class DbConnectionTransactionExtensions
{
    /// <summary>
    /// Executes the provided delegate within a database transaction, returning a
    /// <see cref="Result{T, TError}"/>. The transaction is committed if the delegate
    /// returns a success, and rolled back if it returns a failure or throws an exception.
    /// </summary>
    /// <typeparam name="T">The type of the success value.</typeparam>
    /// <param name="connection">The database connection to use.</param>
    /// <param name="operation">
    /// An asynchronous delegate that receives the connection and transaction,
    /// and returns a <see cref="Result{T, TError}"/>.
    /// </param>
    /// <param name="isolationLevel">
    /// The isolation level for the transaction. Defaults to <see cref="IsolationLevel.ReadCommitted"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// A token to cancel opening the connection, beginning the transaction and the work before commit. Pass it to the
    /// calls inside <paramref name="operation"/> too.
    /// </param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the delegate's result on success
    /// (transaction committed), or a typed <see cref="Error"/> on failure (transaction rolled back).
    /// </returns>
    /// <remarks>
    /// <para>
    /// The connection is opened automatically if it is not already open. The caller retains
    /// ownership of the connection and is responsible for disposing it.
    /// </para>
    /// <para>
    /// Cancellation is not a database failure. If <paramref name="cancellationToken"/> is cancelled before the
    /// transaction begins, nothing runs and <see cref="OperationCanceledException"/> is thrown. If it is cancelled
    /// later, the transaction is rolled back and the <see cref="OperationCanceledException"/> is rethrown: that
    /// covers an <see cref="OperationCanceledException"/> thrown by <paramref name="operation"/> while the token is
    /// cancelled, and a token cancelled by the time <paramref name="operation"/> succeeds. The token is checked
    /// before the commit, not during it, so a commit that has started is never abandoned half way, and the
    /// rollback always runs to completion.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Transfer funds between accounts
    /// var result = await connection.ExecuteInTransactionAsync(async (conn, tx) =>
    /// {
    ///     var debit = await conn.ExecuteResultAsync(
    ///         "UPDATE accounts SET balance = balance - @Amount WHERE id = @From",
    ///         new { Amount = 50m, From = 1 }, tx);
    ///
    ///     return await debit.BindAsync(async _ =>
    ///         await conn.ExecuteResultAsync(
    ///             "UPDATE accounts SET balance = balance + @Amount WHERE id = @To",
    ///             new { Amount = 50m, To = 2 }, tx));
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> ExecuteInTransactionAsync<T>(
        this DbConnection connection,
        Func<DbConnection, DbTransaction, Task<Result<T, Error>>> operation,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OperationCanceledException? cancellation = null;
        try
        {
            if (connection.State != ConnectionState.Open)
                await connection.OpenAsync(cancellationToken);

            await using var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
            var committed = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await operation(connection, transaction);
                if (result.IsSuccess)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await transaction.CommitAsync(CancellationToken.None);
                    committed = true;
                }
                return result;
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                // Rollback or async disposal can replace the exception while unwinding.
                cancellation = ex;
                throw;
            }
            finally
            {
                if (!committed)
                    await transaction.RollbackAsync(CancellationToken.None);
            }
        }
        catch (Exception cleanup) when (cancellation is not null && !ReferenceEquals(cleanup, cancellation))
        {
            throw new OperationCanceledException(cancellation.Message, cleanup, cancellationToken);
        }
        catch (Exception ex) when (!DatabaseExceptionMapper.IsCallerCancellation(ex, cancellationToken))
        {
            return Result.Failure<T, Error>(DatabaseExceptionMapper.Map(ex));
        }
    }

    /// <summary>
    /// Executes the provided delegate within a database transaction, returning a
    /// <see cref="Result{T, TError}"/> with <see cref="Unit"/> as the success type.
    /// Use this overload for operations that do not produce a meaningful return value.
    /// </summary>
    /// <param name="connection">The database connection to use.</param>
    /// <param name="operation">
    /// An asynchronous delegate that receives the connection and transaction,
    /// and returns a <see cref="Result{T, TError}"/> with <see cref="Unit"/>.
    /// </param>
    /// <param name="isolationLevel">
    /// The isolation level for the transaction. Defaults to <see cref="IsolationLevel.ReadCommitted"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// A token to cancel the transaction, with the same behaviour as
    /// <see cref="ExecuteInTransactionAsync{T}(DbConnection, Func{DbConnection, DbTransaction, Task{Result{T, Error}}}, IsolationLevel, CancellationToken)"/>.
    /// </param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing <see cref="Unit"/> on success
    /// (transaction committed), or a typed <see cref="Error"/> on failure (transaction rolled back).
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await connection.ExecuteInTransactionAsync(async (conn, tx) =>
    /// {
    ///     await conn.ExecuteResultAsync(
    ///         "DELETE FROM order_items WHERE order_id = @Id", new { Id = 42 }, tx);
    ///
    ///     var delete = await conn.ExecuteResultAsync(
    ///         "DELETE FROM orders WHERE id = @Id", new { Id = 42 }, tx);
    ///
    ///     return delete.Map(_ => Unit.Value);
    /// });
    /// </code>
    /// </example>
    public static Task<Result<Unit, Error>> ExecuteInTransactionAsync(
        this DbConnection connection,
        Func<DbConnection, DbTransaction, Task<Result<Unit, Error>>> operation,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken cancellationToken = default)
    {
        return connection.ExecuteInTransactionAsync<Unit>(operation, isolationLevel, cancellationToken);
    }
}
