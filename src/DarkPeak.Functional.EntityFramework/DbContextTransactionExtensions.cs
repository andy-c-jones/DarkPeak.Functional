using Microsoft.EntityFrameworkCore;

namespace DarkPeak.Functional.EntityFramework;

/// <summary>
/// Provides functional transaction support for <see cref="DbContext"/>, enabling
/// railway-oriented transactional workflows that automatically commit on success
/// and roll back on failure or exception.
/// </summary>
/// <remarks>
/// <para>
/// These methods manage the full transaction lifecycle using
/// <see cref="Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade.BeginTransactionAsync"/>.
/// If the delegate returns a <see cref="Failure{T, TError}"/>, the transaction is rolled back
/// and the failure is propagated. Caller cancellation throws <see cref="OperationCanceledException"/>
/// after attempting rollback. If cleanup fails during cancellation, the cancellation exception
/// carries the cleanup error as its inner exception. Other exceptions, including failures to
/// begin the transaction, are mapped to a typed <see cref="Error"/>.
/// </para>
/// <para>
/// <strong>Note:</strong> The delegate receives the same <see cref="DbContext"/> instance,
/// and <see cref="DbContext.SaveChangesAsync(CancellationToken)"/> must be called within the delegate for changes
/// to be persisted. The transaction wraps all calls to <c>SaveChangesAsync</c> made within
/// the delegate.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var result = await dbContext.ExecuteInTransactionAsync(async ctx =>
/// {
///     ctx.Orders.Add(new Order { CustomerId = 1, Total = 99.99m });
///     var saveOrder = await ctx.SaveChangesResultAsync();
///
///     return await saveOrder.BindAsync(async _ =>
///     {
///         ctx.AuditLogs.Add(new AuditLog { Action = "OrderCreated" });
///         return await ctx.SaveChangesResultAsync();
///     });
/// });
///
/// // result is Success: both saves committed
/// // result is Failure: both saves rolled back
/// </code>
/// </example>
public static class DbContextTransactionExtensions
{
    /// <summary>
    /// Executes the provided delegate within a database transaction, returning a
    /// <see cref="Result{T, TError}"/>. The transaction is committed if the delegate
    /// returns a success, and rolled back if it returns a failure or throws an exception.
    /// </summary>
    /// <typeparam name="T">The type of the success value.</typeparam>
    /// <param name="context">The <see cref="DbContext"/> to use.</param>
    /// <param name="operation">
    /// An asynchronous delegate that receives the <see cref="DbContext"/>
    /// and returns a <see cref="Result{T, TError}"/>.
    /// </param>
    /// <param name="cancellationToken">Checked before beginning the transaction and before committing.
    /// Pass it to the calls inside <paramref name="operation"/> too. Commit and rollback run without it.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the delegate's result on success
    /// (transaction committed), or a typed <see cref="Error"/> on failure (transaction rolled back).
    /// </returns>
    /// <remarks>
    /// <para>
    /// The caller is responsible for calling <see cref="DbContext.SaveChangesAsync(CancellationToken)"/> within
    /// the delegate. The transaction wraps all save operations made during the delegate's execution.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Create an order with line items in a single transaction
    /// var result = await dbContext.ExecuteInTransactionAsync(async ctx =>
    /// {
    ///     var order = new Order { CustomerId = 1 };
    ///     ctx.Orders.Add(order);
    ///     var saveOrder = await ctx.SaveChangesResultAsync();
    ///
    ///     return await saveOrder.BindAsync(async _ =>
    ///     {
    ///         ctx.OrderItems.Add(new OrderItem { OrderId = order.Id, ProductId = 5 });
    ///         var saveItems = await ctx.SaveChangesResultAsync();
    ///         return saveItems.Map(_ => order.Id);
    ///     });
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> ExecuteInTransactionAsync<T>(
        this DbContext context,
        Func<DbContext, Task<Result<T, Error>>> operation,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OperationCanceledException? cancellation = null;
        try
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var committed = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await operation(context);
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
        catch (Exception ex) when (!EfExceptionMapper.IsCallerCancellation(ex, cancellationToken))
        {
            return Result.Failure<T, Error>(EfExceptionMapper.Map(ex));
        }
    }

    /// <summary>
    /// Executes the provided delegate within a database transaction, returning a
    /// <see cref="Result{T, TError}"/> with <see cref="Unit"/> as the success type.
    /// Use this overload for operations that do not produce a meaningful return value.
    /// </summary>
    /// <param name="context">The <see cref="DbContext"/> to use.</param>
    /// <param name="operation">
    /// An asynchronous delegate that receives the <see cref="DbContext"/>
    /// and returns a <see cref="Result{T, TError}"/> with <see cref="Unit"/>.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing <see cref="Unit"/> on success
    /// (transaction committed), or a typed <see cref="Error"/> on failure (transaction rolled back).
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await dbContext.ExecuteInTransactionAsync(async ctx =>
    /// {
    ///     var items = await ctx.Set&lt;OrderItem&gt;()
    ///         .Where(i => i.OrderId == orderId)
    ///         .ToListAsync();
    ///     ctx.RemoveRange(items);
    ///
    ///     var order = await ctx.Set&lt;Order&gt;().FindAsync(orderId);
    ///     if (order is not null) ctx.Remove(order);
    ///
    ///     var save = await ctx.SaveChangesResultAsync();
    ///     return save.Map(_ => Unit.Value);
    /// });
    /// </code>
    /// </example>
    public static Task<Result<Unit, Error>> ExecuteInTransactionAsync(
        this DbContext context,
        Func<DbContext, Task<Result<Unit, Error>>> operation,
        CancellationToken cancellationToken = default)
    {
        return context.ExecuteInTransactionAsync<Unit>(operation, cancellationToken);
    }
}
