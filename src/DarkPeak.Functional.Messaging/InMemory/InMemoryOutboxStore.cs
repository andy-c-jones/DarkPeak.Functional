namespace DarkPeak.Functional.Messaging.InMemory;

/// <summary>
/// An in-process outbox and inbox store for tests and for applications that have no database yet. It follows the same rules as the database
/// stores and passes the same contract suite: leases that expire, retries with a delay, parking, and one entry per ordering key at a time in
/// the order the entries were staged. There is no transaction: <see cref="Add"/> is visible at once.
/// </summary>
/// <param name="time">The clock used for leases and delays; the system clock by default.</param>
public sealed class InMemoryOutboxStore(TimeProvider? time = null) : IOutboxStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly List<Slot> _slots = [];
    private readonly HashSet<(string Consumer, string MessageId)> _inbox = [];
    private long _sequence;

    private sealed class Slot(OutboxEntry entry, long sequence, DateTimeOffset dueAt)
    {
        public OutboxEntry Entry { get; } = entry;

        public long Sequence { get; } = sequence;

        public int Attempts { get; set; }

        public DateTimeOffset DueAt { get; set; } = dueAt;

        public DateTimeOffset? LeasedUntil { get; set; }

        public Guid LeaseToken { get; set; }

        public DateTimeOffset? DispatchedAt { get; set; }

        public DateTimeOffset? ParkedAt { get; set; }

        public string? LastError { get; set; }

        public bool IsWaiting => DispatchedAt is null && ParkedAt is null;
    }

    /// <summary>Gets how many entries are waiting to be sent, including the ones that are leased or due later.</summary>
    public int Pending
    {
        get
        {
            lock (_gate)
                return _slots.Count(slot => slot.IsWaiting);
        }
    }

    /// <summary>Gets the ids of the entries that were given up on.</summary>
    public IReadOnlyList<string> Parked
    {
        get
        {
            lock (_gate)
                return [.. _slots.Where(slot => slot.ParkedAt is not null).Select(slot => slot.Entry.Id)];
        }
    }

    /// <summary>Says whether the store still holds an entry, sent or not.</summary>
    /// <param name="id">The entry id.</param>
    /// <returns><c>true</c> until the entry is purged.</returns>
    public bool Contains(string id)
    {
        lock (_gate)
            return _slots.Exists(slot => slot.Entry.Id == id);
    }

    /// <summary>Stages an entry: the in-memory counterpart of the <c>AddToOutbox</c> methods of the database stores.</summary>
    /// <param name="entry">The entry, usually from <see cref="IOutbox.Stage{TMessage}"/>.</param>
    public void Add(OutboxEntry entry)
    {
        lock (_gate)
            _slots.Add(new Slot(entry, ++_sequence, _time.GetUtcNow()));
    }

    /// <summary>Records that a consumer handled a message id: the in-memory counterpart of the inbox methods of the database stores.</summary>
    /// <param name="consumer">The consumer's name, so two consumers of one message do not suppress each other.</param>
    /// <param name="messageId">The logical message id.</param>
    /// <returns><see cref="FirstDelivery"/> the first time, <see cref="Duplicate"/> after that.</returns>
    public InboxOutcome TryRecordInbox(string consumer, string messageId)
    {
        lock (_gate)
            return _inbox.Add((consumer, messageId)) ? new FirstDelivery() : new Duplicate();
    }

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<OutboxClaim>, Error>> ClaimAsync(int max, TimeSpan lease, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var claimed = new List<OutboxClaim>();
            foreach (var slot in _slots.OrderBy(slot => slot.Sequence))
            {
                if (claimed.Count >= max)
                    break;

                var available = slot.IsWaiting && slot.DueAt <= now && (slot.LeasedUntil is null || slot.LeasedUntil <= now);
                var blocked = slot.Entry.OrderingKey is { } key
                    && _slots.Any(earlier => earlier.Sequence < slot.Sequence && earlier.IsWaiting && earlier.Entry.OrderingKey == key);

                if (!available || blocked)
                    continue;

                slot.LeasedUntil = now + lease;
                slot.LeaseToken = Guid.NewGuid();
                claimed.Add(new OutboxClaim(slot.Entry, slot.Attempts, slot.LeaseToken));
            }

            return Task.FromResult(Result.Success<IReadOnlyList<OutboxClaim>, Error>(claimed));
        }
    }

    /// <inheritdoc />
    public Task<Result<Unit, Error>> CompleteAsync(string id, Guid leaseToken, CancellationToken cancellationToken) =>
        Settle(id, leaseToken, slot => slot.DispatchedAt = _time.GetUtcNow());

    /// <inheritdoc />
    public Task<Result<Unit, Error>> RescheduleAsync(string id, Guid leaseToken, TimeSpan delay, Error cause, CancellationToken cancellationToken) =>
        Settle(id, leaseToken, slot =>
        {
            slot.Attempts++;
            slot.DueAt = _time.GetUtcNow() + delay;
            slot.LastError = Describe(cause);
        });

    /// <inheritdoc />
    public Task<Result<Unit, Error>> ParkAsync(string id, Guid leaseToken, Error cause, CancellationToken cancellationToken) =>
        Settle(id, leaseToken, slot =>
        {
            slot.Attempts++;
            slot.ParkedAt = _time.GetUtcNow();
            slot.LastError = Describe(cause);
        });

    /// <inheritdoc />
    public Task<Result<int, Error>> PurgeAsync(TimeSpan olderThan, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var cutoff = _time.GetUtcNow() - olderThan;
            var removed = _slots.RemoveAll(slot => slot.DispatchedAt is { } sent && sent <= cutoff);
            return Task.FromResult(Result.Success<int, Error>(removed));
        }
    }

    // Type name and message only: never the metadata, which may hold a stack trace.
    private static string Describe(Error error)
    {
        var text = $"{error.Cause().GetType().Name}: {error.Message}";
        return text.Length <= 500 ? text : text[..500];
    }

    // One rule for every settlement: the entry is still pending and its live lease carries this token, otherwise nothing changes.
    private Task<Result<Unit, Error>> Settle(string id, Guid leaseToken, Action<Slot> change)
    {
        lock (_gate)
        {
            var slot = _slots.Find(candidate => candidate.Entry.Id == id);
            var holdsLease = slot is { IsWaiting: true, LeaseToken: var held, LeasedUntil: { } until }
                && leaseToken != Guid.Empty
                && held == leaseToken
                && until > _time.GetUtcNow();
            if (slot is null || !holdsLease)
                return Task.FromResult(Result.Failure<Unit, Error>(OutboxStoreErrors.LeaseLost(id)));

            change(slot);
            slot.LeasedUntil = null;
            slot.LeaseToken = Guid.Empty;
            return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
        }
    }
}
