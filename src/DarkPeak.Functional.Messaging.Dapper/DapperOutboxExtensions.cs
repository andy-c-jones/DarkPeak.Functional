using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Dapper;

/// <summary>PostgreSQL 13+ outbox and inbox setup and transactional writes.</summary>
public static class DapperOutboxExtensions
{
    /// <summary>
    /// Gets the initial schema. Run this SQL once in an application migration, before starting the dispatcher.
    /// Use the same PostgreSQL search path for the migration, business transactions and dispatcher.
    /// Sent entries can be purged; the application owns inbox retention and inspection of parked entries.
    /// </summary>
    public static string CreateSchemaSql => """
        CREATE TABLE darkpeak_outbox (
            sequence bigserial PRIMARY KEY,
            id text NOT NULL UNIQUE,
            destination text NOT NULL,
            type text,
            content_type text NOT NULL,
            body bytea NOT NULL,
            headers text NOT NULL,
            correlation_id text,
            ordering_key text,
            created_at timestamptz NOT NULL,
            attempts integer NOT NULL DEFAULT 0,
            due_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            leased_until timestamptz,
            lease_token uuid,
            dispatched_at timestamptz,
            parked_at timestamptz,
            last_error varchar(500)
        );
        CREATE INDEX darkpeak_outbox_pending ON darkpeak_outbox (sequence)
            WHERE dispatched_at IS NULL AND parked_at IS NULL;
        CREATE INDEX darkpeak_outbox_ordering ON darkpeak_outbox (ordering_key, sequence)
            WHERE dispatched_at IS NULL AND parked_at IS NULL AND ordering_key IS NOT NULL;
        CREATE INDEX darkpeak_outbox_sent ON darkpeak_outbox (dispatched_at)
            WHERE dispatched_at IS NOT NULL;
        CREATE TABLE darkpeak_inbox (
            consumer text NOT NULL,
            message_id text NOT NULL,
            recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (consumer, message_id)
        );
        """;

    /// <summary>Registers a singleton PostgreSQL dispatcher store. Apply <see cref="CreateSchemaSql"/> separately.</summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="connectionFactory">Creates a new PostgreSQL connection per operation. The store disposes it.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseDapperOutbox(this IMessagingBuilder builder, Func<DbConnection> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        builder.Services.AddSingleton<IOutboxStore>(sp =>
            new DapperOutboxStore(connectionFactory, sp.GetService<ILogger<DapperOutboxStore>>()));
        return builder;
    }

    /// <summary>
    /// Inserts a staged message using the caller's open transaction. Writers for one ordering key take a transaction
    /// lock before obtaining a sequence number, so an uncommitted head cannot be overtaken. Acquire multiple keys
    /// in a consistent order to avoid deadlocks.
    /// </summary>
    /// <param name="connection">The business connection.</param>
    /// <param name="transaction">The active transaction on that connection.</param>
    /// <param name="entry">The entry from <see cref="IOutbox.Stage{TMessage}"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>Success when inserted. The caller commits or rolls back.</returns>
    public static Task<Result<Unit, Error>> AddToOutboxAsync(this DbConnection connection, DbTransaction transaction,
        OutboxEntry entry, CancellationToken cancellationToken = default) =>
        WriteAsync(connection, transaction, """
            WITH key_lock AS MATERIALIZED (
                SELECT pg_advisory_xact_lock(hashtextextended(@OrderingKey, 0))
            )
            INSERT INTO darkpeak_outbox
                (id, destination, type, content_type, body, headers, correlation_id, ordering_key, created_at)
            SELECT @Id, @Destination, @Type, @ContentType, @Body, @Headers, @CorrelationId, @OrderingKey, @CreatedAt
            FROM key_lock
            """, new
        {
            entry.Id,
            entry.Destination,
            entry.Type,
            entry.ContentType,
            Body = entry.Body.ToArray(),
            Headers = JsonSerializer.Serialize(entry.Headers),
            entry.CorrelationId,
            entry.OrderingKey,
            CreatedAt = entry.CreatedAt.UtcDateTime,
        }, _ => Unit.Value, cancellationToken);

    /// <summary>
    /// Records a message id in the consumer's transaction. Only perform the consumer's effects for a
    /// <see cref="FirstDelivery"/> and commit the record and effects together.
    /// </summary>
    /// <param name="connection">The business connection.</param>
    /// <param name="transaction">The active transaction on that connection.</param>
    /// <param name="consumer">The consumer name.</param>
    /// <param name="messageId">The stable logical message id.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><see cref="FirstDelivery"/> or <see cref="Duplicate"/> on success.</returns>
    public static Task<Result<InboxOutcome, Error>> TryRecordInboxAsync(this DbConnection connection, DbTransaction transaction,
        string consumer, string messageId, CancellationToken cancellationToken = default) =>
        WriteAsync<InboxOutcome>(connection, transaction, """
            INSERT INTO darkpeak_inbox (consumer, message_id) VALUES (@consumer, @messageId)
            ON CONFLICT (consumer, message_id) DO NOTHING
            """, new { consumer, messageId }, count => count == 1 ? new FirstDelivery() : new Duplicate(), cancellationToken);

    private static async Task<Result<T, Error>> WriteAsync<T>(DbConnection connection, DbTransaction transaction,
        string sql, object parameters, Func<int, T> outcome, CancellationToken cancellationToken)
    {
        if (transaction is null || transaction.Connection != connection)
            return Result.Failure<T, Error>(new MessagingConfigurationError
            {
                Message = "An active transaction on the supplied connection is required.",
            });

        return await DapperOutboxStore.ExecuteAsync(async () =>
        {
            var count = await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction,
                cancellationToken: cancellationToken));
            return Result.Success<T, Error>(outcome(count));
        }, "write", null, cancellationToken);
    }
}
