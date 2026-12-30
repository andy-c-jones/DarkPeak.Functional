using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.EntityFramework;

/// <summary>EF Core outbox and inbox registration and transactional writes for PostgreSQL and SQLite.</summary>
public static class EntityFrameworkOutboxExtensions
{
    /// <summary>
    /// Maps the darkpeak_outbox and darkpeak_inbox tables. Call in the application context's OnModelCreating,
    /// then generate and apply an EF Core migration before starting the dispatcher. The application owns
    /// inbox retention and inspection of parked entries.
    /// </summary>
    /// <param name="modelBuilder">The application model builder.</param>
    /// <returns>The model builder.</returns>
    public static ModelBuilder AddMessagingOutbox(this ModelBuilder modelBuilder)
    {
        var outbox = modelBuilder.Entity<OutboxRow>();
        outbox.ToTable("darkpeak_outbox");
        outbox.HasKey(row => row.Sequence);
        outbox.Property(row => row.Sequence).HasColumnName("sequence").ValueGeneratedOnAdd();
        outbox.Property(row => row.Id).HasColumnName("id");
        outbox.Property(row => row.Destination).HasColumnName("destination");
        outbox.Property(row => row.Type).HasColumnName("type");
        outbox.Property(row => row.ContentType).HasColumnName("content_type");
        outbox.Property(row => row.Body).HasColumnName("body");
        outbox.Property(row => row.Headers).HasColumnName("headers");
        outbox.Property(row => row.CorrelationId).HasColumnName("correlation_id");
        outbox.Property(row => row.OrderingKey).HasColumnName("ordering_key");
        outbox.Property(row => row.CreatedAt).HasColumnName("created_at");
        outbox.Property(row => row.Attempts).HasColumnName("attempts").HasDefaultValue(0);
        outbox.Property(row => row.DueAt).HasColumnName("due_at").HasDefaultValueSql("CURRENT_TIMESTAMP");
        outbox.Property(row => row.LeasedUntil).HasColumnName("leased_until");
        outbox.Property(row => row.LeaseToken).HasColumnName("lease_token");
        outbox.Property(row => row.DispatchedAt).HasColumnName("dispatched_at");
        outbox.Property(row => row.ParkedAt).HasColumnName("parked_at");
        outbox.Property(row => row.LastError).HasColumnName("last_error").HasMaxLength(500);
        outbox.HasIndex(row => row.Id).IsUnique();
        outbox.HasIndex(row => row.Sequence).HasFilter("dispatched_at IS NULL AND parked_at IS NULL");
        outbox.HasIndex(row => new { row.OrderingKey, row.Sequence })
            .HasFilter("dispatched_at IS NULL AND parked_at IS NULL AND ordering_key IS NOT NULL");
        outbox.HasIndex(row => row.DispatchedAt).HasFilter("dispatched_at IS NOT NULL");

        var inbox = modelBuilder.Entity<InboxRow>();
        inbox.ToTable("darkpeak_inbox");
        inbox.HasKey(row => new { row.Consumer, row.MessageId });
        inbox.Property(row => row.Consumer).HasColumnName("consumer");
        inbox.Property(row => row.MessageId).HasColumnName("message_id");
        inbox.Property(row => row.RecordedAt).HasColumnName("recorded_at").HasDefaultValueSql("CURRENT_TIMESTAMP");
        return modelBuilder;
    }

    /// <summary>
    /// Registers a singleton dispatcher store that uses an <see cref="IDbContextFactory{TContext}"/> to create
    /// one context per operation. Register the factory with AddDbContextFactory and map <see cref="AddMessagingOutbox"/>.
    /// </summary>
    /// <typeparam name="TContext">The application context containing the messaging tables.</typeparam>
    /// <param name="builder">The messaging builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseEntityFrameworkOutbox<TContext>(this IMessagingBuilder builder)
        where TContext : DbContext
    {
        builder.Services.AddSingleton<IOutboxStore, EntityFrameworkOutboxStore<TContext>>();
        return builder;
    }

    /// <summary>
    /// Adds an entry to the change tracker in an active application transaction. Call SaveChangesAsync to persist it
    /// with the business changes. PostgreSQL writers lock the ordering key until commit, so acquire multiple keys
    /// in a consistent order to avoid deadlocks.
    /// </summary>
    /// <param name="context">The transactional application context.</param>
    /// <param name="entry">The entry from <see cref="IOutbox.Stage{TMessage}"/>.</param>
    /// <param name="cancellationToken">Cancels staging.</param>
    /// <returns>Success once tracked, before SaveChangesAsync.</returns>
    public static Task<Result<Unit, Error>> AddToOutboxAsync(this DbContext context, OutboxEntry entry,
        CancellationToken cancellationToken = default) =>
        WriteAsync(context, async () =>
        {
            if (entry.OrderingKey is { } key && MessagingModel.IsPostgres(context))
                await context.Database.ExecuteSqlAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);

            await context.Set<OutboxRow>().AddAsync(OutboxRow.FromEntry(entry), cancellationToken);
            return Unit.Value;
        }, cancellationToken);

    /// <summary>
    /// Records the message id immediately in the active application transaction, without saving other tracked changes.
    /// Only perform the handler's effects for a <see cref="FirstDelivery"/> and commit the effects and record together.
    /// </summary>
    /// <param name="context">The transactional application context.</param>
    /// <param name="consumer">The consumer name.</param>
    /// <param name="messageId">The stable logical message id.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><see cref="FirstDelivery"/> or <see cref="Duplicate"/> on success.</returns>
    public static Task<Result<InboxOutcome, Error>> TryRecordInboxAsync(this DbContext context, string consumer,
        string messageId, CancellationToken cancellationToken = default) =>
        WriteAsync<InboxOutcome>(context, async () =>
        {
            var sql = $$"""
                INSERT INTO {{MessagingModel.Table<InboxRow>(context)}} (consumer, message_id) VALUES ({0}, {1})
                ON CONFLICT (consumer, message_id) DO NOTHING
                """;
            var inserted = await context.Database.ExecuteSqlRawAsync(sql, [consumer, messageId], cancellationToken);
            return inserted == 1 ? new FirstDelivery() : new Duplicate();
        }, cancellationToken);

    private static async Task<Result<T, Error>> WriteAsync<T>(DbContext context, Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (MessagingModel.UnsupportedProvider(context) is { } unsupported)
            return Result.Failure<T, Error>(unsupported);
        if (context.Database.CurrentTransaction is null)
            return Result.Failure<T, Error>(new MessagingConfigurationError
            {
                Message = "An active transaction on the supplied context is required.",
            });

        return await StoreOperation.RunAsync(async () => Result.Success<T, Error>(await action()),
            "write", null, cancellationToken);
    }
}
