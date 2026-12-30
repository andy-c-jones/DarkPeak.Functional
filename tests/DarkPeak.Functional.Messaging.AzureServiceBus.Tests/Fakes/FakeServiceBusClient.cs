using System.Runtime.CompilerServices;
using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;

/// <summary>A <see cref="ServiceBusClient"/> over the fake broker.</summary>
internal sealed class FakeServiceBusClient(FakeServiceBus bus) : ServiceBusClient
{
    private int _closed;

    public override string FullyQualifiedNamespace => "fake.servicebus.local";

    public override string Identifier => "fake-client";

    public override bool IsClosed => Volatile.Read(ref _closed) != 0;

    public override ServiceBusSender CreateSender(string queueOrTopicName)
    {
        ValidateEntity(queueOrTopicName);
        return new FakeSender(bus, queueOrTopicName);
    }

    public override ServiceBusSender CreateSender(string queueOrTopicName, ServiceBusSenderOptions options)
    {
        ValidateEntity(queueOrTopicName);
        return new FakeSender(bus, queueOrTopicName);
    }

    public override ServiceBusReceiver CreateReceiver(string queueName)
    {
        ValidateEntity(queueName);
        return new FakeReceiver(bus, queueName, deadLetter: false);
    }

    public override ServiceBusReceiver CreateReceiver(string queueName, ServiceBusReceiverOptions options)
    {
        ValidateEntity(queueName);
        return new FakeReceiver(bus, queueName, options?.SubQueue == SubQueue.DeadLetter);
    }

    public override async Task<ServiceBusSessionReceiver> AcceptNextSessionAsync(
        string queueName, ServiceBusSessionReceiverOptions? options = null, CancellationToken cancellationToken = default)
    {
        ValidateEntity(queueName);
        var (session, owner, until) = await bus.Queue(queueName).AcceptSessionAsync(null, cancellationToken);
        return new FakeSessionReceiver(bus, queueName, session, owner, until);
    }

    public override async Task<ServiceBusSessionReceiver> AcceptSessionAsync(
        string queueName, string sessionId, ServiceBusSessionReceiverOptions? options = null, CancellationToken cancellationToken = default)
    {
        ValidateEntity(queueName);
        var (session, owner, until) = await bus.Queue(queueName).AcceptSessionAsync(sessionId, cancellationToken);
        return new FakeSessionReceiver(bus, queueName, session, owner, until);
    }

    public override ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            bus.CountClientDisposed();

