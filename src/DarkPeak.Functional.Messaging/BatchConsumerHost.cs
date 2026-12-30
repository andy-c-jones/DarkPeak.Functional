using System.Diagnostics;
using DarkPeak.Functional.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Hands messages to a batch handler. Batches are assembled here, over the per-delivery transport interface: every transport gets them and
/// none implements them. Each delivery's callback waits on its own completion source and the batch settles them together.
/// <para>
/// Messages are grouped in lanes. Without <see cref="ConsumerOptions.Ordered"/> there is one lane and batches run concurrently, each item
/// settled on its own result. With it, every ordering key has its own lane that runs one batch at a time, so nothing overtakes: a batch
/// never mixes keys, and its results are read as a sequence. The successes before the first failure are acknowledged, the first failure is
/// settled alone (retried in place after its backoff, or dead-lettered), and the items after it are put back at the head of the lane and
/// handled again, in order. A message that has failed before, and one that could not be read or has an unknown type, is handled alone.
/// </para>
/// <para>
/// The handler call of a batch is shared by its items. A delivery the transport abandons never enters a handler afterwards, but the call
/// that is already running is cancelled only when every item of it has been given up (or the shutdown grace period ends): when only some
/// are lost it runs on for the others, and the result for a lost item is dropped without settling it.
/// </para>
/// </summary>
internal sealed class BatchConsumerHost<TMessage>(ConsumerServices services, ConsumerOptions options) : ConsumerHost(services, options)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Lane> _keyed = [];
    private readonly Lane _shared = new(null, sequential: false);
    private readonly SemaphoreSlim _slots = new(options.MaxConcurrency);

    // The callbacks wait for their batch, so the transport must hand out as many deliveries as there are batches in flight times their size.
    protected override int EndpointConcurrency => Options.MaxConcurrency * Options.MaxBatchSize;

    // A batch of one key can only be assembled if the transport keeps a batch's worth of that key in flight.
    protected override int MaxInFlightPerKey => Options.Ordered ? Options.MaxBatchSize : 1;

    protected override async Task<Disposition> ProcessAsync(Delivery delivery, DeliveryRuntime runtime, CancellationToken abort)
    {
        var pending = Prepare(delivery, abort);

        // The token also fires when the transport abandons this one delivery (partition revoked, lock lost). The item is then handed back at once
        // and never reaches a handler, however far its batch has got; its batch mates carry on.
        await using var registration = abort.Register(() => pending.Done.TrySetResult(new Redeliver(null)));

        lock (_gate)
        {
            var lane = LaneFor(delivery);
            lane.Open.Add(pending);
            Pump(lane, flush: false);
        }

        return await pending.Done.Task;
    }

    // An item that cannot be handled (unreadable, or of a type this consumer does not handle) keeps its place in the lane as a failure,
    // so that it is settled in order and never lets later messages overtake it.
    private Pending Prepare(Delivery delivery, CancellationToken abort)
    {
        if (Services.Types.Mismatch(delivery, typeof(TMessage)) is { } unknown)
        {
            MessagingLogMessages.UnknownMessageType(Logger, delivery.MessageId, delivery.Source, unknown.TypeName, delivery.DeliveryAttempt);
            return new Pending(delivery, default, unknown, abort);
        }

        return Services.Serializer.Deserialize<TMessage>(delivery.Body) switch
        {
            Success<TMessage, Error>(var message) => new Pending(delivery, message, null, abort),
            Failure<TMessage, Error>(var malformed) => new Pending(delivery, default, malformed, abort),
        };
    }

    private Lane LaneFor(Delivery delivery)
    {
        if (!Options.Ordered || delivery.OrderingKey is not { } key)
            return _shared;

        if (!_keyed.TryGetValue(key, out var lane))
            _keyed[key] = lane = new Lane(key, sequential: true);

        return lane;
    }

    // Called with the lock held. Launches batches while there are ready ones; a sequential lane launches one at a time.
    private void Pump(Lane lane, bool flush)
    {
        while (true)
        {
            DropGone(lane);
            if (lane.Open.Count == 0)
            {
                StopTimer(lane);
                if (lane.Key is not null && !lane.Running)
                    _keyed.Remove(lane.Key);

                return;
            }

            if (lane.Sequential && lane.Running)
                return;

            var take = Takeable(lane.Open);
            var ready = flush || take == Options.MaxBatchSize || take < lane.Open.Count || lane.Open[0].Alone;
            if (!ready)
            {
                StartTimer(lane);
                return;
            }

            StopTimer(lane);
            var batch = lane.Open.GetRange(0, take);
            lane.Open.RemoveRange(0, take);
            if (lane.Sequential)
                lane.Running = true;

            _ = Task.Run(() => RunAsync(lane, batch));
            if (lane.Sequential)
                return;

            flush = false;
        }
    }

    // Called with the lock held. Drops the items that were abandoned (handed back by the transport or by shutdown). In a sequential lane the
    // items behind the first one that is gone go back to the broker with it: they must not be handled without it, or they would overtake it.
    private static void DropGone(Lane lane)
    {
        if (!lane.Sequential)
        {
            lane.Open.RemoveAll(item => item.Abandoned);
            return;
        }

        var gone = lane.Open.FindIndex(item => item.Abandoned);
        if (gone < 0)
            return;

        HandBack(lane.Open.Skip(gone + 1));
        lane.Open.RemoveRange(gone, lane.Open.Count - gone);
    }

    // How many items from the head go into the next batch: one for an item that must be handled alone, otherwise the run of ordinary items.
    private int Takeable(List<Pending> open)
    {
        if (open[0].Alone)
            return 1;

        var count = 0;
        while (count < open.Count && count < Options.MaxBatchSize && !open[count].Alone)
            count++;

        return count;
    }

    private void StartTimer(Lane lane) =>
        lane.Timer ??= Services.Time.CreateTimer(
            _ =>
            {
                lock (_gate)
                {
                    lane.Timer?.Dispose();
                    lane.Timer = null;
                    Pump(lane, flush: true);
                }
            },
            null,
            Options.MaxBatchWait,
            System.Threading.Timeout.InfiniteTimeSpan);

    private static void StopTimer(Lane lane)
    {
        lane.Timer?.Dispose();
        lane.Timer = null;
    }

    private async Task RunAsync(Lane lane, List<Pending> batch)
    {
        try
        {
            await ExecuteBatchAsync(lane, batch);
        }
        catch (Exception exception)
        {
            // Never leave a callback waiting: hand the items back.
            MessagingLogMessages.DispositionFailed(Logger, exception, "(batch)", Options.Queue);
            foreach (var item in batch)
                item.Done.TrySetResult(new Redeliver(Options.RedeliveryBackoff(item.Delivery.DeliveryAttempt)));
        }
        finally
        {
            lock (_gate)
            {
                lane.Running = false;
                Pump(lane, flush: false);
            }
        }
    }

    private async Task ExecuteBatchAsync(Lane lane, List<Pending> batch)
    {
        // Items that were abandoned (shutdown, or the transport took the delivery away) before the handler started are not run.
        batch = Live(lane, batch);
        if (batch.Count == 0)
            return;

        // Cancelled when the grace period is exceeded or when every item of the batch has been given up, so that the waits below and the
        // handler stop for a batch nobody owns any more.
        using var gone = AbandonedWhenAllGone(batch);

        if (!await Runtime.WaitUntilOpenAsync(gone.Token))
        {
            HandBack(batch);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        Activity? activity = null;
        IReadOnlyList<Result<Unit, Error>> results;
        if (batch[0].Failure is { } failure)
        {
            batch = Live(lane, batch);
            if (batch.Count == 0)
                return;

            results = [Result.Failure<Unit, Error>(failure)];
        }
        else
        {
            try
            {
                await _slots.WaitAsync(gone.Token);
            }
            catch (OperationCanceledException)
            {
                HandBack(batch);
                return;
            }

            try
            {
                // The wait for a slot or for the gate can be long: drop what was abandoned meanwhile before the handler sees it.
                batch = Live(lane, batch);
                if (batch.Count == 0)
                    return;

                activity = MessagingTelemetry.StartBatch(Transport.System, Options.Queue, batch.Select(item => item.Delivery));
                activity?.SetTag("messaging.batch.message_count", batch.Count);
                results = await CallHandlerAsync(batch, gone.Token);
            }
            catch (OperationCanceledException) when (gone.IsCancellationRequested)
            {
                activity?.Dispose();
                HandBack(batch);
                return;
            }
            finally
            {
                _slots.Release();
            }
        }

        using (activity)
        {
            var failed = results.Count(result => result is Failure<Unit, Error>);
            activity?.SetTag("messaging.batch.failed_count", failed);
            if (failed > 0)
                MessagingLogMessages.BatchFailed(Logger, batch.Count, Options.Queue, failed);

            await SettleAsync(lane, batch, results, activity);
            MessagingTelemetry.RecordBatch(Transport.System, Options.Queue, Stopwatch.GetElapsedTime(started), batch.Count, failed);
        }
    }

    // Drops the items that were abandoned. A sequential lane stops at the first one, because the items behind it must not be handled without
    // it: they go back to the broker, which redelivers them in order.
    private static List<Pending> Live(Lane lane, List<Pending> batch)
    {
        if (!lane.Sequential)
            return [.. batch.Where(item => !item.Abandoned)];

        var gone = batch.FindIndex(item => item.Abandoned);
        if (gone < 0)
            return batch;

        HandBack(batch.Skip(gone + 1));
        return batch.GetRange(0, gone);
    }

    private CancellationTokenSource AbandonedWhenAllGone(List<Pending> batch)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(GraceExceeded);
        var remaining = batch.Count;
        foreach (var item in batch)
        {
            _ = item.Done.Task.ContinueWith(
                _ =>
                {
                    if (Interlocked.Decrement(ref remaining) > 0)
                        return;

                    try
                    {
                        source.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The batch has finished: nothing is left to cancel.
                    }
                },
                TaskScheduler.Default);
        }

        return source;
    }

    private async Task<IReadOnlyList<Result<Unit, Error>>> CallHandlerAsync(List<Pending> batch, CancellationToken abort)
    {
        await using var scope = Services.Scopes.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<IBatchMessageHandler<TMessage>>();
        var items = batch.Select(item => item.Item).ToList();
        var outcome = await Guarded.RunAsync(
            Options.Resilience,
            async ct => Result.Success<IReadOnlyList<Result<Unit, Error>>, Error>(await handler.HandleAsync(items, ct)),
            abort,
            exception => MessagingLogMessages.HandlerThrew(Logger, exception, batch[0].Delivery.MessageId, Options.Queue, exception.GetType().Name));

        return outcome switch
        {
            Success<IReadOnlyList<Result<Unit, Error>>, Error>(var each) when each.Count == batch.Count => each,
            Success<IReadOnlyList<Result<Unit, Error>>, Error>(var each) => Same(batch.Count, new InternalError
            {
                Message = $"The batch handler returned {each.Count} results for {batch.Count} messages.",
                Code = "BATCH_RESULT_MISMATCH",
            }),
            Failure<IReadOnlyList<Result<Unit, Error>>, Error>(var error) => Same(batch.Count, error),
        };
    }

    private async Task SettleAsync(Lane lane, List<Pending> batch, IReadOnlyList<Result<Unit, Error>> results, Activity? activity)
    {
        if (!lane.Sequential)
        {
            for (var index = 0; index < batch.Count; index++)
            {
                // An item given up while the handler ran belongs to another consumer now: its result is not settled here.
                if (batch[index].Abandoned)
                    continue;

                var (disposition, held) = await Runtime.ConcludeAsync(batch[index].Context, results[index], activity);
                if (held && disposition is Redeliver(var wait))
                {
                    _ = HoldAsync(lane, batch[index], wait);
                    continue;
                }

                batch[index].Done.TrySetResult(disposition);
            }

            return;
        }

        // A sequence: the successes before the first failure are acknowledged, the failure is settled on its own, the rest is ignored.
        for (var index = 0; index < batch.Count; index++)
        {
            if (batch[index].Abandoned)
            {
                HandBack(batch.Skip(index + 1));
                return;
            }

            var (disposition, held) = await Runtime.ConcludeAsync(batch[index].Context, results[index], activity);
            if (disposition is Acknowledge)
            {
                batch[index].Done.TrySetResult(disposition);
                continue;
            }

            var rest = batch.GetRange(index + 1, batch.Count - index - 1);
            switch (disposition)
            {
                case Redeliver(var delay):
                    // Retried in place after its backoff: the lane stays busy, so nothing overtakes it.
                    if (!await Runtime.WaitInPlaceAsync(delay, batch[index].Abort, uncounted: held))
                    {
                        HandBack(batch.GetRange(index, batch.Count - index));
                        return;
                    }

                    // An outage is not an attempt.
                    if (!held)
                        batch[index].Delivery = batch[index].Delivery with { DeliveryAttempt = batch[index].Delivery.DeliveryAttempt + 1 };

                    PutBack(lane, [batch[index], .. rest]);
                    break;

                default:
                    // Dead-lettered: it leaves a gap in the key's sequence, and the items after it go on.
                    batch[index].Done.TrySetResult(disposition);
                    PutBack(lane, rest);
                    break;
            }

            return;
        }
    }

    // A failure that an outage caused is not the message's fault, so it is not given back to the broker: the item keeps its delivery (and its
    // attempt number), waits for the gate and the delay, and joins the next batch. Only a consumer that is stopping hands it back.
    private async Task HoldAsync(Lane lane, Pending item, TimeSpan? delay)
    {
        if (!await Runtime.WaitInPlaceAsync(delay, item.Abort, uncounted: true))
        {
            item.Done.TrySetResult(new Redeliver(null));
            return;
        }

        lock (_gate)
        {
            lane.Open.Add(item);
            Pump(lane, flush: false);
        }
    }

    private void PutBack(Lane lane, List<Pending> items)
    {
        if (items.Count == 0)
            return;

        lock (_gate)
            lane.Open.InsertRange(0, items);
    }

    private static void HandBack(IEnumerable<Pending> items)
    {
        foreach (var item in items)
            item.Done.TrySetResult(new Redeliver(null));
    }

    private static IReadOnlyList<Result<Unit, Error>> Same(int count, Error error) =>
        [.. Enumerable.Repeat(Result.Failure<Unit, Error>(error), count)];

    private sealed class Pending(Delivery delivery, TMessage? message, Error? failure, CancellationToken abort)
    {
        public Delivery Delivery { get; set; } = delivery;

        public TMessage? Message { get; } = message;

        public Error? Failure { get; } = failure;

        /// <summary>Gets the token that fires when the shutdown grace period is exceeded or the transport abandons this delivery.</summary>
        public CancellationToken Abort { get; } = abort;

        public TaskCompletionSource<Disposition> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Only the batch host settles a pending item besides the abort registration, and it does so after checking this, so an item that is
        // already complete when the host looks at it was given up (handed back by the abort) and must not be handled or settled.
        public bool Abandoned => Done.Task.IsCompleted;

        // A message that has failed before is handled alone: a poison message must not drag healthy ones with it.
        public bool Alone => Failure is not null || Delivery.DeliveryAttempt > 1;

        public MessageContext Context => DeliveryRuntime.ContextOf(Delivery);

        public BatchItem<TMessage> Item => new(Message!, Context);
    }

    private sealed class Lane(string? key, bool sequential)
    {
        public string? Key { get; } = key;

        public bool Sequential { get; } = sequential;

        public List<Pending> Open { get; } = [];

        public bool Running { get; set; }

        public ITimer? Timer { get; set; }
    }
}
