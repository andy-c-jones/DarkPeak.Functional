using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;

/// <summary>
/// An in-process Service Bus for the tests: queues (plain or session-enabled) with peek-lock settlement, lock expiry and renewal, delivery counting and
/// dead-lettering at the maximum delivery count, scheduled messages, duplicate detection, session locks, and a dead-letter sub-queue. It is driven through
/// subclasses of the SDK's client, sender and receivers, so the transport under test runs against the SDK's own types. Time comes from a
/// <see cref="TimeProvider"/>, so the same fake runs the contract suite in real time and the deterministic tests under a fake clock.
/// </summary>
internal sealed class FakeServiceBus
{
    private readonly ConcurrentDictionary<string, FakeQueue> _queues = new(StringComparer.Ordinal);
    private int _sendersClosed;
    private int _clientsDisposed;

    public FakeServiceBus(TimeProvider? time = null) => Time = time ?? TimeProvider.System;

    /// <summary>Gets the clock locks, schedules and waits use.</summary>
    public TimeProvider Time { get; }

    /// <summary>Gets what reached the broker, in order: <c>send q id</c>, <c>schedule q id</c>, <c>complete q id</c>, <c>abandon q id</c>, <c>deadletter q id</c>, <c>renew q id</c> ...</summary>
    public ConcurrentQueue<string> Journal { get; } = new();

    /// <summary>Gets or sets how long accepting the next session waits for a session with a message before it throws the service timeout.</summary>
    public TimeSpan AcceptTimeout { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets or sets the size of a message batch in bytes (the body counts, plus a fixed overhead per message).</summary>
    public long MaxBatchBytes { get; set; } = 256 * 1024;

    /// <summary>Gets or sets the most messages one peek returns, however many were asked for; the service may return fewer than asked.</summary>
    public int PeekPageLimit { get; set; } = int.MaxValue;

    /// <summary>Gets or sets a value indicating whether a native batch whose messages belong to different sessions is refused, as a partitioned entity does.</summary>
    public bool RefuseBatchesAcrossSessions { get; set; }

    /// <summary>
    /// Gets or sets a hook asked about every message that reaches the broker in a send or a schedule; the exception it returns is thrown, as the service
    /// refuses a message it does not like. A batch is refused as a whole, before anything is stored.
    /// </summary>
    public Func<ServiceBusMessage, Exception?>? Refuse { get; set; }

    /// <summary>Gets or sets the only entity the client may reach, as a connection string with an <c>EntityPath</c> does: any other name is an <see cref="ArgumentException"/>.</summary>
    public string? EntityPath { get; set; }

    /// <summary>Gets or sets a hook called with the operation and the queue before every operation; throw from it to fail the operation.</summary>
    public Action<string, string>? Fault { get; set; }

    /// <summary>Gets or sets a hook called with the queue after a receive took messages and before it returns them; the messages are locked by then.</summary>
    public Action<string>? AfterReceive { get; set; }

    /// <summary>Gets how many senders were closed.</summary>
    public int SendersClosed => Volatile.Read(ref _sendersClosed);

    /// <summary>Gets how many clients were disposed.</summary>
    public int ClientsDisposed => Volatile.Read(ref _clientsDisposed);

    /// <summary>Creates a queue.</summary>
    /// <param name="name">The queue name.</param>
    /// <param name="requiresSession">Whether the queue is session-enabled.</param>
    /// <param name="lockDuration">The lock duration, 30 seconds by default.</param>
    /// <param name="maxDeliveryCount">The delivery count after which an abandoned or expired message is dead-lettered.</param>
    /// <param name="duplicateDetection">Whether a message whose id was seen before is dropped silently.</param>
    /// <returns>The queue.</returns>
    public FakeQueue AddQueue(
        string name, bool requiresSession = false, TimeSpan? lockDuration = null, int maxDeliveryCount = 10, bool duplicateDetection = false)
    {
        var queue = new FakeQueue(this, name, requiresSession, lockDuration ?? TimeSpan.FromSeconds(30), maxDeliveryCount, duplicateDetection);
        return _queues.TryAdd(name, queue) ? queue : throw new InvalidOperationException($"Queue {name} exists.");
    }

    /// <summary>Gets a queue, or fails the way the service does for a missing one.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>The queue.</returns>
    public FakeQueue Queue(string name) => _queues.TryGetValue(name, out var queue)
        ? queue
        : throw new ServiceBusException($"The messaging entity '{name}' could not be found.", ServiceBusFailureReason.MessagingEntityNotFound, name);

    /// <summary>Gets a queue when it exists.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>The queue, or <c>null</c>.</returns>
    public FakeQueue? Find(string name) => _queues.GetValueOrDefault(name);

    /// <summary>Creates a client over this broker.</summary>
    /// <returns>The client.</returns>
    public FakeServiceBusClient CreateClient() => new(this);

    /// <summary>Gets the journal as lines.</summary>
    /// <returns>A snapshot of the journal.</returns>
    public string[] Entries() => [.. Journal];

    internal void Record(string entry) => Journal.Enqueue(entry);

    internal void CountSenderClosed() => Interlocked.Increment(ref _sendersClosed);

    internal void CountClientDisposed() => Interlocked.Increment(ref _clientsDisposed);
}

/// <summary>A message as the broker stores it.</summary>
internal sealed class StoredMessage
{
    public required long Sequence { get; init; }