        return ValueTask.CompletedTask;
    }

    // As the real client does for a connection string that carries an EntityPath.
    private void ValidateEntity(string name)
    {
        if (bus.EntityPath is { } only && !string.Equals(only, name, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The connection is scoped to the entity '{only}'.", nameof(name));
    }
}

/// <summary>A <see cref="ServiceBusSender"/> over the fake broker.</summary>
internal sealed class FakeSender(FakeServiceBus bus, string queue) : ServiceBusSender
{
    private static readonly ConditionalWeakTable<ServiceBusMessageBatch, IList<ServiceBusMessage>> Batches = [];
    private int _closed;

    public override string EntityPath => queue;

    public override string FullyQualifiedNamespace => "fake.servicebus.local";

    public override string Identifier => "fake-sender";

    public override bool IsClosed => Volatile.Read(ref _closed) != 0;

    public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Inspect([message]);
        bus.Queue(queue).Enqueue(message, scheduledFor: null);
        return Task.CompletedTask;
    }

    public override Task SendMessagesAsync(IEnumerable<ServiceBusMessage> messages, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = bus.Queue(queue);
        var all = messages.ToArray();
        Inspect(all);
        foreach (var message in all)
            target.Enqueue(message, scheduledFor: null);

        return Task.CompletedTask;
    }

    public override Task SendMessagesAsync(ServiceBusMessageBatch messageBatch, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = bus.Queue(queue);
        if (!Batches.TryGetValue(messageBatch, out var store))
            throw new InvalidOperationException("The batch was not created by the fake sender.");

        bus.Fault?.Invoke("send-batch", queue);
        if (bus.RefuseBatchesAcrossSessions && store.Select(message => message.SessionId).Distinct().Count() > 1)
        {
            throw new ServiceBusException(
                "Batching messages with distinct session ids is not supported for an entity with partitioning.", ServiceBusFailureReason.GeneralError, queue);
        }

        Inspect(store);
        foreach (var message in store.ToArray())
            target.Enqueue(message, scheduledFor: null);

        return Task.CompletedTask;
    }

    public override Task<long> ScheduleMessageAsync(ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Inspect([message]);
        return Task.FromResult(bus.Queue(queue).Enqueue(message, scheduledEnqueueTime));
    }

    // The service looks at every message of a send before it stores any.
    private void Inspect(IEnumerable<ServiceBusMessage> messages)
    {
        if (bus.Refuse is not { } refuse)
            return;

        foreach (var message in messages)
        {
            if (refuse(message) is { } refusal)
                throw refusal;
        }
    }

    public override ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(CancellationToken cancellationToken = default) =>
        CreateMessageBatchAsync(new CreateMessageBatchOptions(), cancellationToken);

    public override ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(CreateMessageBatchOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bus.Fault?.Invoke("create-batch", queue);
        _ = bus.Queue(queue);
        var store = new List<ServiceBusMessage>();
        var maximum = options?.MaxSizeInBytes ?? bus.MaxBatchBytes;
        long used = 0;
        var batch = ServiceBusModelFactory.ServiceBusMessageBatch(
            maximum,
            store,
            options,
            message =>
            {
                var size = message.Body.ToMemory().Length + 256;
                if (used + size > maximum)
                    return false;

                used += size;
                return true;
            });

        Batches.Add(batch, store);
        return ValueTask.FromResult(batch);
    }

    public override Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            bus.CountSenderClosed();

        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync() => new(CloseAsync());
}

/// <summary>What the two receiver subclasses share: the settlement calls against one queue, as one receiver.</summary>
internal sealed class ReceiverOperations(FakeServiceBus bus, string queue, bool deadLetter, string? session, Guid owner)
{
    private int _closed;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public FakeQueue Queue
    {
        get
        {
            ThrowIfClosed();
            return bus.Queue(queue);
        }
    }

    public Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveAsync(int max, TimeSpan? wait, CancellationToken cancellationToken) =>
        Queue.ReceiveAsync(max, wait, deadLetter, owner, session, cancellationToken);

    public Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekAsync(int max, long? from, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Queue.Peek(from, max, deadLetter, session));
    }

    public Task CompleteAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken) =>
        Run(cancellationToken, () => Queue.Complete(message, owner, session));

    public Task AbandonAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken) =>
        Run(cancellationToken, () => Queue.Abandon(message, owner, session));

    public Task DeadLetterAsync(
        ServiceBusReceivedMessage message, IDictionary<string, object>? modify, string? reason, string? description, CancellationToken cancellationToken) =>
        Run(cancellationToken, () => Queue.DeadLetter(message, owner, session, modify, reason, description));

    public Task RenewLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken) =>
        Run(cancellationToken, () => Queue.RenewMessageLock(message, owner));

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        if (bus.Find(queue) is not { } target)
            return;

        if (session is null)
            target.ReleaseOwner(owner);
        else
            target.ReleaseSession(session, owner);
    }

    private static Task Run(CancellationToken cancellationToken, Action action)
    {
        cancellationToken.ThrowIfCancellationRequested();
        action();
        return Task.CompletedTask;
    }

    private void ThrowIfClosed() => ObjectDisposedException.ThrowIf(IsClosed, this);
}

/// <summary>A <see cref="ServiceBusReceiver"/> over the fake broker (a queue or its dead-letter sub-queue).</summary>
internal sealed class FakeReceiver : ServiceBusReceiver
{
    private readonly string _queue;
    private readonly bool _deadLetter;
    private readonly ReceiverOperations _operations;

    public FakeReceiver(FakeServiceBus bus, string queue, bool deadLetter)
    {
        _queue = queue;
        _deadLetter = deadLetter;
        _operations = new ReceiverOperations(bus, queue, deadLetter, session: null, Guid.NewGuid());
    }

    public override string EntityPath => _deadLetter ? $"{_queue}/$deadletterqueue" : _queue;

