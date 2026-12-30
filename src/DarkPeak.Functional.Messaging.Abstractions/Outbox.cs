using System.Collections.Frozen;

namespace DarkPeak.Functional.Messaging;

/// <summary>A message staged in the outbox, waiting to be sent.</summary>
public sealed record OutboxEntry
{
    /// <summary>Gets the logical message id. A re-send after a crash reuses it on purpose, so an inbox can deduplicate.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the queue or topic to send to.</summary>
    public required string Destination { get; init; }

    /// <summary>Gets the stable wire name of the message type.</summary>
    public string? Type { get; init; }

    /// <summary>Gets the content type of <see cref="Body"/>.</summary>
    public required string ContentType { get; init; }

    /// <summary>Gets the serialized message.</summary>
    public required ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>Gets the headers, including the trace context of the code that staged the message.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>Gets the correlation id.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets the ordering key; entries with the same key are dispatched in the order they were staged.</summary>
    public string? OrderingKey { get; init; }

    /// <summary>Gets when the entry was staged.</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>An outbox entry leased to a dispatcher, with how many sends have already failed.</summary>
/// <param name="Entry">The entry.</param>
/// <param name="Attempts">How many sends have failed so far.</param>
public sealed record OutboxClaim(OutboxEntry Entry, int Attempts);

/// <summary>
/// The store seam of the transactional outbox. Writing an entry joins the caller's transaction, so it is an extension method of each
/// store package; the dispatcher only needs the five operations below. A store guarantees that several dispatcher instances never claim
/// the same entry at once, that an entry whose lease expired can be claimed again, and that an entry with an
/// <see cref="OutboxEntry.OrderingKey"/> is claimed only when no earlier entry with the same key is still waiting to be sent (claimed, or
/// rescheduled for later). Entries are ordered by the sequence in which they were staged, not by timestamp.
/// </summary>
public interface IOutboxStore
{
    /// <summary>Atomically leases due, unclaimed entries.</summary>
    /// <param name="max">The most entries to lease.</param>
    /// <param name="lease">How long the lease lasts; an entry whose lease expired can be claimed again.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The claimed entries, oldest first.</returns>
    Task<Result<IReadOnlyList<OutboxClaim>, Error>> ClaimAsync(int max, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>Marks an entry as sent.</summary>
    /// <param name="id">The entry id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success once recorded.</returns>
    Task<Result<Unit, Error>> CompleteAsync(string id, CancellationToken cancellationToken);

    /// <summary>Releases an entry whose send failed and makes it due again after a delay, counting the failed attempt.</summary>
    /// <param name="id">The entry id.</param>
    /// <param name="delay">How long to wait before it is due again.</param>
    /// <param name="cause">Why the send failed; a store keeps its type name and a truncated message, never the metadata.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success once recorded.</returns>
    Task<Result<Unit, Error>> RescheduleAsync(string id, TimeSpan delay, Error cause, CancellationToken cancellationToken);

    /// <summary>Gives up on an entry; it stays in the store for inspection, and later entries with the same ordering key go ahead (a gap, like a dead letter).</summary>
    /// <param name="id">The entry id.</param>
    /// <param name="cause">Why the send failed for good.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success once recorded.</returns>
    Task<Result<Unit, Error>> ParkAsync(string id, Error cause, CancellationToken cancellationToken);

    /// <summary>Deletes sent entries older than a given age.</summary>
    /// <param name="olderThan">The age after which sent entries go.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many entries were deleted.</returns>
    Task<Result<int, Error>> PurgeAsync(TimeSpan olderThan, CancellationToken cancellationToken);
}

/// <summary>
/// Stages messages for the outbox. Staging is pure (serialize, route, capture the trace context); persisting the entry joins the caller's
/// transaction and therefore lives in the store packages.
/// </summary>
public interface IOutbox
{
    /// <summary>Builds the outbox entry for a message.</summary>
    /// <typeparam name="TMessage">The message type, mapped to a destination at registration.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message overrides.</param>
    /// <returns>The entry to write inside the business transaction, or why the message cannot be staged.</returns>
    Result<OutboxEntry, Error> Stage<TMessage>(TMessage message, PublishOptions? options = null);
}

/// <summary>The outcome of recording a message id in the inbox, inside the handler's own transaction.</summary>
public closed record InboxOutcome;

/// <summary>The message id was not seen before: handle it.</summary>
public sealed record FirstDelivery : InboxOutcome;

/// <summary>The message id was already recorded: the handler's effects already happened, so acknowledge without repeating them.</summary>
public sealed record Duplicate : InboxOutcome;