    public required string MessageId { get; init; }

    public string? SessionId { get; init; }

    public string? Subject { get; init; }

    public string? CorrelationId { get; init; }

    public string? ContentType { get; init; }

    public string? ReplyTo { get; init; }

    public string? ReplyToSessionId { get; init; }

    public required BinaryData Body { get; init; }

    public required Dictionary<string, object> Properties { get; init; }

    public required DateTimeOffset EnqueuedAt { get; init; }

    public DateTimeOffset? ScheduledFor { get; init; }

    public int DeliveryCount { get; set; }

    public Guid? LockToken { get; set; }

    public Guid LockOwner { get; set; }

    public DateTimeOffset LockedUntil { get; set; }

    public bool Dead { get; set; }
}

/// <summary>A held session: who holds it and until when.</summary>
internal sealed class SessionLock
{
    public required Guid Owner { get; init; }

    public DateTimeOffset Expires { get; set; }
}

/// <summary>A queue of the fake broker. Every operation takes the queue's lock, first expiring what has lapsed.</summary>
internal sealed class FakeQueue
{
    private readonly object _gate = new();
    private readonly FakeServiceBus _bus;
    private readonly List<StoredMessage> _live = [];
    private readonly List<StoredMessage> _dead = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionLock> _sessions = new(StringComparer.Ordinal);
    private TaskCompletionSource _changed = NewSignal();
    private long _sequence;

    public FakeQueue(FakeServiceBus bus, string name, bool requiresSession, TimeSpan lockDuration, int maxDeliveryCount, bool duplicateDetection)
    {
        _bus = bus;
        Name = name;
        RequiresSession = requiresSession;
        LockDuration = lockDuration;
        MaxDeliveryCount = maxDeliveryCount;
        DuplicateDetection = duplicateDetection;
    }

    public string Name { get; }

    public bool RequiresSession { get; }

    public TimeSpan LockDuration { get; }

    public int MaxDeliveryCount { get; }

    public bool DuplicateDetection { get; }

    private TimeProvider Time => _bus.Time;

    /// <summary>Gets how many messages are live (not dead-lettered), locked or not.</summary>
    public int LiveCount
    {
        get
        {
            lock (_gate)
                return _live.Count;
        }
    }

    /// <summary>Gets how many messages are in the dead-letter sub-queue.</summary>
    public int DeadCount
    {
        get
        {
            lock (_gate)
                return _dead.Count;
        }
    }

