using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.InMemory;

/// <summary>
/// An in-process broker: the reference implementation of the transport SPI and the test double for applications that use the messaging
/// runtime. It implements every capability, including ordered consumers (a window of in-flight deliveries per ordering key, and nothing of a
/// key starts while an earlier one is waiting), delayed delivery, pause and resume, a reply channel and a dead-letter queue, and it passes the
/// same contract suite the real transports must pass. It keeps everything in memory, so a message does not survive the process, and it does not
/// share state between instances. A consumer that stops hands every delivery it has not settled back to its place in the queue, so a consumer
/// started later on the same transport gets them again, in order.
/// </summary>
public sealed class InMemoryTransport : IMessageTransport, IRequestReplyTransport, IDeadLetterTransport
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, DeliveryQueue> _queues = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DeadLetteredMessage>> _dead = new();
    private readonly ConcurrentDictionary<string, int> _delivered = new();

    /// <summary>Initializes a new instance of the <see cref="InMemoryTransport"/> class.</summary>
    /// <param name="time">The clock used for delays and timestamps; the system clock by default.</param>
    public InMemoryTransport(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <inheritdoc />
    public string System => "in_memory";

    /// <summary>Gets the names of the queues that have been used.</summary>
    public IEnumerable<string> QueueNames => _queues.Keys;

    /// <summary>Counts the messages waiting in a queue, not counting delayed ones and deliveries being handled.</summary>
    /// <param name="queue">The queue name.</param>
    /// <returns>How many messages are waiting.</returns>
    public int Pending(string queue) => Queue(queue).Count;

    /// <summary>Counts the dead letters of a queue.</summary>
    /// <param name="queue">The source queue name.</param>
    /// <returns>How many dead letters it has.</returns>
    public int DeadLetterCount(string queue) => Dead(queue).Count;

    /// <summary>Counts every delivery handed to a consumer of a queue, including redeliveries.</summary>
    /// <param name="queue">The queue name.</param>
    /// <returns>The number of deliveries.</returns>
    public int Delivered(string queue) => _delivered.GetValueOrDefault(queue);

    // How many ordering keys of a queue have a delivery in flight: what the queue still remembers about the keys, none once they are idle.
    internal int KeysInFlight(string queue) => Queue(queue).KeysInFlight;

    /// <summary>Reads the dead letters of a queue.</summary>
    /// <param name="queue">The source queue name.</param>
    /// <returns>A snapshot of its dead letters.</returns>
    public IReadOnlyList<DeadLetteredMessage> DeadLetters(string queue) => [.. Dead(queue)];

    /// <inheritdoc />
    public Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        Enqueue(
            new Delivery
            {
                MessageId = message.MessageId,
                Type = message.Type,
                CorrelationId = message.CorrelationId,
                ContentType = message.ContentType,
                Source = message.Destination,
                Body = message.Body,
                DeliveryAttempt = 1,
                EnqueuedAt = _time.GetUtcNow(),
                Headers = message.Headers,
                ReplyTo = message.ReplyTo,
                OrderingKey = message.OrderingKey,
            },
            message.DeliverAfter);

        return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
    }

    /// <inheritdoc />
    public Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken)
    {
        IConsumerHandle handle = new Handle(this, endpoint, process);
        return Task.FromResult(Result.Success<IConsumerHandle, Error>(handle));
    }

    /// <inheritdoc />
    public Task<Result<IReplyChannel, Error>> OpenReplyChannelAsync(DeliveryProcessor onReply, CancellationToken cancellationToken)
    {
        var queue = $"replies.{Guid.NewGuid():N}";
        var handle = new Handle(this, new ConsumeEndpoint { Queue = queue, Name = queue }, onReply);
        return Task.FromResult(Result.Success<IReplyChannel, Error>(new ReplyChannel(new ReplyAddress(queue), handle)));
    }

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(
        string queue, int max, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success<IReadOnlyList<DeadLetteredMessage>, Error>([.. Dead(queue).Take(max)]));

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(
        string queue, int max, CancellationToken cancellationToken)
    {
        var leases = new List<IDeadLetterLease>();
        while (leases.Count < max && Dead(queue).TryDequeue(out var message))
            leases.Add(new Lease(this, queue, message));

        return Task.FromResult(Result.Success<IReadOnlyList<IDeadLetterLease>, Error>(leases));
    }

    private void Apply(string queue, Delivery delivery, Disposition disposition)
    {
        switch (disposition)
        {
            case Acknowledge:
                break;
            case Redeliver(var delay):
                Enqueue(delivery with { DeliveryAttempt = delivery.DeliveryAttempt + 1 }, delay);
                break;
            case DeadLetter deadLetter:
                // The dead letter is read over the operations endpoints, so it is made safe to leave the process like the adapters' headers are.
                var error = deadLetter.Error.Cause().ForTheWire();
                var message = error.Message ?? "";
                Dead(queue).Enqueue(new DeadLetteredMessage
                {
                    Delivery = delivery,
                    OriginalQueue = queue,
                    Reason = deadLetter.Reason,
                    ErrorType = error.GetType().Name,
                    ErrorMessage = message.Length <= 200 ? message : message[..200],
                    DeadLetteredAt = _time.GetUtcNow(),
                });
                break;
            default:
                throw new InvalidOperationException("A disposition is required.");
        }
    }

    private void Enqueue(Delivery delivery, TimeSpan? delay)
    {
        var queue = Queue(delivery.Source);
        if (delay is { } wait && wait > TimeSpan.Zero)
            _ = Task.Delay(wait, _time).ContinueWith(_ => queue.Enqueue(delivery), TaskScheduler.Default);
        else
            queue.Enqueue(delivery);
    }

    private DeliveryQueue Queue(string name) => _queues.GetOrAdd(name, _ => new DeliveryQueue());

    private ConcurrentQueue<DeadLetteredMessage> Dead(string name) => _dead.GetOrAdd(name, _ => new());

    private sealed class Handle : IConsumerHandle
    {
        private readonly InMemoryTransport _transport;
        private readonly ConsumeEndpoint _endpoint;
        private readonly DeliveryProcessor _process;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _abandon = new();
        private readonly Lock _gate = new();
        private readonly ConcurrentDictionary<Task, byte> _laneWork = new();
        private readonly SemaphoreSlim _slots;
        private readonly Task[] _workers;
        private TaskCompletionSource _open = Completed();
        private ConsumerHandleStatus _status;

        public Handle(InMemoryTransport transport, ConsumeEndpoint endpoint, DeliveryProcessor process)
        {
            _transport = transport;
            _endpoint = endpoint;
            _process = process;
            _slots = new SemaphoreSlim(endpoint.MaxConcurrency);
            _status = new ConsumerHandleStatus(ConsumerState.Running, transport._time.GetUtcNow());
            _workers = endpoint.Ordered
                ? [Task.Run(DispatchAsync)]
                : [.. Enumerable.Range(0, endpoint.MaxConcurrency).Select(_ => Task.Run(WorkAsync))];
        }

        public ConsumerHandleStatus Status => _status;

        // Unordered: any worker takes the next delivery. A worker that is stopping takes no further delivery, even when one is waiting.
        private async Task WorkAsync()
        {
            var queue = _transport.Queue(_endpoint.Queue);
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await _open.Task.WaitAsync(_stop.Token);
                    var changed = queue.Changed;
                    if (queue.TryTake(static _ => true, out var envelope))
                        await DeliverAsync(envelope, inPlace: false);
                    else
                        await changed.WaitAsync(_stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        // Ordered: one dispatcher takes, from the queue itself, the first message whose ordering key has room in its window (a key with
        // nothing in flight, or fewer than MaxInFlightPerKey), so messages are never held anywhere but in the queue and a stop hands nothing
        // back that it did not take. The message at the head of a busy key stays where it is and nothing of that key passes it. What is in
        // flight is counted by the queue, so this holds across every consumer on the queue, not only within this one.
        private async Task DispatchAsync()
        {
            var queue = _transport.Queue(_endpoint.Queue);
            var window = Math.Max(1, _endpoint.MaxInFlightPerKey);
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await _open.Task.WaitAsync(_stop.Token);
                    await _slots.WaitAsync(_stop.Token);

                    var changed = queue.Changed;
                    if (!queue.TryTakeKeyed(this, window, out var envelope))
                    {
                        _slots.Release();
                        await changed.WaitAsync(_stop.Token);
                        continue;
                    }

                    // Started here, in order: the call reaches the processor before the next delivery of the key is taken.
                    Track(DeliverInOrderAsync(envelope, envelope.Delivery.OrderingKey ?? ""));
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task DeliverInOrderAsync(Envelope envelope, string key)
        {
            var queue = _transport.Queue(_endpoint.Queue);
            try
            {
                await DeliverAsync(envelope, inPlace: true);
            }
            finally
            {
                // After a handback has been returned to the queue, so the next consumer to take the key finds its head first.
                queue.EndKey(key);
                _slots.Release();
            }
        }

        private void Track(Task task)
        {
            _laneWork[task] = 0;
            _ = task.ContinueWith(finished => _laneWork.TryRemove(finished, out _), TaskScheduler.Default);
        }

        // On an ordered endpoint a Redeliver is a handback: the delivery is tried again in place, ahead of the next one. A handle that is
        // stopping hands the delivery back to its place in the queue instead, so that a consumer started later gets it again, in order.
        private async Task DeliverAsync(Envelope envelope, bool inPlace)
        {
            var queue = _transport.Queue(_endpoint.Queue);
            var delivery = envelope.Delivery;
            while (true)
            {
                _transport._delivered.AddOrUpdate(_endpoint.Queue, 1, (_, count) => count + 1);

                // A processor that throws must not lose the message: it goes back, as a transport that never settled it would. The call is
                // made inside the try so that a processor that throws before it returns a task is caught as well.
                Disposition disposition;
                try
                {
                    disposition = await _process(delivery, _abandon.Token);
                }
                catch (Exception)
                {
                    disposition = new Redeliver(TimeSpan.FromMilliseconds(10));
                }

                if (disposition is not Redeliver(var delay))
                {
                    _transport.Apply(_endpoint.Queue, delivery, disposition);
                    return;
                }

                var again = delivery with { DeliveryAttempt = delivery.DeliveryAttempt + 1 };
                if (_stop.IsCancellationRequested)
                {
                    queue.Return(envelope with { Delivery = again });
                    return;
                }

                if (!inPlace)
                {
                    _transport.Apply(_endpoint.Queue, delivery, disposition);
                    return;
                }

                try
                {
                    // Never a hot loop: a processor that hands a delivery back at once is tried again a moment later.
                    await Task.Delay(delay is { } wait && wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(1), _transport._time, _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    queue.Return(envelope with { Delivery = again });
                    return;
                }

                delivery = again;
            }
        }

        public Task PauseAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_open.Task.IsCompleted)
                    _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                _status = new ConsumerHandleStatus(ConsumerState.Paused, _transport._time.GetUtcNow());
            }

            return Task.CompletedTask;
        }

        public Task ResumeAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _open.TrySetResult();
                _status = new ConsumerHandleStatus(ConsumerState.Running, _transport._time.GetUtcNow());
            }

            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await _stop.CancelAsync();
            lock (_gate)
            {
                _open.TrySetResult();
                _status = new ConsumerHandleStatus(ConsumerState.Stopped, _transport._time.GetUtcNow());
            }

            // The dispatcher or the workers end first (they only wait on the token), and a delivery in flight is awaited through its own task,
            // so nothing is abandoned: whatever the processor hands back has been returned to the queue when this completes.
            await Task.WhenAll(_workers).WaitAsync(cancellationToken);
            while (true)
            {
                var running = _laneWork.Keys.ToArray();
                if (running.Length == 0)
                    break;

                await Task.WhenAll(running.Select(Settle)).WaitAsync(cancellationToken);
            }
        }

        public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

        private static async Task Settle(Task task)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static TaskCompletionSource Completed()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }
    }

    private sealed class ReplyChannel(ReplyAddress address, IConsumerHandle handle) : IReplyChannel
    {
        public ReplyAddress Address { get; } = address;

        public ValueTask DisposeAsync() => handle.DisposeAsync();
    }

    private sealed class Lease(InMemoryTransport transport, string queue, DeadLetteredMessage message) : IDeadLetterLease
    {
        public DeadLetteredMessage Message { get; } = message;

        public Task<Result<Unit, Error>> RemoveAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success<Unit, Error>(Unit.Value));

        public Task<Result<Unit, Error>> ReleaseAsync(CancellationToken cancellationToken)
        {
            transport.Dead(queue).Enqueue(Message);
            return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
        }
    }
}
