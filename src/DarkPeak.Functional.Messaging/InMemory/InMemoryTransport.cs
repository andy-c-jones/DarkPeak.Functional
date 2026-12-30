using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.InMemory;

/// <summary>
/// An in-process broker: the reference implementation of the transport SPI and the test double for applications that use the messaging
/// runtime. It implements every capability, including ordered consumers (one lane per ordering key, with a window of in-flight deliveries),
/// delayed delivery, pause and resume, a reply channel and a dead-letter queue, and it passes the same contract suite the real transports
/// must pass. It keeps everything in memory, so a message does not survive the process, and it does not share state between instances.
/// </summary>
public sealed class InMemoryTransport : IMessageTransport, IRequestReplyTransport, IDeadLetterTransport
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Channel<Delivery>> _queues = new();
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
    public int Pending(string queue) => Queue(queue).Reader.Count;

    /// <summary>Counts the dead letters of a queue.</summary>
    /// <param name="queue">The source queue name.</param>
    /// <returns>How many dead letters it has.</returns>
    public int DeadLetterCount(string queue) => Dead(queue).Count;

    /// <summary>Counts every delivery handed to a consumer of a queue, including redeliveries.</summary>
    /// <param name="queue">The queue name.</param>
    /// <returns>The number of deliveries.</returns>
    public int Delivered(string queue) => _delivered.GetValueOrDefault(queue);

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
                var message = deadLetter.Error.Message ?? "";
                Dead(queue).Enqueue(new DeadLetteredMessage
                {
                    Delivery = delivery,
                    OriginalQueue = queue,
                    Reason = deadLetter.Reason,
                    ErrorType = deadLetter.Error.GetType().Name,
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
            _ = Task.Delay(wait, _time).ContinueWith(_ => queue.Writer.TryWrite(delivery), TaskScheduler.Default);
        else
            queue.Writer.TryWrite(delivery);
    }

    private Channel<Delivery> Queue(string name) => _queues.GetOrAdd(name, _ => Channel.CreateUnbounded<Delivery>());

    private ConcurrentQueue<DeadLetteredMessage> Dead(string name) => _dead.GetOrAdd(name, _ => new());

    private sealed class Handle : IConsumerHandle
    {
        private readonly InMemoryTransport _transport;
        private readonly ConsumeEndpoint _endpoint;
        private readonly DeliveryProcessor _process;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _abandon = new();
        private readonly Lock _gate = new();
        private readonly ConcurrentDictionary<string, Channel<Delivery>> _lanes = new();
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

        // Unordered: any worker takes the next delivery. Not ReadAllAsync: once the handle is stopped a worker must not take
        // another delivery even when one is waiting, or a redelivery made during shutdown would spin forever.
        private async Task WorkAsync()
        {
            var reader = _transport.Queue(_endpoint.Queue).Reader;
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await _open.Task.WaitAsync(_stop.Token);
                    if (reader.TryRead(out var delivery))
                        await DeliverAsync(delivery, inPlace: false);
                    else
                        await reader.WaitToReadAsync(_stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        // Ordered: one lane per ordering key (the whole queue when there is none). A lane hands out its deliveries in publish
        // order and keeps up to MaxInFlightPerKey of them in the processor at once.
        private async Task DispatchAsync()
        {
            var reader = _transport.Queue(_endpoint.Queue).Reader;
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await _open.Task.WaitAsync(_stop.Token);
                    if (!reader.TryRead(out var delivery))
                    {
                        await reader.WaitToReadAsync(_stop.Token);
                        continue;
                    }

                    var lane = _lanes.GetOrAdd(delivery.OrderingKey ?? "", _ =>
                    {
                        var channel = Channel.CreateUnbounded<Delivery>();
                        Track(Task.Run(() => LaneAsync(channel.Reader)));
                        return channel;
                    });

                    lane.Writer.TryWrite(delivery);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task LaneAsync(ChannelReader<Delivery> lane)
        {
            // Not disposed: deliveries still in flight release it after the lane loop has ended. It holds no wait handle.
            var window = new SemaphoreSlim(Math.Max(1, _endpoint.MaxInFlightPerKey));
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await _open.Task.WaitAsync(_stop.Token);
                    var delivery = await lane.ReadAsync(_stop.Token);
                    await window.WaitAsync(_stop.Token);
                    await _slots.WaitAsync(_stop.Token);

                    // Started here, in order: the call reaches the processor before the next delivery of the key is read.
                    Track(DeliverInLaneAsync(delivery, window));
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task DeliverInLaneAsync(Delivery delivery, SemaphoreSlim window)
        {
            try
            {
                await DeliverAsync(delivery, inPlace: true);
            }
            finally
            {
                _slots.Release();
                window.Release();
            }
        }

        private void Track(Task task)
        {
            _laneWork[task] = 0;
            _ = task.ContinueWith(finished => _laneWork.TryRemove(finished, out _), TaskScheduler.Default);
        }

        // On an ordered endpoint a Redeliver is a handback: the delivery returns to its place in its lane, ahead of the next one.
        private async Task DeliverAsync(Delivery delivery, bool inPlace)
        {
            while (true)
            {
                _transport._delivered.AddOrUpdate(_endpoint.Queue, 1, (_, count) => count + 1);

                // A processor that throws must not lose the message: it goes back, as a transport that never settled it would.
                var disposition = await _process(delivery, _abandon.Token).ContinueWith(
                    task => task.IsCompletedSuccessfully ? task.Result : new Redeliver(TimeSpan.FromMilliseconds(10)),
                    TaskScheduler.Default);

                if (!inPlace || disposition is not Redeliver(var delay))
                {
                    _transport.Apply(_endpoint.Queue, delivery, disposition);
                    return;
                }

                if (delay is { } wait && wait > TimeSpan.Zero)
                    await Task.Delay(wait, _transport._time, _stop.Token);

                delivery = delivery with { DeliveryAttempt = delivery.DeliveryAttempt + 1 };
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

            // Lane workers are tracked too and a delivery in flight is awaited through its own task: nothing is abandoned.
            while (true)
            {
                var running = _laneWork.Keys.ToArray();
                if (running.Length == 0)
                    break;

                await Task.WhenAll(running.Select(Settle)).WaitAsync(cancellationToken);
            }

            await Task.WhenAll(_workers).WaitAsync(cancellationToken);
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
