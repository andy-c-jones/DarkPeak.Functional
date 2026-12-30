using System.Globalization;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

internal sealed class SqsContext(IAmazonSQS sqs, SqsOptions options, TimeProvider time, ILogger logger, SqsQueues queues)
{
    public IAmazonSQS Sqs { get; } = sqs;

    public SqsOptions Options { get; } = options;

    public TimeProvider Time { get; } = time;

    public ILogger Logger { get; } = logger;

    public SqsQueues Queues { get; } = queues;
}

// One running consumer of one queue. It receives with a few long-polling loops, keeps every message it has received invisible to others for
// as long as it needs them, hands them to the processor within the endpoint's concurrency (and, on a FIFO queue, per ordering key in publish
// order), and applies the disposition: delete for Acknowledge, a visibility change for Redeliver, a confirmed copy to the dead-letter queue and
// then a delete for DeadLetter. Settlement never republishes, so a message keeps its place in its group and its receive count.
internal sealed class SqsConsumer : IConsumerHandle
{
    private const int MaxReceive = 10;
    private const int MaxMessageAttributes = 10;
    private const int CopyAttempts = 3;
    private const string OverdueReason = "extension overdue";
    private const string LimitReason = "visibility limit";
    private static readonly TimeSpan MaxVisibility = TimeSpan.FromHours(12);
    private static readonly TimeSpan HandbackDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinCallBound = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan MaxMargin = TimeSpan.FromSeconds(1);

    private readonly SqsContext _context;
    private readonly ConsumeEndpoint _endpoint;
    private readonly DeliveryProcessor _process;
    private readonly SqsQueue _queue;
    private readonly SqsQueue? _deadLetters;
    private readonly TimeSpan _pollWait;
    private readonly bool _ordered;
    private readonly int _window;
    private readonly int _slots;
    private readonly int _limit;

    // How long before the broker would hand a message to someone else the consumer stops answering for it. It cannot know how long the
    // receive response took to arrive, and the processor must be told to abandon a message before another consumer can have it.
    private readonly TimeSpan _margin;

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _receiveCts = new();
    private readonly CancellationTokenSource _abandonCts = new();
    private readonly CancellationTokenSource _heartbeatCts = new();
    private readonly SqsBatcher<Entry> _deletes;
    private readonly SqsBatcher<VisibilityChange> _visibility;
    private readonly Queue<Entry> _held = new();
    private readonly Queue<Lane> _ready = new();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly HashSet<Entry> _alive = [];

    private TaskCompletionSource _changed = NewSignal();
    private ConsumerHandleStatus _status;
    private Task[] _loops = [];
    private Task _heartbeat = Task.CompletedTask;
    private Task? _stopTask;
    private bool _paused;
    private bool _stopping;
    private bool _dispatching;
    private int _outstanding;
    private int _reserved;
    private int _running;

    public SqsConsumer(
        SqsContext context, ConsumeEndpoint endpoint, DeliveryProcessor process, SqsQueue queue, SqsQueue? deadLetters, TimeSpan pollWait)
    {
        _context = context;
        _endpoint = endpoint;
        _process = process;
        _queue = queue;
        _deadLetters = deadLetters;
        _pollWait = pollWait;
        _ordered = endpoint.Ordered;
        _window = Math.Max(1, endpoint.MaxInFlightPerKey);
        _slots = Math.Max(1, endpoint.MaxConcurrency);
        _margin = TimeSpan.FromTicks(Math.Min(MaxMargin.Ticks, context.Options.VisibilityTimeout.Ticks / 10));

        // An ordered endpoint receives ahead of its free slots, because a FIFO queue hands out the next messages of a group together and
        // the ones that wait for their window must not keep the other groups from being received.
        _limit = _ordered ? _slots + MaxReceive : _slots;
        _status = new ConsumerHandleStatus(ConsumerState.Running, context.Time.GetUtcNow());
        _deletes = new SqsBatcher<Entry>(FlushDeletesAsync);
        _visibility = new SqsBatcher<VisibilityChange>(FlushVisibilityAsync);
    }

    public ConsumerHandleStatus Status => Volatile.Read(ref _status);

    public void Start()
    {
        // The heartbeat comes every third of the timeout, so that a renewal that fails once is tried again before the message becomes visible.
        // Its first round is due one period after the consumer started, not one period after its loop got a thread: a loop that starts late
        // would otherwise miss the first renewal of a message by as long as it was late.
        var period = TimeSpan.FromTicks(_context.Options.VisibilityTimeout.Ticks / 3);
        var firstRound = Deadline(_context.Time.GetTimestamp(), period);

        // The loops share the work of keeping the slots busy. An ordered endpoint receives ahead of its slots, but a FIFO queue hands the
        // next messages of a group out together only to the receive that asks for them, so it takes as many loops as its slots need, not more.
        var loops = Math.Clamp((_slots + MaxReceive - 1) / MaxReceive, 1, 16);
        _loops = [.. Enumerable.Range(0, loops).Select(_ => Task.Run(() => ReceiveLoopAsync(_receiveCts.Token)))];
        _heartbeat = Task.Run(() => HeartbeatLoopAsync(period, firstRound, _heartbeatCts.Token));
        SqsLog.ConsumerStarted(_context.Logger, _queue.Name, _slots, _ordered);
    }