    public override string FullyQualifiedNamespace => "fake.servicebus.local";

    public override string Identifier => "fake-receiver";

    public override bool IsClosed => _operations.IsClosed;

    public override int PrefetchCount => 0;

    public override ServiceBusReceiveMode ReceiveMode => ServiceBusReceiveMode.PeekLock;

    public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
        int maxMessages, TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) =>
        _operations.ReceiveAsync(maxMessages, maxWaitTime, cancellationToken);

    public override async Task<ServiceBusReceivedMessage> PeekMessageAsync(long? fromSequenceNumber = null, CancellationToken cancellationToken = default) =>
        (await _operations.PeekAsync(1, fromSequenceNumber, cancellationToken)).FirstOrDefault()!;

    public override Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekMessagesAsync(
        int maxMessages, long? fromSequenceNumber = null, CancellationToken cancellationToken = default) =>
        _operations.PeekAsync(maxMessages, fromSequenceNumber, cancellationToken);

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) =>
        _operations.CompleteAsync(message, cancellationToken);

    public override Task AbandonMessageAsync(
        ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) =>
        _operations.AbandonAsync(message, cancellationToken);

    public override Task DeadLetterMessageAsync(
        ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) =>
        _operations.DeadLetterAsync(message, propertiesToModify, "Unknown", null, cancellationToken);

    public override Task DeadLetterMessageAsync(
        ServiceBusReceivedMessage message,
        IDictionary<string, object> propertiesToModify,
        string deadLetterReason,
        string? deadLetterErrorDescription = null,
        CancellationToken cancellationToken = default) =>
        _operations.DeadLetterAsync(message, propertiesToModify, deadLetterReason, deadLetterErrorDescription, cancellationToken);

    public override Task DeadLetterMessageAsync(
        ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default) =>
        _operations.DeadLetterAsync(message, null, deadLetterReason, deadLetterErrorDescription, cancellationToken);

    public override Task RenewMessageLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) =>
        _operations.RenewLockAsync(message, cancellationToken);

    public override Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _operations.Close();
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _operations.Close();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A <see cref="ServiceBusSessionReceiver"/> over the fake broker.</summary>
internal sealed class FakeSessionReceiver : ServiceBusSessionReceiver
{
    private readonly string _queue;
    private readonly string _session;
    private readonly Guid _owner;
    private readonly ReceiverOperations _operations;
    private DateTimeOffset _until;

    public FakeSessionReceiver(FakeServiceBus bus, string queue, string session, Guid owner, DateTimeOffset until)
    {
        _queue = queue;
        _session = session;
        _owner = owner;
        _until = until;
        _operations = new ReceiverOperations(bus, queue, deadLetter: false, session, owner);
    }

    public override string SessionId => _session;

    public override DateTimeOffset SessionLockedUntil => _until;

    public override string EntityPath => _queue;

    public override string FullyQualifiedNamespace => "fake.servicebus.local";

    public override string Identifier => "fake-session-receiver";

    public override bool IsClosed => _operations.IsClosed;

    public override int PrefetchCount => 0;

    public override ServiceBusReceiveMode ReceiveMode => ServiceBusReceiveMode.PeekLock;

    public override Task RenewSessionLockAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _until = _operations.Queue.RenewSession(_session, _owner);
        return Task.CompletedTask;
    }

    public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
        int maxMessages, TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) =>
        _operations.ReceiveAsync(maxMessages, maxWaitTime, cancellationToken);

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) =>
        _operations.CompleteAsync(message, cancellationToken);

    public override Task AbandonMessageAsync(
        ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) =>
        _operations.AbandonAsync(message, cancellationToken);

    public override Task DeadLetterMessageAsync(
        ServiceBusReceivedMessage message,
        IDictionary<string, object> propertiesToModify,
        string deadLetterReason,
        string? deadLetterErrorDescription = null,
        CancellationToken cancellationToken = default) =>
        _operations.DeadLetterAsync(message, propertiesToModify, deadLetterReason, deadLetterErrorDescription, cancellationToken);

    public override Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _operations.Close();
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _operations.Close();
        return ValueTask.CompletedTask;
    }
}
