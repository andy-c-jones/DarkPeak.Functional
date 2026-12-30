using System.Data.Common;
using System.Text.Json;
using DarkPeak.Functional.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.EntityFramework;

/// <summary>
/// Transactional EF Core dispatcher for PostgreSQL and SQLite. Configure the application's model with
/// <see cref="EntityFrameworkOutboxExtensions.AddMessagingOutbox"/> and apply its migration before use.
/// </summary>
/// <typeparam name="TContext">The context containing the messaging tables.</typeparam>
/// <param name="factory">Creates an independent context for every operation.</param>
/// <param name="logger">Optional logger for failed operations and lost leases.</param>
public sealed class EntityFrameworkOutboxStore<TContext>(IDbContextFactory<TContext> factory,
    ILogger<EntityFrameworkOutboxStore<TContext>>? logger = null) : IOutboxStore where TContext : DbContext
{
    /// <inheritdoc />
    public Task<Result<IReadOnlyList<OutboxClaim>, Error>> ClaimAsync(int max, TimeSpan lease, CancellationToken cancellationToken) =>
        WithContextAsync("claim", async context =>
        {
            // SQLite's default non-deferred transaction takes the write lock before reading.
            // PostgreSQL locks just the candidates; the anti-join still sees locked and delayed heads.
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var table = MessagingModel.Table<OutboxRow>(context);
            var postgres = MessagingModel.IsPostgres(context);
            var now = postgres ? "statement_timestamp()" : "strftime('%Y-%m-%d %H:%M:%f', 'now')";
            var rowLock = postgres ? "FOR UPDATE OF o SKIP LOCKED" : "";
            var sql = $$"""
                SELECT o.* FROM {{table}} AS o
                WHERE o.dispatched_at IS NULL AND o.parked_at IS NULL
                  AND o.due_at <= {{now}}
                  AND (o.leased_until IS NULL OR o.leased_until <= {{now}})
                  AND (o.ordering_key IS NULL OR NOT EXISTS (
                      SELECT 1 FROM {{table}} AS earlier
                      WHERE earlier.ordering_key = o.ordering_key AND earlier.sequence < o.sequence
                        AND earlier.dispatched_at IS NULL AND earlier.parked_at IS NULL
                  ))
                ORDER BY o.sequence LIMIT {0} {{rowLock}}
                """;
            var candidates = await context.Set<OutboxRow>().FromSqlRaw(sql, Math.Max(0, max))
                .AsTracking()
                .Select(row => new { Row = row, Now = DateTime.UtcNow })
                .ToListAsync(cancellationToken);

            var claims = candidates.OrderBy(item => item.Row.Sequence)
                .Select(item => item.Row.Claim(item.Now, lease)).ToArray();
            if (claims.Length > 0)
            {
                if (!context.ChangeTracker.AutoDetectChangesEnabled)
                    context.ChangeTracker.DetectChanges();
                if (await context.SaveChangesAsync(cancellationToken) < claims.Length)
                    throw new DbUpdateException("The context did not persist all outbox leases.");
            }
            await transaction.CommitAsync(cancellationToken);
            return Result.Success<IReadOnlyList<OutboxClaim>, Error>(claims);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<Unit, Error>> CompleteAsync(string id, Guid leaseToken, CancellationToken cancellationToken) =>
        SettleAsync("complete", id, leaseToken, update => update
            .SetProperty(row => row.DispatchedAt, row => DateTime.UtcNow), cancellationToken);

    /// <inheritdoc />
    public Task<Result<Unit, Error>> RescheduleAsync(string id, Guid leaseToken, TimeSpan delay, Error cause,
        CancellationToken cancellationToken) =>
        SettleAsync("reschedule", id, leaseToken, update => update
            .SetProperty(row => row.DueAt, row => DateTime.UtcNow.AddMilliseconds(delay.TotalMilliseconds))
            .SetProperty(row => row.Attempts, row => row.Attempts + 1)
            .SetProperty(row => row.LastError, Describe(cause)), cancellationToken);

    /// <inheritdoc />
    public Task<Result<Unit, Error>> ParkAsync(string id, Guid leaseToken, Error cause, CancellationToken cancellationToken) =>
        SettleAsync("park", id, leaseToken, update => update
            .SetProperty(row => row.ParkedAt, row => DateTime.UtcNow)
            .SetProperty(row => row.Attempts, row => row.Attempts + 1)
            .SetProperty(row => row.LastError, Describe(cause)), cancellationToken);

    /// <inheritdoc />
    public Task<Result<int, Error>> PurgeAsync(TimeSpan olderThan, CancellationToken cancellationToken) =>
        WithContextAsync("purge", async context =>
        {
            var removed = await context.Set<OutboxRow>()
                .Where(row => row.DispatchedAt <= DateTime.UtcNow.AddMilliseconds(-olderThan.TotalMilliseconds))
                .ExecuteDeleteAsync(cancellationToken);
            return Result.Success<int, Error>(removed);
        }, cancellationToken);

    private Task<Result<Unit, Error>> SettleAsync(string operation, string id, Guid leaseToken,
        Action<UpdateSettersBuilder<OutboxRow>> settle, CancellationToken cancellationToken) =>
        WithContextAsync(operation, async context =>
        {
            var live = context.Set<OutboxRow>().Where(row =>
                row.Id == id && row.LeaseToken == leaseToken && row.LeasedUntil > DateTime.UtcNow &&
                row.DispatchedAt == null && row.ParkedAt == null);
            var changed = await live.ExecuteUpdateAsync(update =>
            {
                settle(update);
                update.SetProperty(row => row.LeaseToken, (Guid?)null)
                    .SetProperty(row => row.LeasedUntil, (DateTime?)null);
            }, cancellationToken);
            if (changed == 1)
                return Result.Success<Unit, Error>(Unit.Value);

            if (logger is not null)
                StoreOperation.LeaseLost(logger, operation);
            return Result.Failure<Unit, Error>(OutboxStoreErrors.LeaseLost(id));
        }, cancellationToken);

    private Task<Result<T, Error>> WithContextAsync<T>(string operation, Func<TContext, Task<Result<T, Error>>> run,
        CancellationToken cancellationToken) =>
        StoreOperation.RunAsync(async () =>
        {
            await using var context = await factory.CreateDbContextAsync(cancellationToken);
            return MessagingModel.UnsupportedProvider(context) is { } unsupported
                ? Result.Failure<T, Error>(unsupported)
                : await run(context);
        }, operation, logger, cancellationToken);

    private static string Describe(Error cause)
    {
        var text = $"{cause.Cause().GetType().Name}: {cause.Message}".Replace('\0', ' ');
        return text.Length <= 500 ? text : text[..(char.IsHighSurrogate(text[499]) ? 499 : 500)];
    }
}

internal static partial class StoreOperation
{
    internal static async Task<Result<T, Error>> RunAsync<T>(Func<Task<Result<T, Error>>> run, string operation,
        ILogger? logger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await run();
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or DbUpdateException or InvalidOperationException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (logger is not null)
                OperationFailed(logger, operation, ex.GetType().Name);
            return Result.Failure<T, Error>(new EntityFrameworkError
            {
                Message = $"The messaging store could not perform the {operation} operation.",
                Code = ex is TimeoutException ? "TIMEOUT" : "DATABASE",
            });
        }
    }

    [LoggerMessage(551, LogLevel.Error, "EF messaging store {Operation} failed ({ErrorType}).")]
    private static partial void OperationFailed(ILogger logger, string operation, string errorType);

    [LoggerMessage(552, LogLevel.Warning, "EF outbox lease lost during {Operation}.")]
    internal static partial void LeaseLost(ILogger logger, string operation);
}