    /// <summary>Gets the live messages in sequence order: the broker-level id, how often it was delivered, and whether it is locked.</summary>
    /// <returns>The messages.</returns>
    public (string Id, int DeliveryCount, bool Locked)[] Live()
    {
        lock (_gate)
            return [.. _live.OrderBy(m => m.Sequence).Select(m => (m.MessageId, m.DeliveryCount, m.LockToken is not null))];
    }

    /// <summary>Gets the dead letters in sequence order with their reason.</summary>
    /// <returns>The messages.</returns>
    public (string Id, string? Reason, string? Description)[] DeadLetters()
    {
        lock (_gate)
        {
            return
            [
                .. _dead.OrderBy(m => m.Sequence).Select(m => (
                    m.MessageId,
                    m.Properties.TryGetValue("DeadLetterReason", out var reason) ? reason as string : null,
                    m.Properties.TryGetValue("DeadLetterErrorDescription", out var description) ? description as string : null)),
            ];
        }
    }

    public long Enqueue(ServiceBusMessage message, DateTimeOffset? scheduledFor)
    {
        Fault(scheduledFor is null ? "send" : "schedule");
        if (RequiresSession && string.IsNullOrEmpty(message.SessionId))
            throw new ServiceBusException("The queue requires sessions: the message has no session id.", ServiceBusFailureReason.GeneralError, Name);

        lock (_gate)
        {
            var now = Time.GetUtcNow();
            Sweep(now);
            var sequence = ++_sequence;
            if (DuplicateDetection && !_ids.Add(message.MessageId))
            {
                _bus.Record($"dedupe {Name} {message.MessageId}");
                return sequence;
            }

            _live.Add(new StoredMessage
            {
                Sequence = sequence,
                MessageId = message.MessageId,
                SessionId = message.SessionId,
                Subject = message.Subject,
                CorrelationId = message.CorrelationId,
                ContentType = message.ContentType,
                ReplyTo = message.ReplyTo,
                ReplyToSessionId = message.ReplyToSessionId,
                Body = message.Body,
                Properties = new Dictionary<string, object>(message.ApplicationProperties, StringComparer.Ordinal),
                EnqueuedAt = now,
                ScheduledFor = scheduledFor,
            });

            _bus.Record($"{(scheduledFor is null ? "send" : "schedule")} {Name} {message.MessageId}");
            Notify();
            return sequence;
        }
    }

    public async Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveAsync(
        int max, TimeSpan? maxWait, bool deadLetter, Guid owner, string? session, CancellationToken cancellationToken)
    {
        Fault(deadLetter ? "receive-dlq" : "receive");
        if (RequiresSession && session is null && !deadLetter)
            throw new InvalidOperationException("It is not possible for an entity that requires sessions to create a non-sessionful message receiver.");

        var deadline = Time.GetUtcNow() + (maxWait ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task changed;
            DateTimeOffset? due;
            List<ServiceBusReceivedMessage> taken;
            lock (_gate)
            {
                var now = Time.GetUtcNow();
                Sweep(now);
                if (session is not null)
                    RequireSession(session, owner, now);

                taken = Take(max, deadLetter, owner, session, now);
                changed = _changed.Task;
                due = NextDue(now);
            }

            if (taken.Count > 0)
            {
                _bus.AfterReceive?.Invoke(Name);
                return taken;
            }

            var remaining = deadline - Time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return [];

            await WaitAsync(changed, remaining, due, cancellationToken);
        }
    }