    public Task PauseAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_stopping)
                return Task.CompletedTask;

            _paused = true;
            SetStatus(ConsumerState.Paused, null);
            Notify();
        }

        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_stopping)
                return Task.CompletedTask;

            _paused = false;
            SetStatus(ConsumerState.Running, null);
            Notify();
        }

        Dispatch();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task stopping;
        lock (_gate)
            stopping = _stopTask ??= StopCoreAsync();

        try
        {
            await stopping.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller stops waiting: the processors are told to abandon what they hold, and get a moment to give it back.
            await _abandonCts.CancelAsync();
            try
            {
                await stopping.WaitAsync(StopGrace, _context.Time);
            }
            catch (Exception)
            {
                int abandoned;
                lock (_gate)
                    abandoned = _outstanding;

                if (abandoned > 0)
                    SqsLog.StopAbandoned(_context.Logger, _queue.Name, abandoned);
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    private async Task StopCoreAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            Notify();
        }

        await _receiveCts.CancelAsync();
        try
        {
            await Task.WhenAll(_loops);
        }
        catch (Exception)
        {
        }

        await HandBackAsync(TakeHeld());
        await UntilAsync(() => _outstanding == 0, CancellationToken.None);

        await _heartbeatCts.CancelAsync();
        await _heartbeat;
        await _deletes.CompleteAsync();
        await _visibility.CompleteAsync();

        lock (_gate)
            SetStatus(ConsumerState.Stopped, null);

        _receiveCts.Dispose();
        _heartbeatCts.Dispose();
        SqsLog.ConsumerStopped(_context.Logger, _queue.Name);
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        var failures = 0;
        string? attemptId = null;
        while (!token.IsCancellationRequested)
        {
            int reserved;
            try
            {
                reserved = await ReserveAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            ReceiveMessageResponse? response = null;
            Exception? failure = null;
            try
            {
                // A FIFO receive that is repeated with the same attempt id returns the messages the first one took, so a response that
                // was lost does not hide the messages of a group from everyone for a whole visibility timeout.
                if (_queue.Fifo)
                    attemptId ??= Guid.NewGuid().ToString("N");

                response = await _context.Sqs.ReceiveMessageAsync(
                    new ReceiveMessageRequest
                    {
                        QueueUrl = _queue.Url,
                        MaxNumberOfMessages = reserved,
                        WaitTimeSeconds = (int)_pollWait.TotalSeconds,
                        VisibilityTimeout = (int)Math.Ceiling(_context.Options.VisibilityTimeout.TotalSeconds),
                        MessageSystemAttributeNames = ["All"],
                        MessageAttributeNames = ["All"],
                        ReceiveRequestAttemptId = attemptId,
                    },
                    token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Unreserve(reserved);
                return;
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            if (failure is not null)
            {
                Unreserve(reserved);
                failures++;
                if (!await BackOffAsync(failure, failures, token))
                    return;

                continue;
            }

            failures = 0;
            attemptId = null;
            Recovered();
            Accept(response?.Messages ?? [], reserved);
        }
    }

    private async Task<int> ReserveAsync(CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (!_paused && !_stopping)
                {
                    var free = _limit - _outstanding - _reserved;
                    if (free > 0)
                    {
                        var count = Math.Min(free, MaxReceive);
                        _reserved += count;
                        return count;
                    }
                }

                changed = _changed.Task;
            }

            await changed.WaitAsync(token);
        }
    }

    private void Unreserve(int count)
    {
        lock (_gate)
        {
            _reserved -= count;
            Notify();
        }
    }

    private void Accept(IReadOnlyList<Message> messages, int reserved)
    {
        List<Entry>? handBack = null;
        var now = _context.Time.GetUtcNow();
        var stamp = _context.Time.GetTimestamp();
        var entries = new List<Entry>(messages.Count);
        HashSet<string>? skipped = null;
        foreach (var message in messages)
        {
            // Behind a message that was left with the broker the rest of its group is left too: the broker hands them out again in their
            // order when their visibility runs out, whereas a message delivered now would overtake the one that was skipped.
            var group = _ordered ? GroupOf(message) : string.Empty;
            if (skipped is not null && skipped.Contains(group))
                continue;

            try
            {
                entries.Add(CreateEntry(message, now, stamp));
            }
            catch (Exception exception)
            {
                // Whatever is wrong with one message, the receive loop must go on: the message stays with the broker, hidden until its
                // visibility runs out and received again, and in the end moved to the dead-letter queue by the redrive policy.
                if (_ordered)
                    (skipped ??= []).Add(group);

                SqsLog.MessageSkipped(_context.Logger, _queue.Name, exception.GetType().Name);
            }
        }

        lock (_gate)
        {
            _reserved -= reserved;
            foreach (var entry in entries)
            {
                _outstanding++;
                _alive.Add(entry);
                if (_stopping)
                {
                    entry.State = EntryState.Settling;
                    (handBack ??= []).Add(entry);
                }
                else if (_ordered)
                {
                    var lane = LaneOf(entry.Key);
                    lane.Held.Enqueue(entry);
                    Ready(lane);
                }
                else
                {
                    _held.Enqueue(entry);
                }
            }

            Notify();
        }

        if (handBack is not null)
            _ = HandBackAsync(handBack);

        Dispatch();
    }

    // The group the broker keeps the message in, which is what it hands out in order. The message's own ordering key is not used because reading
    // it is what may have failed.
    private static string GroupOf(Message message) =>
        message.Attributes is { } attributes && attributes.TryGetValue("MessageGroupId", out var group) ? group : string.Empty;

    private Entry CreateEntry(Message message, DateTimeOffset now, long stamp)
    {
        var delivery = SqsEnvelope.Unpack(message, _queue.Name, out var unreadable);
        if (unreadable)
            SqsLog.EnvelopeUnreadable(_context.Logger, _queue.Name, message.MessageId ?? string.Empty);

        // The broker hides the message for the visibility timeout from the moment it answered the receive, which is no later than now.
        return new Entry(
            message,
            delivery,
            _ordered ? delivery.OrderingKey ?? string.Empty : string.Empty,
            now,
            Deadline(stamp, _context.Options.VisibilityTimeout - _margin))
        {
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_abandonCts.Token),
        };
    }

    private long Deadline(long from, TimeSpan span) => from + (long)(span.TotalSeconds * _context.Time.TimestampFrequency);

    // Called with the gate held.
    private Lane LaneOf(string key)
    {
        if (!_lanes.TryGetValue(key, out var lane))
            _lanes[key] = lane = new Lane(key);

        return lane;
    }

    // Called with the gate held.
    private void Ready(Lane lane)
    {
        if (lane.Queued || lane.Held.Count == 0)
            return;

        lane.Queued = true;
        _ready.Enqueue(lane);
    }

    // Called with the gate held.
    private void Retire(Lane lane)
    {
        if (lane.Held.Count == 0 && lane.InFlight == 0 && _lanes.TryGetValue(lane.Key, out var current) && ReferenceEquals(current, lane))
            _lanes.Remove(lane.Key);
    }

    // Dispatching is single-file, so that deliveries of a key enter the processor in the order they were taken. A caller that finds a pass
    // in progress leaves its work to that pass, which looks at the state again under the gate before it stops.
    private void Dispatch()
    {
        lock (_gate)
        {
            if (_dispatching)
                return;

            _dispatching = true;
        }

        try
        {
            while (true)
            {
                List<Entry> batch;
                lock (_gate)
                {
                    batch = TakeDispatchable();
                    if (batch.Count == 0)
                    {
                        _dispatching = false;
                        return;
                    }
                }

                foreach (var entry in batch)
                    Start(entry);
            }
        }
        catch
        {
            lock (_gate)
                _dispatching = false;

            throw;
        }
    }

    // Called with the gate held.
    private List<Entry> TakeDispatchable()
    {
        var taken = new List<Entry>();
        if (_paused || _stopping)
            return taken;

        if (!_ordered)
        {
            while (_running < _slots && _held.TryDequeue(out var entry))
            {
                if (entry.State != EntryState.Held)
                    continue;

                entry.State = EntryState.Processing;
                _running++;
                taken.Add(entry);
            }

            return taken;
        }

        while (_running < _slots && _ready.TryDequeue(out var lane))
        {
            lane.Queued = false;
            if (lane.InFlight >= _window)
                continue;

            Entry? next = null;
            while (lane.Held.TryDequeue(out var candidate))
            {
                if (candidate.State == EntryState.Held)
                {
                    next = candidate;
                    break;
                }
            }

            if (next is null)
            {
                Retire(lane);
                continue;
            }

            next.State = EntryState.Processing;
            next.Lane = lane;
            lane.InFlight++;
            _running++;
            taken.Add(next);
            Ready(lane);
        }

        return taken;
    }

    private void Start(Entry entry)
    {
        // An ordered endpoint calls the processor here and now, so that the call (not its completion) happens in publish order.
        _ = _ordered ? RunAsync(entry) : Task.Run(() => RunAsync(entry));
    }

    private async Task RunAsync(Entry entry)
    {
        Disposition? disposition = null;
        try
        {
            disposition = await _process(entry.Delivery, entry.Cts.Token).ConfigureAwait(false);
            if (disposition is null)
                SqsLog.ProcessorFailed(_context.Logger, _queue.Name, entry.Delivery.MessageId, "NullDisposition");
        }
        catch (Exception exception)
        {
            if (!entry.Cts.IsCancellationRequested)
                SqsLog.ProcessorFailed(_context.Logger, _queue.Name, entry.Delivery.MessageId, exception.GetType().Name);
        }

        // A processor that threw, or answered nothing, must not lose the message: it goes back, at once when it was told to abandon it.
        disposition ??= new Redeliver(entry.Cts.IsCancellationRequested ? null : HandbackDelay);

        List<Entry>? tail = null;
        lock (_gate)
        {
            entry.State = EntryState.Settling;
            _running--;

            // A message that goes back takes the messages of its key that were received behind it along, so that all of them come back
            // in publish order ahead of anything the broker still holds, rather than the held ones being processed before it returns.
            // A message that was given up has already sent them back, and what waits now was received after it was.
            if (disposition is Redeliver && !entry.Lost && entry.Lane is { } lane)
                tail = DrainHeld(lane);

            Notify();
        }

        if (tail is not null)
            _ = HandBackAsync(tail);

        Dispatch();
        await SettleAsync(entry, disposition);
    }

    // Called with the gate held.
    private List<Entry>? DrainHeld(Lane lane)
    {
        List<Entry>? drained = null;
        while (lane.Held.TryDequeue(out var held))
        {
            if (held.State != EntryState.Held)
                continue;

            held.State = EntryState.Settling;
            (drained ??= []).Add(held);
        }

        return drained;
    }

    // Called with the gate held. Takes the held entries that were received after the given one and leaves the ones ahead of it in place.
    private static List<Entry>? DrainHeldAfter(Lane lane, Entry after)
    {
        List<Entry>? drained = null;
        var ahead = new Queue<Entry>();
        var reached = false;
        while (lane.Held.TryDequeue(out var held))
        {
            if (ReferenceEquals(held, after))
            {
                reached = true;
            }
            else if (held.State != EntryState.Held)
            {
                continue;
            }
            else if (reached)
            {
                held.State = EntryState.Settling;
                (drained ??= []).Add(held);
            }
            else
            {
                ahead.Enqueue(held);
            }
        }

        foreach (var held in ahead)
            lane.Held.Enqueue(held);

        return drained;
    }

    private async Task SettleAsync(Entry entry, Disposition disposition)
    {
        // Whether the broker confirmed the settlement. A message that is lost, or whose settlement was not confirmed, comes back by itself
        // when its visibility runs out, so it is not settled as far as the order of its key is concerned.
        var confirmed = false;
        try
        {
            if (GiveUp(entry))
                return;

            switch (disposition)
            {
                case Acknowledge:
                    confirmed = await AcknowledgeAsync(entry);
                    break;
                case Redeliver redeliver:
                    confirmed = await RedeliverAsync(entry, redeliver.Delay);
                    break;
                case DeadLetter deadLetter:
                    confirmed = await DeadLetterAsync(entry, deadLetter);
                    break;
            }
        }
        catch (Exception exception)
        {
            SqsLog.SettlementFailed(_context.Logger, _queue.Name, "Settle", SqsErrors.CodeOf(exception));
        }
        finally
        {
            Complete(entry, confirmed);
        }
    }

    // Whether the message can no longer be settled: it was given up, or the moment up to which the broker is known to hide it has passed
    // without a renewal it confirmed, so that someone else may hold it by now and a delete, a copy to the dead-letter queue or a visibility
    // change from here would be a stale settlement. The heartbeat gives such a message up on its own, this covers an answer that comes first.
    private bool GiveUp(Entry entry)
    {
        List<Entry>? tail = null;
        lock (_gate)
        {
            if (entry.Lost)
                return true;

            if (_context.Time.GetTimestamp() < entry.HeldUntil)
                return false;

            entry.Lost = true;
            entry.KeepAlive = false;

            // The messages of its key that wait behind it must not be processed ahead of it, now that it goes back to the broker.
            if (entry.Lane is { } lane)
                tail = DrainHeld(lane);
        }

        SqsLog.DeliveryLost(_context.Logger, _queue.Name, entry.Delivery.MessageId, ReasonOverdue(entry));
        if (tail is not null)
            _ = HandBackAsync(tail);

        return true;
    }

    private async Task<bool> AcknowledgeAsync(Entry entry)
    {
        var outcome = await _deletes.SubmitAsync(entry);
        if (outcome == SettleOutcome.Retry)
            outcome = await _deletes.SubmitAsync(entry);

        if (outcome == SettleOutcome.Done)
            return true;

        SqsLog.SettlementFailed(_context.Logger, _queue.Name, "DeleteMessage", outcome == SettleOutcome.Gone ? "RECEIPT_GONE" : "FAILED");
        return false;
    }

    private async Task<bool> RedeliverAsync(Entry entry, TimeSpan? delay)
    {
        entry.KeepAlive = false;
        var change = new VisibilityChange(entry, VisibilitySeconds(entry, delay));
        var outcome = await _visibility.SubmitAsync(change);
        if (outcome == SettleOutcome.Retry)
            outcome = await _visibility.SubmitAsync(change);

        if (outcome == SettleOutcome.Done)
            return true;

        SqsLog.SettlementFailed(_context.Logger, _queue.Name, "ChangeMessageVisibility", outcome == SettleOutcome.Gone ? "RECEIPT_GONE" : "FAILED");
        return false;
    }

    private async Task<bool> DeadLetterAsync(Entry entry, DeadLetter deadLetter)
    {
        // A reply queue has no dead-letter queue: a reply that is dead-lettered is dropped.
        if (_deadLetters is not { } target)
        {
            SqsLog.DeadLetterDropped(_context.Logger, _queue.Name);
            return await AcknowledgeAsync(entry);
        }

        var request = BuildDeadLetterCopy(entry, deadLetter, target);
        var code = SqsErrors.ServiceFailure;
        var copied = false;
        for (var attempt = 1; attempt <= CopyAttempts && !copied; attempt++)
        {
            try
            {
                await _context.Sqs.SendMessageAsync(request, _abandonCts.Token);
                copied = true;
            }
            catch (OperationCanceledException) when (_abandonCts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                code = SqsErrors.CodeOf(exception);
            }
        }

        if (!copied)
        {
            // The original stays on the queue, and stops being extended, so it becomes visible and is dead-lettered again: a copy that
            // is not confirmed is never followed by a delete.
            entry.KeepAlive = false;
            SqsLog.DeadLetterCopyFailed(_context.Logger, _queue.Name, entry.Delivery.MessageId, code);
            return false;
        }

        SqsLog.DeadLettered(_context.Logger, _queue.Name, entry.Delivery.MessageId, target.Name);
        return await AcknowledgeAsync(entry);
    }

    private SendMessageRequest BuildDeadLetterCopy(Entry entry, DeadLetter deadLetter, SqsQueue target)
    {
        var raw = entry.Raw;
        var body = raw.Body ?? string.Empty;
        var limit = _context.Options.MaxMessageBytes;
        var attempt = entry.Delivery.DeliveryAttempt;
        var now = _context.Time.GetUtcNow();

        // The marker is read by people and tools that are not the consumer, so it names the failure underneath a Transient or Permanent
        // wrapper and says nothing an unexpected exception's message could leak.
        var error = deadLetter.Error.Cause().ForTheWire();
        var attributes = CopyAttributes(raw, SqsEnvelope.WriteDeadLetter(deadLetter.Reason, error.GetType().Name, error.Message, _queue.Name, attempt, now));

        // A copy that SQS refuses is never confirmed, so a message that leaves no room for the whole marker gets a shorter one, or none,
        // instead of coming back to be dead-lettered again and again. The limit is the transport's own: a foreign message that is beyond
        // it says nothing about what the broker accepts, so its copy keeps the whole marker.
        if (SqsEnvelope.SizeOf(body, attributes) > limit && SqsEnvelope.SizeOf(body, CopyAttributes(raw, null)) <= limit)
        {
            attributes = CopyAttributes(raw, SqsEnvelope.WriteShortDeadLetter(deadLetter.Reason, _queue.Name, attempt, now));
            if (SqsEnvelope.SizeOf(body, attributes) > limit)
                attributes = CopyAttributes(raw, null);
        }

        var request = new SendMessageRequest { QueueUrl = target.Url, MessageBody = raw.Body, MessageAttributes = attributes };
        if (target.Fifo)
        {
            var group = raw.Attributes is { } system && system.TryGetValue("MessageGroupId", out var id)
                ? id
                : SqsEnvelope.BrokerId(entry.Key.Length > 0 ? entry.Key : entry.Delivery.MessageId);

            request.MessageGroupId = group;
            request.MessageDeduplicationId = SqsEnvelope.DeadLetterDeduplicationId(entry.Delivery.MessageId, SqsEnvelope.ReplayCount(entry.Delivery.Headers));
        }

        return request;
    }

    // The attributes of a copy: the marker, when there is one, and then the attributes of the original. SQS accepts ten message attributes
    // and the marker takes one, so a foreign message that used all ten loses its last attribute instead of failing to be dead-lettered for
    // ever. Ours are copied first.
    private static Dictionary<string, MessageAttributeValue> CopyAttributes(Message raw, string? marker)
    {
        var attributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal);
        if (marker is not null)
            attributes[SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(marker);

        if (raw.MessageAttributes is { } original)
        {
            foreach (var (name, value) in original.OrderBy(static pair => pair.Key.StartsWith("darkpeak-", StringComparison.Ordinal) ? 0 : 1))
            {
                if (attributes.Count >= MaxMessageAttributes)
                    break;

                attributes.TryAdd(name, Clone(value));
            }
        }

        return attributes;
    }

    private static MessageAttributeValue Clone(MessageAttributeValue value) => new()
    {
        DataType = value.DataType,
        StringValue = value.StringValue,
        BinaryValue = value.BinaryValue is { } binary ? new MemoryStream(binary.ToArray()) : null,
    };

    private int VisibilitySeconds(Entry entry, TimeSpan? delay)
    {
        if (delay is not { } wait || wait <= TimeSpan.Zero)
            return 0;

        var elapsed = _context.Time.GetUtcNow() - entry.ReceivedAt;
        var cap = (int)Math.Max(0, (MaxVisibility - elapsed).TotalSeconds - 1);
        return Math.Min((int)Math.Ceiling(wait.TotalSeconds), cap);
    }

    private void Complete(Entry entry, bool confirmed = true)
    {
        List<Entry>? tail = null;
        lock (_gate)
        {
            if (entry.State == EntryState.Done)
                return;

            // A message whose settlement was not confirmed comes back when its visibility runs out, so the messages of its key that wait
            // behind it go back too, before the freed window lets the processor have them ahead of it. A message that was lost has already
            // sent them back, and what waits now was received after it was.
            if (!confirmed && !entry.Lost && entry.Lane is { } own)
                tail = DrainHeld(own);

            entry.State = EntryState.Done;
            _alive.Remove(entry);
            _outstanding--;
            if (entry.Lane is { } lane)
            {
                lane.InFlight--;
                Ready(lane);
                Retire(lane);
            }

            Notify();
        }

        entry.Cts.Dispose();
        if (tail is not null)
            _ = HandBackAsync(tail);

        Dispatch();
    }

    // Everything that was received and never handed to the processor goes back, last message first.
    private List<Entry> TakeHeld()
    {
        var taken = new List<Entry>();
        lock (_gate)
        {
            if (_ordered)
            {
                foreach (var lane in _lanes.Values.ToArray())
                    taken.AddRange(DrainHeld(lane) ?? []);

                _ready.Clear();
            }
            else
            {
                while (_held.TryDequeue(out var entry))
                {
                    if (entry.State != EntryState.Held)
                        continue;

                    entry.State = EntryState.Settling;
                    taken.Add(entry);
                }
            }
        }

        return taken;
    }

    private async Task HandBackAsync(IReadOnlyList<Entry> entries)
    {
        if (entries.Count == 0)
            return;

        var tasks = new List<Task>(entries.Count);
        for (var i = entries.Count - 1; i >= 0; i--)
            tasks.Add(HandBackOneAsync(entries[i]));

        await Task.WhenAll(tasks);
        SqsLog.HandedBack(_context.Logger, _queue.Name, entries.Count);
    }

    private async Task HandBackOneAsync(Entry entry)
    {
        try
        {
            entry.KeepAlive = false;
            var change = new VisibilityChange(entry, 0);
            var outcome = await _visibility.SubmitAsync(change);
            if (outcome == SettleOutcome.Retry)
                await _visibility.SubmitAsync(change);
        }
        finally
        {
            Complete(entry);
        }
    }

    // Keeps the messages the consumer holds hidden from the other consumers, and gives up the ones it can no longer vouch for. The broker
    // hands a message to someone else when its visibility runs out, and only a renewal it confirmed moves that moment, so a message whose
    // renewals keep failing is given up when the last confirmed deadline passes: its processor is told to abandon it, the messages of its
    // key that wait behind it go back, and nothing is settled for it, because whoever holds it now is the one that settles it.
    private async Task HeartbeatLoopAsync(TimeSpan period, long round, CancellationToken token)
    {
        var time = _context.Time;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var wait = time.GetElapsedTime(time.GetTimestamp(), Math.Min(round, EarliestDeadline()));
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, time, token);

                var now = time.GetTimestamp();
                ExpireOverdue(now);
                if (now < round)
                    continue;

                // The next round keeps the rhythm, unless this one came more than a period late, as after the machine slept.
                round = time.GetElapsedTime(round, now) < period ? Deadline(round, period) : Deadline(now, period);
                await ExtendAsync(period, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Called with the gate held. The messages the heartbeat answers for: received, not handed back, and not given up yet.
    private static bool Holding(Entry entry) => entry.KeepAlive && !entry.Lost && entry.State is EntryState.Held or EntryState.Processing;

    private static string ReasonOverdue(Entry entry) => entry.AtLimit ? LimitReason : OverdueReason;

    // The earliest moment at which a message the heartbeat answers for stops being hidden, if nothing renews it.
    private long EarliestDeadline()
    {
        var earliest = long.MaxValue;
        lock (_gate)
        {
            foreach (var entry in _alive)
            {
                if (Holding(entry))
                    earliest = Math.Min(earliest, entry.HeldUntil);
            }
        }

        return earliest;
    }

    private void ExpireOverdue(long now)
    {
        List<Entry>? overdue = null;
        lock (_gate)
        {
            foreach (var entry in _alive)
            {
                if (Holding(entry) && now >= entry.HeldUntil)
                    (overdue ??= []).Add(entry);
            }
        }

        foreach (var entry in overdue ?? [])
            MarkLost(entry, ReasonOverdue(entry));
    }

    private async Task ExtendAsync(TimeSpan period, CancellationToken token)
    {
        List<Entry> snapshot;
        lock (_gate)
            snapshot = [.. _alive.Where(static entry => entry.KeepAlive && entry.State != EntryState.Done)];

        if (snapshot.Count == 0)
            return;

        var now = _context.Time.GetUtcNow();
        var visibility = (int)Math.Ceiling(_context.Options.VisibilityTimeout.TotalSeconds);
        var due = new List<(Entry Entry, int Seconds)>(snapshot.Count);
        foreach (var entry in snapshot)
        {
            // SQS never lets a message stay invisible for more than 12 hours from the receive; past that it cannot be held any more.
            var remaining = (int)(MaxVisibility - (now - entry.ReceivedAt)).TotalSeconds - 1;
            if (remaining <= 1)
                MarkLost(entry, LimitReason);
            else
                due.Add((entry, Math.Min(visibility, remaining)));
        }

        foreach (var chunk in due.Chunk(MaxReceive))
        {
            // What the call before this one left overdue is given up first, and what was given up is not asked for.
            ExpireOverdue(_context.Time.GetTimestamp());
            await ExtendChunkAsync([.. chunk.Where(static item => !item.Entry.Lost)], visibility, period, token);
        }
    }

    private async Task ExtendChunkAsync((Entry Entry, int Seconds)[] items, int visibility, TimeSpan period, CancellationToken token)
    {
        if (items.Length == 0)
            return;

        var time = _context.Time;

        // A renewal counts from the moment the request was sent, because the broker takes it some time after that and never before.
        var sent = time.GetTimestamp();

        // A call that outlasts the earliest deadline would keep the heartbeat from giving up what it can no longer vouch for, and one that
        // outlasts a period from trying again, so neither is waited for.
        var earliest = EarliestDeadline();
        var bound = earliest == long.MaxValue ? period : TimeSpan.FromTicks(Math.Min(period.Ticks, time.GetElapsedTime(sent, earliest).Ticks));
        using var timeout = new CancellationTokenSource(bound < MinCallBound ? MinCallBound : bound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            var response = await _context.Sqs.ChangeMessageVisibilityBatchAsync(
                new ChangeMessageVisibilityBatchRequest
                {
                    QueueUrl = _queue.Url,
                    Entries =
                    [
                        .. items.Select((item, index) => new ChangeMessageVisibilityBatchRequestEntry
                        {
                            Id = index.ToString(CultureInfo.InvariantCulture),
                            ReceiptHandle = item.Entry.Receipt,
                            VisibilityTimeout = item.Seconds,
                        }),
                    ],
                },
                linked.Token);

            foreach (var renewed in response.Successful ?? [])
            {
                if (int.TryParse(renewed.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < items.Length)
                {
                    var (entry, seconds) = items[index];
                    entry.Renew(Deadline(sent, TimeSpan.FromSeconds(seconds) - _margin), atLimit: seconds < visibility);
                }
            }

            foreach (var failed in response.Failed ?? [])
            {
                if (!int.TryParse(failed.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= items.Length)
                    continue;

                if (SqsErrors.Classify(failed) == SettleOutcome.Gone)
                    MarkLost(items[index].Entry, "receipt expired");
                else
                    SqsLog.VisibilityExtensionFailed(_context.Logger, _queue.Name, failed.Code ?? SqsErrors.ServiceFailure);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            SqsLog.VisibilityExtensionFailed(_context.Logger, _queue.Name, timeout.IsCancellationRequested ? SqsErrors.TimedOut : SqsErrors.CodeOf(exception));
        }
    }

    private void MarkLost(Entry entry, string reason)
    {
        var cancel = false;
        var release = false;
        List<Entry>? tail = null;
        lock (_gate)
        {
            if (entry.Lost)
                return;

            switch (entry.State)
            {
                case EntryState.Held:
                    entry.Lost = true;
                    entry.State = EntryState.Done;
                    _alive.Remove(entry);
                    _outstanding--;
                    release = true;

                    // It is visible on the queue again, and is received again ahead of what was received after it: those messages go back
                    // so that the processor does not have them first.
                    if (_ordered && _lanes.TryGetValue(entry.Key, out var held))
                        tail = DrainHeldAfter(held, entry);

                    Notify();
                    break;
                case EntryState.Processing:
                    entry.Lost = true;
                    entry.KeepAlive = false;
                    cancel = true;

                    // The messages behind it must not wait for a processor that may never answer, because the group stays locked for
                    // as long as the broker is told they are in flight, and this one can only come back once they are not.
                    if (entry.Lane is { } lane)
                        tail = DrainHeld(lane);

                    break;
                default:
                    return;
            }
        }

        SqsLog.DeliveryLost(_context.Logger, _queue.Name, entry.Delivery.MessageId, reason);
        if (tail is not null)
            _ = HandBackAsync(tail);

        if (release)
        {
            entry.Cts.Dispose();
            return;
        }

        if (cancel)
        {
            // On the thread pool, because a processor that honours the cancellation continues inside the call that cancels it, and what
            // follows must not run on the heartbeat that keeps every other message alive.
            _ = Task.Run(() => Abandon(entry));
        }
    }

    private static void Abandon(Entry entry)
    {
        try
        {
            entry.Cts.Cancel();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or AggregateException)
        {
        }
    }

    private async Task<SettleOutcome[]> FlushDeletesAsync(IReadOnlyList<Entry> entries)
    {
        try
        {
            var response = await _context.Sqs.DeleteMessageBatchAsync(
                new DeleteMessageBatchRequest
                {
                    QueueUrl = _queue.Url,
                    Entries =
                    [
                        .. entries.Select((entry, index) => new DeleteMessageBatchRequestEntry
                        {
                            Id = index.ToString(CultureInfo.InvariantCulture),
                            ReceiptHandle = entry.Receipt,
                        }),
                    ],
                },
                CancellationToken.None);

            return Outcomes(entries.Count, response.Successful?.Select(static item => item.Id), response.Failed);
        }
        catch (Exception exception)
        {
            SqsLog.SettlementFailed(_context.Logger, _queue.Name, "DeleteMessageBatch", SqsErrors.CodeOf(exception));
            return Outcomes(entries.Count, null, null);
        }
    }

    private async Task<SettleOutcome[]> FlushVisibilityAsync(IReadOnlyList<VisibilityChange> changes)
    {
        try
        {
            var response = await _context.Sqs.ChangeMessageVisibilityBatchAsync(
                new ChangeMessageVisibilityBatchRequest
                {
                    QueueUrl = _queue.Url,
                    Entries =
                    [
                        .. changes.Select((change, index) => new ChangeMessageVisibilityBatchRequestEntry
                        {
                            Id = index.ToString(CultureInfo.InvariantCulture),
                            ReceiptHandle = change.Entry.Receipt,
                            VisibilityTimeout = change.Seconds,
                        }),
                    ],
                },
                CancellationToken.None);

            return Outcomes(changes.Count, response.Successful?.Select(static item => item.Id), response.Failed);
        }
        catch (Exception exception)
        {
            SqsLog.SettlementFailed(_context.Logger, _queue.Name, "ChangeMessageVisibilityBatch", SqsErrors.CodeOf(exception));
            return Outcomes(changes.Count, null, null);
        }
    }

    // An entry that the response does not list as successful has not been settled, so it is a failure to retry.
    private static SettleOutcome[] Outcomes(int count, IEnumerable<string>? successful, List<BatchResultErrorEntry>? failed)
    {
        var outcomes = new SettleOutcome[count];
        Array.Fill(outcomes, SettleOutcome.Retry);
        foreach (var id in successful ?? [])
        {
            if (int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < count)
                outcomes[index] = SettleOutcome.Done;
        }

        foreach (var entry in failed ?? [])
        {
            if (int.TryParse(entry.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < count)
                outcomes[index] = SqsErrors.Classify(entry) is var outcome and not SettleOutcome.Done ? outcome : SettleOutcome.Retry;
        }

        return outcomes;
    }

    private async Task<bool> BackOffAsync(Exception exception, int failures, CancellationToken token)
    {
        var code = SqsErrors.CodeOf(exception);
        var unrecoverable = SqsErrors.IsQueueMissing(exception) || SqsErrors.IsAccessDenied(exception);
        var delay = unrecoverable
            ? TimeSpan.FromSeconds(30)
            : TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures - 1, 5))));

        // Jitter, so that consumers that fail together do not retry together.
        delay *= 0.5 + (Random.Shared.NextDouble() * 0.5);

        var error = SqsErrors.ToError(exception, "ReceiveMessage", _queue.Name);
        bool first;
        lock (_gate)
        {
            first = _status.State != (unrecoverable ? ConsumerState.Faulted : ConsumerState.Recovering);
            if (!_paused && !_stopping)
                SetStatus(unrecoverable ? ConsumerState.Faulted : ConsumerState.Recovering, error);
        }

        if (unrecoverable)
        {
            if (first)
                SqsLog.ConsumerFaulted(_context.Logger, _queue.Name, code);
        }
        else
        {
            SqsLog.ReceiveFailed(_context.Logger, _queue.Name, code, delay.TotalSeconds);
        }

        if (SqsErrors.IsQueueMissing(exception))
            _context.Queues.Forget(_queue.Name);

        try
        {
            await Task.Delay(delay, _context.Time, token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void Recovered()
    {
        bool recovered;
        lock (_gate)
        {
            recovered = !_paused && !_stopping && _status.State is ConsumerState.Recovering or ConsumerState.Faulted;
            if (recovered)
                SetStatus(ConsumerState.Running, null);
        }

        if (recovered)
            SqsLog.ConsumerRecovered(_context.Logger, _queue.Name);
    }

    // Called with the gate held.
    private void SetStatus(ConsumerState state, Error? error)
    {
        var current = _status;
        Volatile.Write(
            ref _status,
            current.State == state
                ? current with { LastError = error ?? (state is ConsumerState.Recovering or ConsumerState.Faulted ? current.LastError : null) }
                : new ConsumerHandleStatus(state, _context.Time.GetUtcNow(), error));
    }

    private async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (condition())
                    return;

                changed = _changed.Task;
            }

            await changed.WaitAsync(token);
        }
    }

    // Called with the gate held. Completing the old signal wakes everyone who waits for a change; they look at the state again.
    private void Notify()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private enum EntryState
    {
        Held,
        Processing,
        Settling,
        Done,
    }

    private sealed class Entry(Message raw, Delivery delivery, string key, DateTimeOffset receivedAt, long heldUntil)
    {
        private long _heldUntil = heldUntil;
        private bool _atLimit;

        public Message Raw { get; } = raw;

        public Delivery Delivery { get; } = delivery;

        public string Key { get; } = key;

        public string Receipt => Raw.ReceiptHandle;

        public DateTimeOffset ReceivedAt { get; } = receivedAt;

        public required CancellationTokenSource Cts { get; init; }

        public EntryState State { get; set; } = EntryState.Held;

        public bool KeepAlive { get; set; } = true;

        public bool Lost { get; set; }

        public Lane? Lane { get; set; }

        // The moment, as a timestamp of the consumer's clock, up to which the broker is known to hide the message. Only a renewal the broker
        // confirmed moves it, and only later.
        public long HeldUntil => Volatile.Read(ref _heldUntil);

        // Whether a renewal was cut short by the 12 hours the broker allows, which is when the message cannot be held any more.
        public bool AtLimit => Volatile.Read(ref _atLimit);

        public void Renew(long until, bool atLimit)
        {
            if (atLimit)
                Volatile.Write(ref _atLimit, true);

            long current;
            do
            {
                current = Volatile.Read(ref _heldUntil);
                if (until <= current)
                    return;
            }
            while (Interlocked.CompareExchange(ref _heldUntil, until, current) != current);
        }
    }

    private sealed class Lane(string key)
    {
        public string Key { get; } = key;

        public Queue<Entry> Held { get; } = new();

        public int InFlight { get; set; }

        public bool Queued { get; set; }
    }

    private sealed record VisibilityChange(Entry Entry, int Seconds);
}
