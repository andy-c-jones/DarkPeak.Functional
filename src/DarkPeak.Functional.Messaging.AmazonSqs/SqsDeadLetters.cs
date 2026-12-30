using System.Globalization;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

// Reads and settles the messages of a dead-letter queue. A dead letter is either a copy the transport made when the processor asked for
// DeadLetter (it carries a darkpeak-dead-letter attribute with the reason and the error) or a message SQS moved by its redrive policy.
// Nothing is peeked without being received, so a peek hides messages for a moment and gives them back at once; a lease hides them until it is
// settled, and the transport keeps the lease alive for as long as the caller needs it.
internal sealed class SqsDeadLetters(SqsContext context) : IAsyncDisposable
{
    private const string RedriveReason = "RedriveMaxReceiveCountExceeded";
    private const string LeaseExpired = "LEASE_EXPIRED";
    private static readonly TimeSpan PeekHiding = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly HashSet<Lease> _leases = [];
    private readonly CancellationTokenSource _stop = new();
    private Task _keeper = Task.CompletedTask;
    private bool _keeping;
    private bool _disposed;

    // A message the broker hid for a hold: the timestamp of the request that received it, and the one up to which it is certain to stay hidden.
    private readonly record struct Received(Message Message, long Sent, long Until);

    public async Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekAsync(string queue, int max, CancellationToken cancellationToken)
    {
        if (max < 1)
            return Result.Success<IReadOnlyList<DeadLetteredMessage>, Error>([]);

        SqsQueue? deadLetters = null;
        var received = new List<Received>();
        try
        {
            deadLetters = await context.Queues.ResolveDeadLetterQueueAsync(queue, cancellationToken);
            if (deadLetters is not { } target)
                return Result.Failure<IReadOnlyList<DeadLetteredMessage>, Error>(NoDeadLetterQueue(queue));

            await ReceiveAsync(target, max, PeekHiding, received, cancellationToken);
            var messages = received.Select(item => ToDeadLetter(item.Message, queue)).OrderBy(static dead => dead.DeadLetteredAt).ToList();
            return Result.Success<IReadOnlyList<DeadLetteredMessage>, Error>(messages);
        }
        catch (SqsFailureException failure)
        {
            return Result.Failure<IReadOnlyList<DeadLetteredMessage>, Error>(failure.Error);
        }
        catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<DeadLetteredMessage>, Error>(SqsErrors.ToError(exception, "ReceiveMessage", queue));
        }
        finally
        {
            if (deadLetters is { } target && received.Count > 0)
                await GiveBackAsync(target, received.Select(static item => (item.Message.ReceiptHandle, item.Until)));
        }
    }

    public async Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> TakeAsync(string queue, int max, CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(SqsErrors.TransportDisposed());

        if (max < 1)
            return Result.Success<IReadOnlyList<IDeadLetterLease>, Error>([]);

        SqsQueue? deadLetters = null;
        var received = new List<Received>();
        var leased = false;
        try
        {
            deadLetters = await context.Queues.ResolveDeadLetterQueueAsync(queue, cancellationToken);
            if (deadLetters is not { } target)
                return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(NoDeadLetterQueue(queue));

            await ReceiveAsync(target, max, context.Options.DeadLetterLease, received, cancellationToken);
            var leases = received.Select(item => new Lease(this, target, item.Message, ToDeadLetter(item.Message, queue), item.Sent, item.Until)).ToList();

            // A transport that was disposed while this call received has nobody left to keep the leases alive: what it received goes back.
            if (!Register(leases))
                return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(SqsErrors.TransportDisposed());

            leased = true;
            return Result.Success<IReadOnlyList<IDeadLetterLease>, Error>([.. leases]);
        }
        catch (SqsFailureException failure)
        {
            return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(failure.Error);
        }
        catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(SqsErrors.ToError(exception, "ReceiveMessage", queue));
        }
        finally
        {
            // A failure half way must not hide what was already received.
            if (!leased && deadLetters is { } target && received.Count > 0)
                await GiveBackAsync(target, received.Select(static item => (item.Message.ReceiptHandle, item.Until)));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Lease[] open;
        lock (_gate)
        {
            _disposed = true;
            open = [.. _leases];
            _leases.Clear();
        }

        await _stop.CancelAsync();
        try
        {
            await _keeper;
        }
        catch (OperationCanceledException)
        {
        }

        // What is still held goes back at once, and a lease whose hold has run out is not touched: its handle may be stale. Either way the
        // leases end here, because a handle that was given back may belong to somebody else a moment later, and settling a lease with it would
        // report a removal that a standard queue ignored.
        var now = context.Time.GetTimestamp();
        var held = open.Select(static lease => (lease.Queue, lease.Receipt, Until: lease.HeldUntil)).ToList();
        foreach (var lease in open)
            lease.Lose();

        foreach (var item in held.Where(item => now >= item.Until))
            SqsLog.DeadLetterLeaseLost(context.Logger, item.Queue.Name, LeaseExpired);

        foreach (var group in held.GroupBy(static item => item.Queue.Url))
            await GiveBackAsync(group.First().Queue, group.Select(static item => (item.Receipt, item.Until)));
    }

    // The receives long-poll for a second: a short poll samples only some of the servers of a standard queue and can miss messages that are
    // there. A FIFO dead-letter queue hands out at most ten messages of a group until they are given back.
    private async Task ReceiveAsync(SqsQueue queue, int max, TimeSpan hiding, List<Received> into, CancellationToken cancellationToken)
    {
        var time = context.Time;
        var seconds = (int)Math.Ceiling(hiding.TotalSeconds);
        while (into.Count < max)
        {
            // How long the broker keeps what this call returns counts from here, whatever the call takes.
            var sent = time.GetTimestamp();
            var response = await context.Sqs.ReceiveMessageAsync(
                new ReceiveMessageRequest
                {
                    QueueUrl = queue.Url,
                    MaxNumberOfMessages = Math.Min(10, max - into.Count),
                    WaitTimeSeconds = 1,
                    VisibilityTimeout = seconds,
                    MessageSystemAttributeNames = ["All"],
                    MessageAttributeNames = ["All"],
                    ReceiveRequestAttemptId = queue.Fifo ? Guid.NewGuid().ToString("N") : null,
                },
                cancellationToken);

            var messages = response.Messages ?? [];
            if (messages.Count == 0)
                break;

            var until = SqsHold.Until(time, sent, TimeSpan.FromSeconds(seconds));
            into.AddRange(messages.Select(message => new Received(message, sent, until)));
        }
    }

    // Gives back what is certain to be hidden still. A handle whose hold has run out may belong to a message that somebody else has received
    // since, and using it would hide nothing and could release what that receiver holds; that message is visible again on its own.
    private async Task GiveBackAsync(SqsQueue queue, IEnumerable<(string Receipt, long Until)> held)
    {
        var now = context.Time.GetTimestamp();
        var receipts = held.Where(item => now < item.Until).Select(static item => item.Receipt).ToList();
        try
        {
            foreach (var chunk in receipts.Chunk(10))
            {
                await context.Sqs.ChangeMessageVisibilityBatchAsync(
                    new ChangeMessageVisibilityBatchRequest
                    {
                        QueueUrl = queue.Url,
                        Entries =
                        [
                            .. chunk.Select((receipt, index) => new ChangeMessageVisibilityBatchRequestEntry
                            {
                                Id = index.ToString(CultureInfo.InvariantCulture),
                                ReceiptHandle = receipt,
                                VisibilityTimeout = 0,
                            }),
                        ],
                    },
                    CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            SqsLog.DeadLetterLeaseLost(context.Logger, queue.Name, SqsErrors.CodeOf(exception));
        }
    }

    private static DeadLetteredMessage ToDeadLetter(Message message, string requestedQueue)
    {
        var info = SqsEnvelope.ReadDeadLetter(message);
        var redriveSource = message.Attributes is { } system && system.TryGetValue("DeadLetterQueueSourceArn", out var arn)
            ? arn[(arn.LastIndexOf(':') + 1)..]
            : null;

        var original = info?.OriginalQueue ?? redriveSource ?? SqsQueues.NameOf(requestedQueue);
        var delivery = SqsEnvelope.Unpack(message, original, out _);
        if (info is { Attempt: > 0 })
            delivery = delivery with { DeliveryAttempt = info.Attempt };

        return new DeadLetteredMessage
        {
            Delivery = delivery,
            OriginalQueue = original,
            Reason = info?.Reason ?? (redriveSource is null ? "Unknown" : RedriveReason),
            ErrorType = info?.ErrorType,
            ErrorMessage = info?.ErrorMessage,
            DeadLetteredAt = info?.At,
        };
    }

    private static NotFoundError NoDeadLetterQueue(string queue) => new()
    {
        Message = $"The SQS queue {SqsQueues.NameOf(queue)} has no dead-letter queue.",
        Code = "DEAD_LETTER_QUEUE_NOT_FOUND",
        ResourceType = "queue",
        ResourceId = SqsQueues.NameOf(queue),
    };

    private bool IsDisposed
    {
        get
        {
            lock (_gate)
                return _disposed;
        }
    }

    // Returns false when the transport was disposed, which leaves the leases to the caller: nobody is left to keep them alive.
    private bool Register(IReadOnlyList<Lease> leases)
    {
        if (leases.Count == 0)
            return true;

        lock (_gate)
        {
            if (_disposed)
                return false;

            foreach (var lease in leases)
                _leases.Add(lease);

            if (_keeping)
                return true;

            _keeping = true;
            _keeper = Task.Run(() => KeepAsync(_stop.Token));
            return true;
        }
    }

    private void Forget(Lease lease)
    {
        lock (_gate)
            _leases.Remove(lease);
    }

    private async Task KeepAsync(CancellationToken token)
    {
        var options = context.Options;
        // Every third of the lease, so that an extension that fails still leaves a second chance before the message becomes visible again.
        var period = TimeSpan.FromTicks(options.DeadLetterLease.Ticks / 3);
        using var timer = new PeriodicTimer(period, context.Time);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                Lease[] open;
                lock (_gate)
                {
                    if (_leases.Count == 0)
                    {
                        _keeping = false;
                        return;
                    }

                    open = [.. _leases];
                }

                await ExtendAsync(open);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task ExtendAsync(IReadOnlyList<Lease> open)
    {
        var options = context.Options;
        var time = context.Time;
        var seconds = (int)Math.Ceiling(options.DeadLetterLease.TotalSeconds);
        var hold = TimeSpan.FromSeconds(seconds);
        foreach (var chunk in open.GroupBy(static lease => lease.Queue.Url).SelectMany(static group => group.Chunk(10)))
        {
            // A renewal counts from the moment its request was sent, and the calls before this one have used up some of the time.
            var sent = time.GetTimestamp();
            var live = new List<Lease>(chunk.Length);
            foreach (var lease in chunk)
            {
                // A hold that has run out is not renewed: the message may be somebody else's by now, and a stale handle could extend their hold.
                if (!lease.IsHeld(sent))
                {
                    Forget(lease);
                    SqsLog.DeadLetterLeaseLost(context.Logger, lease.Queue.Name, LeaseExpired);
                }
                else if (time.GetElapsedTime(lease.Sent, sent) >= options.MaxDeadLetterLease)
                {
                    Forget(lease);
                    SqsLog.DeadLetterLeaseLost(context.Logger, lease.Queue.Name, "LEASE_TOO_LONG");
                }
                else
                {
                    live.Add(lease);
                }
            }

            if (live.Count == 0)
                continue;

            try
            {
                var response = await context.Sqs.ChangeMessageVisibilityBatchAsync(
                    new ChangeMessageVisibilityBatchRequest
                    {
                        QueueUrl = live[0].Queue.Url,
                        Entries =
                        [
                            .. live.Select((lease, index) => new ChangeMessageVisibilityBatchRequestEntry
                            {
                                Id = index.ToString(CultureInfo.InvariantCulture),
                                ReceiptHandle = lease.Receipt,
                                VisibilityTimeout = seconds,
                            }),
                        ],
                    },
                    _stop.Token);

                var until = SqsHold.Until(time, sent, hold);
                foreach (var renewed in response.Successful ?? [])
                {
                    if (int.TryParse(renewed.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < live.Count)
                        live[index].Renew(until);
                }

                foreach (var failed in response.Failed ?? [])
                {
                    if (!int.TryParse(failed.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= live.Count)
                        continue;

                    if (SqsErrors.Classify(failed) == SettleOutcome.Gone)
                    {
                        live[index].Lose();
                        Forget(live[index]);
                    }

                    SqsLog.DeadLetterLeaseLost(context.Logger, live[index].Queue.Name, failed.Code ?? SqsErrors.ServiceFailure);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                SqsLog.DeadLetterLeaseLost(context.Logger, live[0].Queue.Name, SqsErrors.CodeOf(exception));
            }
        }
    }

    private sealed class Lease(SqsDeadLetters owner, SqsQueue queue, Message raw, DeadLetteredMessage message, long sent, long heldUntil)
        : IDeadLetterLease
    {
        private int _settled;
        private int _lost;
        private long _heldUntil = heldUntil;

        public DeadLetteredMessage Message { get; } = message;

        public SqsQueue Queue { get; } = queue;

        public string Receipt { get; } = raw.ReceiptHandle;

        // The timestamp of the request that received the message, from which the longest a lease may be kept is counted.
        public long Sent { get; } = sent;

        // The timestamp up to which the message is certain to be hidden from everyone else: the receive and every confirmed renewal extend it.
        public long HeldUntil => Volatile.Read(ref _lost) == 1 ? long.MinValue : Volatile.Read(ref _heldUntil);

        public bool IsHeld(long now) => now < HeldUntil;

        // A renewal only ever extends the hold, so a late answer to an earlier request cannot shorten it.
        public void Renew(long until)
        {
            long current;
            do
            {
                current = Volatile.Read(ref _heldUntil);
                if (until <= current)
                    return;
            }
            while (Interlocked.CompareExchange(ref _heldUntil, until, current) != current);
        }

        public void Lose() => Volatile.Write(ref _lost, 1);

        public async Task<Result<Unit, Error>> RemoveAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _settled) == 1)
                return Result.Failure<Unit, Error>(AlreadySettled());

            if (HasLapsed())
                return Result.Failure<Unit, Error>(Expired());

            try
            {
                await owner.Context.Sqs.DeleteMessageAsync(
                    new DeleteMessageRequest { QueueUrl = Queue.Url, ReceiptHandle = Receipt }, cancellationToken);
            }
            catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
            {
                return Result.Failure<Unit, Error>(Failed(exception, "DeleteMessage"));
            }

            // The service answered, but a hold that ran out before the answer came may have run out before it took the call: with a handle that
            // was stale by then a standard queue answers success and keeps the message, so only an answer inside the hold proves a removal.
            return HasLapsed() ? Result.Failure<Unit, Error>(Expired()) : Settled();
        }

        public async Task<Result<Unit, Error>> ReleaseAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _settled) == 1)
                return Result.Failure<Unit, Error>(AlreadySettled());

            if (HasLapsed())
                return Result.Failure<Unit, Error>(Expired());

            try
            {
                await owner.Context.Sqs.ChangeMessageVisibilityAsync(
                    new ChangeMessageVisibilityRequest { QueueUrl = Queue.Url, ReceiptHandle = Receipt, VisibilityTimeout = 0 },
                    cancellationToken);
            }
            catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
            {
                return Result.Failure<Unit, Error>(Failed(exception, "ChangeMessageVisibility"));
            }

            return Settled();
        }

        // A lease whose hold has run out is not settled. Its handle may be stale, and a standard queue answers a stale handle with success and
        // keeps the message, so a removal would be reported for a message that is still on the queue and may be in somebody else's hands. A
        // release asks for nothing the lapse has not done already, so only its start is checked.
        private bool HasLapsed()
        {
            if (IsHeld(owner.Context.Time.GetTimestamp()))
                return false;

            owner.Forget(this);
            return true;
        }

        private Result<Unit, Error> Settled()
        {
            Interlocked.Exchange(ref _settled, 1);
            owner.Forget(this);
            return Result.Success<Unit, Error>(Unit.Value);
        }

        private static Error AlreadySettled() => new ConflictError
        {
            Message = "The dead-letter lease has already been settled.",
            Code = "LEASE_SETTLED",
        };

        private static Error Expired() => new ConflictError
        {
            Message = "The dead-letter lease expired: the message may be visible on the dead-letter queue again.",
            Code = LeaseExpired,
        };

        private static Error Failed(Exception exception, string operation) =>
            SqsErrors.IsReceiptGone(exception) ? Expired() : SqsErrors.ToError(exception, operation);
    }

    private SqsContext Context => context;
}