    public IReadOnlyList<ServiceBusReceivedMessage> Peek(long? from, int max, bool deadLetter, string? session)
    {
        Fault(deadLetter ? "peek-dlq" : "peek");
        if (RequiresSession && session is null && !deadLetter)
            throw new InvalidOperationException("It is not possible for an entity that requires sessions to create a non-sessionful message receiver.");

        lock (_gate)
        {
            var now = Time.GetUtcNow();
            Sweep(now);
            return
            [
                .. (deadLetter ? _dead : _live)
                    .Where(m => m.Sequence >= (from ?? 0) && IsDue(m, now))
                    .OrderBy(m => m.Sequence)
                    .Take(Math.Min(max, _bus.PeekPageLimit))
                    .Select(m => Snapshot(m, forSession: false, forPeek: true)),
            ];
        }
    }

    public void Complete(ServiceBusReceivedMessage received, Guid owner, string? session)
    {
        Fault("complete");
        lock (_gate)
        {
            var stored = FindLocked(received, owner, session);
            (stored.Dead ? _dead : _live).Remove(stored);
            _bus.Record($"complete {Name} {stored.MessageId}");
            Notify();
        }
    }

    public void Abandon(ServiceBusReceivedMessage received, Guid owner, string? session)
    {
        Fault("abandon");
        lock (_gate)
        {
            var stored = FindLocked(received, owner, session);
            _bus.Record($"abandon {Name} {stored.MessageId}");
            Unlock(stored);
            Notify();
        }
    }

    public void DeadLetter(
        ServiceBusReceivedMessage received, Guid owner, string? session, IDictionary<string, object>? modify, string? reason, string? description)
    {
        Fault("deadletter");
        lock (_gate)
        {
            var stored = FindLocked(received, owner, session);
            if (stored.Dead)
                throw new InvalidOperationException("A dead letter cannot be dead-lettered again.");

            if (modify is not null)
            {
                foreach (var (key, value) in modify)
                    stored.Properties[key] = value;
            }

            MoveToDeadLetter(stored, reason ?? "Unknown", description);
            _bus.Record($"deadletter {Name} {stored.MessageId} {reason}");
        }
    }

    public DateTimeOffset RenewMessageLock(ServiceBusReceivedMessage received, Guid owner)
    {
        Fault("renew");
        lock (_gate)
        {
            var stored = FindLocked(received, owner, session: null);
            stored.LockedUntil = Time.GetUtcNow() + LockDuration;
            _bus.Record($"renew {Name} {stored.MessageId}");
            return stored.LockedUntil;
        }
    }

    public async Task<(string SessionId, Guid Owner, DateTimeOffset Until)> AcceptSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        Fault(sessionId is null ? "accept-next-session" : "accept-session");
        if (!RequiresSession)
            throw new InvalidOperationException("It is not possible for an entity that does not require sessions to create a sessionful message receiver.");

        var deadline = Time.GetUtcNow() + _bus.AcceptTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task changed;
            DateTimeOffset? due;
            lock (_gate)
            {
                var now = Time.GetUtcNow();
                Sweep(now);
                if (sessionId is not null)
                {
                    return _sessions.ContainsKey(sessionId)
                        ? throw new ServiceBusException("The session is locked by another receiver.", ServiceBusFailureReason.SessionCannotBeLocked, Name)
                        : Lock(sessionId, now);
                }

                var candidate = _live
                    .Where(m => m.SessionId is not null && m.LockToken is null && IsDue(m, now) && !_sessions.ContainsKey(m.SessionId))
                    .MinBy(m => m.Sequence);

                if (candidate is not null)
                    return Lock(candidate.SessionId!, now);

                changed = _changed.Task;
                due = NextDue(now);
            }

            var remaining = deadline - Time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                throw new ServiceBusException("No session has a message.", ServiceBusFailureReason.ServiceTimeout, Name);

