using System.Data;
using System.Data.Common;
using System.Text.Json;
using Dapper;
using DarkPeak.Functional.Dapper;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Dapper;

/// <summary>
/// PostgreSQL 13+ dispatcher store. Uses the database clock and row locks, not process-local ownership.
/// Apply <see cref="DapperOutboxExtensions.CreateSchemaSql"/> before use.
/// </summary>
/// <param name="connectionFactory">Creates a new PostgreSQL connection owned by each operation.</param>
/// <param name="logger">Optional logger for failed operations and lost leases.</param>
public sealed partial class DapperOutboxStore(Func<DbConnection> connectionFactory, ILogger<DapperOutboxStore>? logger = null)
    : IOutboxStore
{
    private const string ClaimSql = """
        WITH candidates AS (
            SELECT o.sequence
            FROM darkpeak_outbox AS o
            WHERE o.dispatched_at IS NULL AND o.parked_at IS NULL
              AND o.due_at <= statement_timestamp()
              AND (o.leased_until IS NULL OR o.leased_until <= statement_timestamp())
              AND (o.ordering_key IS NULL OR NOT EXISTS (
                  SELECT 1 FROM darkpeak_outbox AS earlier
                  WHERE earlier.ordering_key = o.ordering_key AND earlier.sequence < o.sequence
                    AND earlier.dispatched_at IS NULL AND earlier.parked_at IS NULL
              ))
            ORDER BY o.sequence
            LIMIT @max
            FOR UPDATE OF o SKIP LOCKED
        ), claimed AS (
            UPDATE darkpeak_outbox AS o
            SET leased_until = clock_timestamp() + @lease, lease_token = gen_random_uuid()
            FROM candidates AS c
            WHERE o.sequence = c.sequence
            RETURNING o.*
        )
        SELECT id, destination, type, content_type AS ContentType, body, headers,
               correlation_id AS CorrelationId, ordering_key AS OrderingKey, created_at AS CreatedAt,
               attempts, lease_token AS LeaseToken
        FROM claimed ORDER BY sequence
        """;

    private const string LiveLease = """
        WHERE id = @id AND lease_token = @leaseToken AND leased_until > clock_timestamp()
          AND dispatched_at IS NULL AND parked_at IS NULL
        """;

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<OutboxClaim>, Error>> ClaimAsync(int max, TimeSpan lease, CancellationToken cancellationToken) =>
        WithConnectionAsync("claim", async connection =>
        {
            var rows = await connection.QueryAsync<ClaimedRow>(new CommandDefinition(ClaimSql, new { max, lease },
                cancellationToken: cancellationToken));
            return Result.Success<IReadOnlyList<OutboxClaim>, Error>(rows.Select(row => row.ToClaim()).ToArray());
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<Unit, Error>> CompleteAsync(string id, Guid leaseToken, CancellationToken cancellationToken) =>
        SettleAsync("complete", id, leaseToken, """
            UPDATE darkpeak_outbox SET dispatched_at = clock_timestamp(), leased_until = NULL, lease_token = NULL
            """, cancellationToken);

    /// <inheritdoc />
    public Task<Result<Unit, Error>> RescheduleAsync(string id, Guid leaseToken, TimeSpan delay, Error cause,
        CancellationToken cancellationToken) =>
        SettleAsync("reschedule", id, leaseToken, """
            UPDATE darkpeak_outbox SET due_at = clock_timestamp() + @delay, attempts = attempts + 1,
                last_error = @description, leased_until = NULL, lease_token = NULL
            """, cancellationToken, Describe(cause), delay);

    /// <inheritdoc />
    public Task<Result<Unit, Error>> ParkAsync(string id, Guid leaseToken, Error cause, CancellationToken cancellationToken) =>
        SettleAsync("park", id, leaseToken, """
            UPDATE darkpeak_outbox SET parked_at = clock_timestamp(), attempts = attempts + 1,
                last_error = @description, leased_until = NULL, lease_token = NULL
            """, cancellationToken, Describe(cause));

    /// <inheritdoc />
    public Task<Result<int, Error>> PurgeAsync(TimeSpan olderThan, CancellationToken cancellationToken) =>
        WithConnectionAsync("purge", async connection =>
        {
            var removed = await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM darkpeak_outbox WHERE dispatched_at <= statement_timestamp() - @olderThan",
                new { olderThan }, cancellationToken: cancellationToken));
            return Result.Success<int, Error>(removed);
        }, cancellationToken);

    private Task<Result<Unit, Error>> SettleAsync(string operation, string id, Guid leaseToken, string update,
        CancellationToken cancellationToken, string? description = null, TimeSpan delay = default) =>
        WithConnectionAsync(operation, async connection =>
        {
            var changed = await connection.ExecuteAsync(new CommandDefinition(update + " " + LiveLease,
                new { id, leaseToken, delay, description },
                cancellationToken: cancellationToken));
            if (changed == 1)
                return Result.Success<Unit, Error>(Unit.Value);

            if (logger is not null)
                LeaseLost(logger, operation);
            return Result.Failure<Unit, Error>(OutboxStoreErrors.LeaseLost(id));
        }, cancellationToken);

    private Task<Result<T, Error>> WithConnectionAsync<T>(string operation, Func<DbConnection, Task<Result<T, Error>>> run,
        CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            await using var connection = connectionFactory();
            if (connection.State != ConnectionState.Open)
                await connection.OpenAsync(cancellationToken);
            return await run(connection);
        }, operation, logger, cancellationToken);

    internal static async Task<Result<T, Error>> ExecuteAsync<T>(Func<Task<Result<T, Error>>> run, string operation,
        ILogger? log, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await run();
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or InvalidOperationException or DataException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (log is not null)
                OperationFailed(log, operation, ex.GetType().Name);
            return Result.Failure<T, Error>(new DatabaseError
            {
                Message = $"The messaging store could not perform the {operation} operation.",
                Code = ex is TimeoutException ? "TIMEOUT" : "DATABASE",
                SqlState = (ex as DbException)?.SqlState,
                ErrorNumber = (ex as DbException)?.ErrorCode,
            });
        }
    }

    private static string Describe(Error cause)
    {
        var text = $"{cause.Cause().GetType().Name}: {cause.Message}".Replace('\0', ' ');
        return text.Length <= 500 ? text : text[..(char.IsHighSurrogate(text[499]) ? 499 : 500)];
    }

    [LoggerMessage(501, LogLevel.Error, "PostgreSQL messaging store {Operation} failed ({ErrorType}).")]
    private static partial void OperationFailed(ILogger logger, string operation, string errorType);

    [LoggerMessage(502, LogLevel.Warning, "PostgreSQL outbox lease lost during {Operation}.")]
    private static partial void LeaseLost(ILogger logger, string operation);

    private sealed record ClaimedRow(string Id, string Destination, string? Type, string ContentType, byte[] Body,
        string Headers, string? CorrelationId, string? OrderingKey, DateTime CreatedAt, int Attempts, Guid LeaseToken)
    {
        public OutboxClaim ToClaim() => new(new OutboxEntry
        {
            Id = Id,
            Destination = Destination,
            Type = Type,
            ContentType = ContentType,
            Body = Body,
            Headers = JsonSerializer.Deserialize<Dictionary<string, string>>(Headers)
                ?? throw new JsonException("Missing outbox headers."),
            CorrelationId = CorrelationId,
            OrderingKey = OrderingKey,
            CreatedAt = CreatedAt,
        }, Attempts, LeaseToken);
    }
}
