using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Kafka;

internal sealed class KafkaConsumer : IConsumerHandle
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);
    private readonly KafkaTransportOptions _options;
    private readonly string _group;
    private readonly string? _instance;
    private readonly KafkaProcessing _processing;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Dictionary<TopicPartition, KafkaPartition> _assigned = [];
    private KafkaPartition[] _rotation = [];
    private int _cursor;
    private readonly TaskCompletionSource<Result<IConsumerHandle, Error>> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private volatile ConsumerHandleStatus _status;
    private volatile bool _abandon;
    private Error? _connectionError;
    private Task _loop = Task.CompletedTask;

    internal KafkaConsumer(KafkaTransportOptions options, ConsumeEndpoint endpoint, DeliveryProcessor process,
        string? instance, KafkaPublish publish, TimeProvider time, ILogger logger)
    {
        _options = options;
        _group = options.GroupIdPrefix + endpoint.Name;
        _instance = instance;
        _processing = new KafkaProcessing(endpoint, _group, process, publish, time, logger, instance is not null);
        _time = time;
        _logger = logger;
        _status = new ConsumerHandleStatus(ConsumerState.Running, time.GetUtcNow());
    }

    public ConsumerHandleStatus Status => _status;

    internal async Task<Result<IConsumerHandle, Error>> StartAsync(CancellationToken token)
    {
        _loop = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var running = false;
        try
        {
            var result = await _started.Task.WaitAsync(_options.BrokerTimeout, token);
            running = result.IsSuccess;
            return result;
        }
        catch (TimeoutException)
        {
            return Result.Failure<IConsumerHandle, Error>(new MessagingError
            {
                Message = "Kafka consumer group assignment timed out.",
                Code = "KAFKA_START_TIMEOUT",
            });
        }
        finally
        {
            if (!running)
            {
                _abandon = true;
                await StopAsync(CancellationToken.None);
            }
        }
    }

    public Task PauseAsync(CancellationToken cancellationToken) => SetPaused(true, cancellationToken);
    public Task ResumeAsync(CancellationToken cancellationToken) => SetPaused(false, cancellationToken);

    private Task SetPaused(bool paused, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_processing.Stopping && _status.State != ConsumerState.Faulted)
            {
                _processing.Paused = paused;
                Transition(paused ? ConsumerState.Paused : ConsumerState.Running);
            }
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _processing.Stopping = true;
        try
        {
            await _loop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _abandon = true;
            throw;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    // Every librdkafka consumer operation, including settlement, runs on this one polling thread.
    private void Run()
    {
        try
        {
            using var consumer = new ConsumerBuilder<string?, byte[]>(new ConsumerConfig(_options.Client.ToDictionary())
            {
                AllowAutoCreateTopics = false,
                GroupId = _group,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = true,
                EnableAutoOffsetStore = false,
                PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            })
            .SetLogHandler((_, _) => { })
            .SetErrorHandler((_, error) => OnError(error))
            .SetPartitionsAssignedHandler((_, partitions) => Assigned(partitions))
            .SetPartitionsRevokedHandler((client, offsets) => Revoke(client, offsets, lost: false))
            .SetPartitionsLostHandler((client, offsets) => Revoke(client, offsets, lost: true))
            .Build();

            try
            {
                var topic = _processing.Endpoint.Queue;
                consumer.Subscribe(_instance is null ? KafkaTopics.Subscriptions(topic) : [topic]);
                while (!_abandon && Status.State != ConsumerState.Faulted)
                {
                    Pump(consumer);
                    if (_processing.Stopping && _assigned.Values.All(partition => partition.Running == 0))
                        break;
                    try
                    {
                        if (consumer.Consume(PollInterval) is { IsPartitionEOF: false } record)
                            Accept(consumer, record);
                    }
                    catch (ConsumeException e)
                    {
                        // Confluent attaches a Message to every consume error, so this covers subscription errors
                        // (a topic that metadata does not list) as well as undecodable records. Stopping never
                        // stores an offset past a record the SDK could not decode.
                        KafkaLog.ClientError(_logger, e.Error.Code);
                        Fault(e.Error.Code.ToString());
                    }
                }
            }
            finally
            {
                consumer.Close();
            }
        }
        catch (Exception e)
        {
            // A failure at the thread boundary must be visible to both the starter and the health check.
            KafkaLog.ConsumerFailed(_logger, e.GetType().Name);
            Fault(e is KafkaException kafka ? kafka.Error.Code.ToString() : e.GetType().Name);
        }
        finally
        {
            foreach (var partition in _assigned.Values)
                partition.RevokeAsync().GetAwaiter().GetResult();
            if (Status.State != ConsumerState.Faulted)
                Transition(ConsumerState.Stopped);
        }
    }

    private void Accept(IConsumer<string?, byte[]> consumer, ConsumeResult<string?, byte[]> record)
    {
        _connectionError = null;
        if (!_assigned.TryGetValue(record.TopicPartition, out var partition) || _processing.Stopping)
            return;

        var delivery = KafkaEnvelope.Decode(record, _processing.Endpoint.Queue);
        var skip = _instance is not null
            ? delivery.OrderingKey != _instance
            : record.Topic != delivery.Source && !KafkaEnvelope.IsForGroup(delivery, _group);
        var due = KafkaEnvelope.Due(delivery);
        if (!skip && record.Topic != delivery.Source && due > _time.GetUtcNow().ToUnixTimeMilliseconds())
        {
            consumer.Seek(record.TopicPartitionOffset);
            partition.Due = due;
            return;
        }

        partition.Accept(record, delivery, skip);
    }

    private void Pump(IConsumer<string?, byte[]> consumer)
    {
        var available = _processing.Endpoint.MaxConcurrency;
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        Error? failure = _connectionError;
        foreach (var partition in _assigned.Values)
        {
            partition.Collect();
            partition.Store(consumer);
            available -= partition.Running;
            failure ??= partition.CopyFailure;

            if (!_processing.Stopping && partition.Rewind() is { } offset)
                consumer.Seek(new TopicPartitionOffset(partition.TopicPartition, offset));

            var paused = _processing.Paused || _processing.Stopping || partition.Held(now, _processing.Endpoint.MaxConcurrency);
            if (paused != partition.Paused)
            {
                if (paused)
                    consumer.Pause([partition.TopicPartition]);
                else
                    consumer.Resume([partition.TopicPartition]);
                partition.Paused = paused;
            }
        }

        lock (_gate)
        {
            if (_status.State == ConsumerState.Faulted || _processing.Stopping || _processing.Paused)
                return;
            Transition(failure is null ? ConsumerState.Running : ConsumerState.Recovering, failure);
            // A busy source must not starve other partitions (notably the retry topics) at concurrency one.
            for (var i = 0; i < _rotation.Length && available > 0; i++)
            {
                if (_cursor >= _rotation.Length)
                    _cursor = 0;
                available -= _rotation[_cursor++].Dispatch(_processing, available);
            }
        }
    }

    private void Assigned(List<TopicPartition> partitions)
    {
        _connectionError = null;
        foreach (var key in partitions)
            _assigned.Add(key, new KafkaPartition(key));
        _rotation = [.. _assigned.Values];
        foreach (var partition in _rotation)
        {
            if (partition.Paused == true)
                partition.Paused = null;
        }

        // librdkafka applies the assignment after this callback. Pump re-applies the pause on its next tick.
        KafkaLog.AssignmentChanged(_logger, "assigned", partitions.Count);
        _started.TrySetResult(Result.Success<IConsumerHandle, Error>(this));
    }

    private void Revoke(IConsumer<string?, byte[]> consumer, List<TopicPartitionOffset> offsets, bool lost)
    {
        var removed = new List<KafkaPartition>();
        foreach (var offset in offsets)
        {
            if (_assigned.Remove(offset.TopicPartition, out var partition))
                removed.Add(partition);
        }

        _rotation = [.. _assigned.Values];
        KafkaLog.AssignmentChanged(_logger, lost ? "lost" : "revoked", removed.Count);
        var cancelled = removed.Select(partition => partition.RevokeAsync()).ToList();
        cancelled.AddRange(removed.SelectMany(partition => partition.Tasks));
        if (!Task.WaitAll([.. cancelled], _options.RebalanceGracePeriod))
            KafkaLog.GraceExpired(_logger);
        if (lost)
            return;

        var commits = new List<TopicPartitionOffset>();
        foreach (var partition in removed)
        {
            partition.Collect();
            if (partition.Watermark.Next is { } next)
                commits.Add(new TopicPartitionOffset(partition.TopicPartition, next));
        }

        if (commits.Count == 0)
            return;
        try
        {
            consumer.Commit(commits);
        }
        catch (KafkaException e)
        {
            // Ownership can change before the commit arrives; the new owner will replay from the previous prefix.
            OnError(e.Error);
        }
    }

    private void OnError(Confluent.Kafka.Error error)
    {
        KafkaLog.ClientError(_logger, error.Code);
        if (error.IsFatal || error.Code is ErrorCode.Local_Authentication or ErrorCode.SaslAuthenticationFailed or
            ErrorCode.TopicAuthorizationFailed or ErrorCode.GroupAuthorizationFailed or ErrorCode.UnknownTopicOrPart)
            Fault(error.Code.ToString());
        else if (error.Code == ErrorCode.Local_AllBrokersDown)
            _connectionError = new MessagingError { Message = "Kafka is reconnecting.", Code = error.Code.ToString() };
    }

    private void Fault(string code)
    {
        var error = new MessagingError { Message = $"Kafka consumption failed ({code}).", Code = code };
        lock (_gate)
            Transition(ConsumerState.Faulted, error);
        _started.TrySetResult(Result.Failure<IConsumerHandle, Error>(error));
    }

    private void Transition(ConsumerState state, Error? error = null)
    {
        if (_status.State != state || _status.LastError != error)
            _status = new ConsumerHandleStatus(state, _time.GetUtcNow(), error);
    }
}
