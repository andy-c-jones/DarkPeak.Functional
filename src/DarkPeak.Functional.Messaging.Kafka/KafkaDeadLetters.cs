using System.Collections.Concurrent;
using System.Diagnostics;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Kafka;

internal sealed class KafkaDeadLetters(KafkaTransportOptions options, KafkaPublish publish, ILogger logger) : IDisposable
{
    private readonly ConcurrentDictionary<string, Batch> _batches = new();

    internal async Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekAsync(string queue, int max, CancellationToken token)
    {
        using var batch = new Batch(this, queue);
        var read = await Task.Run(() => batch.Read(max, peek: true, token), token);
        return read.Map<IReadOnlyList<DeadLetteredMessage>>(records =>
            [.. records.Select(record => KafkaEnvelope.DeadLetter(record, queue))]);
    }

    internal async Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveAsync(string queue, int max, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var batch = new Batch(this, queue);
        if (!_batches.TryAdd(queue, batch))
            return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(new MessagingError
            {
                Message = "The previous Kafka replay batch still has outstanding leases.",
                Code = "KAFKA_REPLAY_BUSY",
            });

        var transferred = false;
        try
        {
            var read = await Task.Run(() => batch.Read(max, peek: false, token), token);
            var leases = read.Map(batch.Lease);
            transferred = leases is Success<IReadOnlyList<IDeadLetterLease>, Error>({ Count: > 0 });
            return leases;
        }
        finally
        {
            if (!transferred)
                batch.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var batch in _batches.Values)
            batch.Dispose();
    }

    private MessagingError Failure(KafkaException e)
    {
        KafkaLog.ClientError(logger, e.Error.Code);
        return new MessagingError
        {
            Message = "Kafka dead-letter access failed.",
            Code = e.Error.Code.ToString(),
        };
    }

    private IConsumer<string?, byte[]> CreateConsumer(string queue) =>
        new ConsumerBuilder<string?, byte[]>(new ConsumerConfig(options.Client.ToDictionary())
        {
            AllowAutoCreateTopics = false,
            GroupId = $"{options.GroupIdPrefix}{queue}.dlt-replay",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            EnablePartitionEof = true,
        }).SetLogHandler((_, _) => { })
          .SetErrorHandler((_, error) => KafkaLog.ClientError(logger, error.Code))
          .Build();

    private TimeSpan Timeout => options.BrokerTimeout;
    private KafkaPublish Publish => publish;

    // Peek uses manual assignment and never joins the replay group. A receive keeps its member alive until the
    // last lease is settled, so Kafka can fence a stale commit and only the owning member can remove records.
    private sealed class Batch(KafkaDeadLetters owner, string queue) : IDisposable
    {
        private readonly Dictionary<TopicPartition, OffsetWatermark> _watermarks = [];
        private readonly Lock _gate = new();
        private IConsumer<string?, byte[]>? _consumer;
        private int _remaining;

        internal Result<IReadOnlyList<ConsumeResult<string?, byte[]>>, Error> Read(int max, bool peek, CancellationToken token)
        {
            var records = new List<ConsumeResult<string?, byte[]>>();
            if (max <= 0)
                return Result.Success<IReadOnlyList<ConsumeResult<string?, byte[]>>, Error>(records);

            try
            {
                var topic = KafkaTopics.DeadLetters(queue);
                if (!KafkaTopics.Valid(queue) || !KafkaTopics.Valid(topic))
                    return Result.Failure<IReadOnlyList<ConsumeResult<string?, byte[]>>, Error>(
                        new MessagingConfigurationError { Message = "Invalid Kafka dead-letter topic." });
                _consumer = owner.CreateConsumer(queue);
                if (peek)
                {
                    using var admin = new DependentAdminClientBuilder(_consumer.Handle).Build();
                    var metadata = admin.GetMetadata(owner.Timeout).Topics.SingleOrDefault(t => t.Topic == topic);
                    if (metadata is null || metadata.Partitions.Count == 0)
                        throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.UnknownTopicOrPart));
                    _consumer.Assign(metadata.Partitions.Select(p => new TopicPartitionOffset(topic, p.PartitionId, Offset.Unset)));
                }
                else
                {
                    _consumer.Subscribe(topic);
                }