            await WaitAsync(changed, remaining, due, cancellationToken);
        }
    }

    public DateTimeOffset RenewSession(string session, Guid owner)
    {
        Fault("renew-session");
        lock (_gate)
        {
            var now = Time.GetUtcNow();
            Sweep(now);
            var held = RequireSession(session, owner, now);
            held.Expires = now + LockDuration;
            _bus.Record($"renew-session {Name}");
            return held.Expires;
        }
    }

    public void ReleaseSession(string session, Guid owner)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(session, out var held) && held.Owner == owner)
            {
                _sessions.Remove(session);
                UnlockSessionMessages(session);
                _bus.Record($"release-session {Name}");
                Notify();
            }
        }
    }

    public void ReleaseOwner(Guid owner)
    {
        lock (_gate)
        {
            foreach (var stored in _live.Concat(_dead).Where(m => m.LockToken is not null && m.LockOwner == owner).ToArray())
                Unlock(stored);

            Notify();
        }
    }

    /// <summary>Expires the locks that have lapsed at the broker's current time, as the service does whenever it is asked for anything.</summary>
    public void Touch()
    {
        lock (_gate)
        {
            Sweep(Time.GetUtcNow());
            Notify();
        }
    }

    /// <summary>Takes a session's lock away, as the service does when it expires or fails over.</summary>
    /// <param name="session">The session id.</param>
    public void RevokeSession(string session)
    {
        lock (_gate)
        {
            if (_sessions.Remove(session))
                UnlockSessionMessages(session);

            Notify();
        }
    }

    /// <summary>Takes a message's lock away, as the service does when it expires; the message returns with its delivery count.</summary>
    /// <param name="messageId">The broker-level message id.</param>
    public void RevokeLock(string messageId)
    {
        lock (_gate)
        {
            foreach (var stored in _live.Concat(_dead).Where(m => m.MessageId == messageId && m.LockToken is not null).ToArray())
                Unlock(stored);

            Notify();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Fault(string operation) => _bus.Fault?.Invoke(operation, Name);

    // Called with the lock held, after every change a waiting receiver may be waiting for.
    private void Notify() => Interlocked.Exchange(ref _changed, NewSignal()).TrySetResult();

    private async Task WaitAsync(Task changed, TimeSpan remaining, DateTimeOffset? due, CancellationToken cancellationToken)
    {
        var wait = remaining;
        if (due is { } at)
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks, Math.Max(0, (at - Time.GetUtcNow()).Ticks)));

        using var delayStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(wait, Time, delayStop.Token);
        await Task.WhenAny(changed, delay);
        await delayStop.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static bool IsDue(StoredMessage message, DateTimeOffset now) => message.ScheduledFor is not { } at || at <= now;

    // A lock on a message of a session queue is the session's; only the dead-letter sub-queue and plain queues have locks of their own.
    private bool HasOwnLock(StoredMessage message) => message.Dead || !RequiresSession;

    private DateTimeOffset? NextDue(DateTimeOffset now)
    {
        DateTimeOffset? next = null;
        void Consider(DateTimeOffset at) => next = next is { } current && current <= at ? current : at;

        foreach (var message in _live.Concat(_dead))
        {
            if (message.ScheduledFor is { } at && at > now)
                Consider(at);

            if (message.LockToken is not null && message.LockedUntil > now && HasOwnLock(message))
                Consider(message.LockedUntil);
        }

        foreach (var held in _sessions.Values)
            Consider(held.Expires);

        return next;
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var (id, held) in _sessions.ToArray())
        {
            if (held.Expires <= now)
            {
                _sessions.Remove(id);
                UnlockSessionMessages(id);
            }
        }

        foreach (var stored in _live.Concat(_dead).Where(m => m.LockToken is not null && HasOwnLock(m) && m.LockedUntil <= now).ToArray())
            Unlock(stored);
    }

    private void UnlockSessionMessages(string session)
    {
        foreach (var stored in _live.Where(m => m.SessionId == session && m.LockToken is not null).ToArray())
            Unlock(stored);
    }

    // The broker returns a message to the queue when it is abandoned or its lock lapses, and dead-letters it once it was delivered the maximum number of times.
    private void Unlock(StoredMessage stored)
    {
        stored.LockToken = null;
        if (!stored.Dead && stored.DeliveryCount >= MaxDeliveryCount)
            MoveToDeadLetter(stored, "MaxDeliveryCountExceeded", $"Message could not be consumed after {MaxDeliveryCount} delivery attempts.");
    }

    private void MoveToDeadLetter(StoredMessage stored, string reason, string? description)
    {
        _live.Remove(stored);
        stored.Dead = true;
        stored.LockToken = null;
        stored.Properties["DeadLetterReason"] = reason;
        if (description is not null)
            stored.Properties["DeadLetterErrorDescription"] = description;

        _dead.Add(stored);
        Notify();
    }

    private List<ServiceBusReceivedMessage> Take(int max, bool deadLetter, Guid owner, string? session, DateTimeOffset now)
    {
        var chosen = (deadLetter ? _dead : _live)
            .Where(m => m.LockToken is null && IsDue(m, now) && (session is null || m.SessionId == session))
            .OrderBy(m => m.Sequence)
            .Take(max)
            .ToList();

        var taken = new List<ServiceBusReceivedMessage>(chosen.Count);
        foreach (var stored in chosen)
        {
            stored.DeliveryCount++;
            stored.LockToken = Guid.NewGuid();
            stored.LockOwner = owner;
            stored.LockedUntil = now + LockDuration;
            _bus.Record($"receive {Name} {stored.MessageId} #{stored.DeliveryCount}");
            taken.Add(Snapshot(stored, forSession: session is not null, forPeek: false));
        }

        return taken;
    }

    private (string SessionId, Guid Owner, DateTimeOffset Until) Lock(string session, DateTimeOffset now)
    {
        var owner = Guid.NewGuid();
        var until = now + LockDuration;
        _sessions[session] = new SessionLock { Owner = owner, Expires = until };
        _bus.Record($"accept-session {Name}");
        return (session, owner, until);
    }

    private SessionLock RequireSession(string session, Guid owner, DateTimeOffset now) =>
        _sessions.TryGetValue(session, out var held) && held.Owner == owner && held.Expires > now
            ? held
            : throw new ServiceBusException("The session lock was lost.", ServiceBusFailureReason.SessionLockLost, Name);

    private StoredMessage FindLocked(ServiceBusReceivedMessage received, Guid owner, string? session)
    {
        var now = Time.GetUtcNow();
        Sweep(now);
        if (session is not null)
            RequireSession(session, owner, now);

        var token = Guid.Parse(received.LockToken);
        var stored = _live.Concat(_dead).FirstOrDefault(m => m.LockToken == token && (session is not null || m.LockOwner == owner));
        return stored ?? throw new ServiceBusException(
            "The lock supplied is invalid: it expired, or the message has already been removed from the queue.", ServiceBusFailureReason.MessageLockLost, Name);
    }

    private ServiceBusReceivedMessage Snapshot(StoredMessage stored, bool forSession, bool forPeek) => ServiceBusModelFactory.ServiceBusReceivedMessage(
        body: stored.Body,
        messageId: stored.MessageId,
        sessionId: stored.SessionId,
        replyToSessionId: stored.ReplyToSessionId,
        timeToLive: TimeSpan.FromDays(14),
        correlationId: stored.CorrelationId,
        subject: stored.Subject,
        contentType: stored.ContentType,
        replyTo: stored.ReplyTo,
        scheduledEnqueueTime: stored.ScheduledFor ?? default,
        properties: new Dictionary<string, object>(stored.Properties, StringComparer.Ordinal),
        lockTokenGuid: forPeek ? Guid.Empty : stored.LockToken ?? Guid.Empty,
        deliveryCount: stored.DeliveryCount,
        lockedUntil: forPeek || forSession || stored.LockToken is null ? default : stored.LockedUntil,
        sequenceNumber: stored.Sequence,
        deadLetterSource: stored.Dead ? Name : null,
        enqueuedSequenceNumber: stored.Sequence,
        enqueuedTime: stored.EnqueuedAt);
}
