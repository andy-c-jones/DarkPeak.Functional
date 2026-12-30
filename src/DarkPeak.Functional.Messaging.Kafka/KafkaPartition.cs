using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Kafka;

// One assignment, including its cancellation lifetime. Workers never touch the consumer or move an offset.
internal sealed class KafkaPartition(TopicPartition topicPartition)
{
    private readonly CancellationTokenSource _revoked = new();
    private readonly List<Work> _records = [];
    private readonly Dictionary<string, Lane> _lanes = [];
    private bool _handback;
    private long? _replayThrough;
    private long? _stored;

    internal TopicPartition TopicPartition { get; } = topicPartition;
    internal OffsetWatermark Watermark { get; } = new();
    internal long Due { get; set; }
    internal bool? Paused { get; set; } = false;
    internal int Running { get; private set; }
    internal Error? CopyFailure => _records.FirstOrDefault(work => work.CopyFailure is not null)?.CopyFailure;
    internal IEnumerable<Task> Tasks => _records.Select(work => work.Task).OfType<Task>();

    internal bool Held(long now, int concurrency) =>
        _handback || Due > now || CopyFailure is not null ||
        (_replayThrough is null && Watermark.Count >= Math.Max(16L, 2L * concurrency));

    internal void Accept(ConsumeResult<string?, byte[]> record, Delivery delivery, bool skip)
    {
        if (record.Offset.Value >= _replayThrough)
            _replayThrough = null;
        if (record.Offset.Value <= Watermark.Highest && _records.Any(work => work.Record.Offset == record.Offset))
            return;
        if (!Watermark.Track(record.Offset.Value))
            return;
        if (skip)
            Watermark.Settle(record.Offset.Value);
        else
            _records.Add(new Work(record, delivery));
    }

    internal int Dispatch(KafkaProcessing processing, int available)
    {
        if (_handback || CopyFailure is not null)
            return 0;

        var started = 0;
        foreach (var work in _records)
        {
            if (started >= available)
                break;
            if (work.Task is not null)
                continue;

            Task<bool> previous = Task.FromResult(true);
            if (processing.Endpoint.Ordered)
            {
                var key = work.Delivery.OrderingKey ?? "";
                if (!_lanes.TryGetValue(key, out var lane))
                    _lanes.Add(key, lane = new Lane());
                if (lane.Draining || lane.Count == processing.Endpoint.MaxInFlightPerKey)
                    continue;

                lane.Count++;
                previous = lane.Entered;
                lane.Entered = work.Entered.Task;
            }

            var token = _revoked.Token;
            work.Task = Task.Run(() => processing.RunAsync(work, previous, token));
            Running++;
            started++;
        }

        return started;
    }

    internal void Collect()
    {
        for (var i = _records.Count - 1; i >= 0; i--)
        {
            var work = _records[i];
            if (work.Task is not { IsCompleted: true } task)
                continue;

            if (task.GetAwaiter().GetResult())
                Watermark.Settle(work.Record.Offset.Value);
            else
                _handback = true;

            var key = work.Delivery.OrderingKey ?? "";
            if (_lanes.TryGetValue(key, out var lane))
            {
                // Do not start the next batch until the whole previous window has reported any handbacks.
                lane.Draining = true;
                if (--lane.Count == 0)
                    _lanes.Remove(key);
            }

            _records.RemoveAt(i);
            Running--;
        }
    }

    internal long? Rewind()
    {
        if (!_handback)
            return null;

        // Multiple handbacks can overlap a seek. Restart at the first gap, not just the latest handback.
        // Leave other keys running; Accept suppresses their records when the suffix is read again.
        _records.RemoveAll(work => work.Task is null);
        _handback = false;
        _replayThrough = Watermark.Highest;
        Due = 0;
        return Watermark.FirstPending;
    }

    internal void Store(IConsumer<string?, byte[]> consumer)
    {
        if (Watermark.Next is not { } next || next == _stored)
            return;
        consumer.StoreOffset(new TopicPartitionOffset(TopicPartition, next));
        _stored = next;
    }

    internal Task RevokeAsync() => _revoked.CancelAsync();

    internal sealed class Work(ConsumeResult<string?, byte[]> record, Delivery delivery)
    {
        internal ConsumeResult<string?, byte[]> Record { get; } = record;
        internal Delivery Delivery { get; } = delivery;
        internal TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<bool>? Task { get; set; }
        internal volatile Error? CopyFailure;
    }

    private sealed class Lane
    {
        internal Task<bool> Entered { get; set; } = Task.FromResult(true);
        internal int Count { get; set; }
        internal bool Draining { get; set; }
    }
}

internal sealed class KafkaProcessing(
    ConsumeEndpoint endpoint, string group, DeliveryProcessor process, KafkaPublish publish,
    TimeProvider time, ILogger logger, bool replies)
{
    internal ConsumeEndpoint Endpoint { get; } = endpoint;
    internal volatile bool Paused;
    internal volatile bool Stopping;

    internal async Task<bool> RunAsync(KafkaPartition.Work work, Task<bool> previous, CancellationToken revoked)
    {
        try
        {
            var disposition = await ProcessAsync(work, previous, revoked);
            if (disposition is null || revoked.IsCancellationRequested)
                return false;
            if (disposition is Acknowledge)
                return true;
            if (replies || (Endpoint.Ordered && disposition is Redeliver))
                return false;

            var destination = disposition switch
            {
                Redeliver retry => KafkaTopics.Retry(Endpoint.Queue, retry.Delay),
                DeadLetter => KafkaTopics.DeadLetters(Endpoint.Queue),
                _ => throw new InvalidOperationException("Expected a Kafka copy disposition."),
            };
            var target = new TopicPartition(destination, work.Record.Partition);
            var copy = KafkaEnvelope.Copy(work.Record, work.Delivery, disposition, group, time.GetUtcNow());
            var backoff = 100;
            while (true)
            {
                var result = await publish(target, copy, revoked);
                if (result is not Failure<Unit, Error>(var error))
                    return true;
                if (Stopping)
                    return false;

                work.CopyFailure = error;
                await Task.Delay(TimeSpan.FromMilliseconds(backoff), time, revoked);
                backoff = Math.Min(backoff * 2, 5000);
            }
        }
        catch (OperationCanceledException) when (revoked.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<Disposition?> ProcessAsync(KafkaPartition.Work work, Task<bool> previous, CancellationToken revoked)
    {
        try
        {
            if (!await previous.WaitAsync(revoked) || revoked.IsCancellationRequested || Stopping || Paused)
                return null;

            // Serialize entry only. Waiting for the result here before releasing the next call deadlocks a batch.
            var response = process(work.Delivery, revoked);
            work.Entered.TrySetResult(true);
            return await response;
        }
        catch (Exception e)
        {
            if (revoked.IsCancellationRequested)
                return null;
            KafkaLog.ProcessorFailed(logger, e.GetType().Name);
            return new Redeliver(TimeSpan.FromMilliseconds(100));
        }
        finally
        {
            // A pause between scheduling and entry must return the rest of this key's window too.
            work.Entered.TrySetResult(false);
        }
    }
}