                var elapsed = Stopwatch.StartNew();
                var finished = new HashSet<TopicPartition>();
                while (records.Count < max)
                {
                    token.ThrowIfCancellationRequested();
                    if (elapsed.Elapsed >= owner.Timeout)
                        return Result.Failure<IReadOnlyList<ConsumeResult<string?, byte[]>>, Error>(new MessagingError
                        {
                            Message = "Kafka dead-letter read timed out.",
                            Code = "KAFKA_REPLAY_TIMEOUT",
                        });
                    if (_consumer.Consume(TimeSpan.FromMilliseconds(100)) is not { } record)
                        continue;
                    if (!record.IsPartitionEOF)
                        records.Add(record);
                    else if (finished.Add(record.TopicPartition) && _consumer.Assignment.All(finished.Contains))
                        break;
                }

                return Result.Success<IReadOnlyList<ConsumeResult<string?, byte[]>>, Error>(records);
            }
            catch (KafkaException e)
            {
                return Result.Failure<IReadOnlyList<ConsumeResult<string?, byte[]>>, Error>(owner.Failure(e));
            }
        }

        internal IReadOnlyList<IDeadLetterLease> Lease(IReadOnlyList<ConsumeResult<string?, byte[]>> records)
        {
            _remaining = records.Count;
            var leases = new List<IDeadLetterLease>(records.Count);
            foreach (var record in records)
            {
                if (!_watermarks.TryGetValue(record.TopicPartition, out var watermark))
                    _watermarks.Add(record.TopicPartition, watermark = new OffsetWatermark());
                watermark.Track(record.Offset.Value);
                leases.Add(new LeaseHandle(this, record, KafkaEnvelope.DeadLetter(record, queue)));
            }

            return leases;
        }

        internal async Task<Result<Unit, Error>> SettleAsync(ConsumeResult<string?, byte[]> record, bool release, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (release)
                {
                    var copy = await owner.Publish(record.TopicPartition, record.Message, token);
                    if (copy.IsFailure)
                        return copy;
                }

                lock (_gate)
                {
                    if (_consumer is null)
                        return Result.Failure<Unit, Error>(new MessagingError { Message = "Kafka replay has stopped." });

                    var watermark = _watermarks[record.TopicPartition];
                    var before = watermark.Next;
                    watermark.Settle(record.Offset.Value);
                    if (watermark.Next is { } next && next != before)
                        _consumer.Commit([new TopicPartitionOffset(record.TopicPartition, next)]);
                    return Result.Success<Unit, Error>(Unit.Value);
                }
            }
            catch (KafkaException e)
            {
                return Result.Failure<Unit, Error>(owner.Failure(e));
            }
            finally
            {
                if (Interlocked.Decrement(ref _remaining) == 0)
                    Dispose();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                owner._batches.TryRemove(new KeyValuePair<string, Batch>(queue, this));
                if (_consumer is null)
                    return;

                try
                {
                    _consumer.Close();
                }
                catch (KafkaException e)
                {
                    owner.Failure(e);
                }
                finally
                {
                    _consumer.Dispose();
                    _consumer = null;
                }
            }
        }
    }

    private sealed class LeaseHandle(
        Batch batch, ConsumeResult<string?, byte[]> record, DeadLetteredMessage message) : IDeadLetterLease
    {
        private int _settled;
        public DeadLetteredMessage Message { get; } = message;

        public Task<Result<Unit, Error>> RemoveAsync(CancellationToken cancellationToken) => SettleAsync(false, cancellationToken);
        public Task<Result<Unit, Error>> ReleaseAsync(CancellationToken cancellationToken) => SettleAsync(true, cancellationToken);

        private Task<Result<Unit, Error>> SettleAsync(bool release, CancellationToken token) =>
            Interlocked.Exchange(ref _settled, 1) == 0
                ? batch.SettleAsync(record, release, token)
                : Task.FromResult(Result.Failure<Unit, Error>(new MessagingError { Message = "Kafka lease already settled." }));
    }
}
