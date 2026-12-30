using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DarkPeak.Functional.Messaging.Kafka;

/// <summary>
/// At-least-once Kafka transport. Consumer names identify groups. Key ordering requires an unchanged partition count;
/// retries on unordered endpoints use separate topics and can overtake earlier records. Kafka has no native delivery
/// count, so a crash before settlement can repeat an attempt. Dispose consumer handles and reply channels before the transport.
/// </summary>
public sealed class KafkaTransport : IMessageTransport, IRequestReplyTransport, IDeadLetterTransport, IDisposable
{
    private readonly KafkaTransportOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IProducer<string?, byte[]> _producer;
    private readonly KafkaDeadLetters _deadLetters;
    private int _disposed;

    /// <summary>Initializes a Kafka transport with an idempotent producer and explicit consumer offset storage.</summary>
    /// <param name="options">Connection and topology settings.</param>
    /// <param name="timeProvider">Clock used for retry deadlines and status timestamps.</param>
    /// <param name="logger">Optional logger for transport events, never message payloads or headers.</param>
    public KafkaTransport(KafkaTransportOptions options, TimeProvider? timeProvider = null, ILogger<KafkaTransport>? logger = null)
    {
        _options = options.Snapshot();
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<KafkaTransport>.Instance;
        _producer = new ProducerBuilder<string?, byte[]>(new ProducerConfig(_options.Client.ToDictionary())
        {
            AllowAutoCreateTopics = false,
            Acks = Acks.All,
            EnableIdempotence = true,
            EnableDeliveryReports = true,
            MaxInFlight = 5,
            Partitioner = Partitioner.Murmur2Random,
            MessageTimeoutMs = (int)_options.BrokerTimeout.TotalMilliseconds,
        }).SetLogHandler((_, _) => { })
          .SetErrorHandler((_, error) => KafkaLog.ClientError(_logger, error.Code))
          .Build();
        _deadLetters = new KafkaDeadLetters(_options, PublishAsync, _logger);
    }

    /// <inheritdoc />
    public string System => "kafka";

    /// <inheritdoc />
    public Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!KafkaTopics.Valid(message.Destination))
            return Task.FromResult(FailedSend(message.Destination, "INVALID_TOPIC", "Invalid Kafka topic."));
        if (message.DeliverAfter is not null)
            return Task.FromResult(FailedSend(message.Destination, PublishError.DeliverAfterUnsupportedCode,
                "Kafka does not support scheduled sends. Delay dispatch in the outbox instead."));

        return PublishAsync(new TopicPartition(message.Destination, Partition.Any), KafkaEnvelope.Encode(message), cancellationToken);
    }

    private async Task<Result<Unit, Error>> PublishAsync(
        TopicPartition target, Message<string?, byte[]> message, CancellationToken token)
    {
        try
        {
            var report = await _producer.ProduceAsync(target, message, token);
            return report.Status == PersistenceStatus.Persisted
                ? Result.Success<Unit, Error>(Unit.Value)
                : FailedSend(target.Topic, "UNCONFIRMED", "Kafka did not confirm persistence.");
        }
        catch (KafkaException e)
        {
            return FailedSend(target.Topic, e.Error.Code.ToString(), "Kafka could not deliver the message.");
        }
    }

    private Result<Unit, Error> FailedSend(string topic, string code, string message)
    {
        KafkaLog.PublishFailed(_logger, code);
        return Result.Failure<Unit, Error>(new PublishError { Destination = topic, Code = code, Message = message });
    }

    /// <inheritdoc />
    public Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken) =>
        StartAsync(endpoint, process, null, cancellationToken);

    /// <inheritdoc />
    public async Task<Result<IReplyChannel, Error>> OpenReplyChannelAsync(DeliveryProcessor onReply, CancellationToken cancellationToken)
    {
        var instance = Guid.NewGuid().ToString("N");
        var endpoint = new ConsumeEndpoint { Queue = _options.ReplyTopic, Name = $"{_options.ReplyTopic}.{instance}" };
        var started = await StartAsync(endpoint, onReply, instance, cancellationToken);
        return started.Map<IReplyChannel>(handle => new ReplyChannel(new ReplyAddress(endpoint.Queue, instance), handle));
    }

    private async Task<Result<IConsumerHandle, Error>> StartAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, string? instance, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(endpoint.Name) || !KafkaTopics.Valid(endpoint.Queue) ||
            (instance is null && !KafkaTopics.Valid(KafkaTopics.DeadLetters(endpoint.Queue))) ||
            endpoint.MaxConcurrency < 1 || endpoint.MaxInFlightPerKey < 1)
            return Result.Failure<IConsumerHandle, Error>(new MessagingConfigurationError
            {
                Message = "Kafka requires a valid topic, a group name and positive concurrency and window sizes.",
            });

        try
        {
            var topology = await KafkaTopics.EnsureAsync(_options, endpoint.Queue, instance is not null, _time, _logger, token);
            token.ThrowIfCancellationRequested();
            return await topology.BindAsync(_ =>
                new KafkaConsumer(_options, endpoint, process, instance, PublishAsync, _time, _logger).StartAsync(token));
        }
        catch (KafkaException e)
        {
            KafkaLog.ClientError(_logger, e.Error.Code);
            return Result.Failure<IConsumerHandle, Error>(new MessagingConfigurationError
            {
                Message = $"Cannot start the Kafka consumer ({e.Error.Code}). Check permissions, the source topic and auxiliary topics.",
                Code = e.Error.Code.ToString(),
            });
        }
    }

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(string queue, int max, CancellationToken cancellationToken) =>
        _deadLetters.PeekAsync(queue, max, cancellationToken);

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(string queue, int max, CancellationToken cancellationToken) =>
        _deadLetters.ReceiveAsync(queue, max, cancellationToken);

    /// <summary>Releases the shared producer. Each consumer handle owns its own subscription.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _deadLetters.Dispose();
            _producer.Dispose();
        }
    }

    private sealed class ReplyChannel(ReplyAddress address, IConsumerHandle handle) : IReplyChannel
    {
        public ReplyAddress Address { get; } = address;
        public ValueTask DisposeAsync() => handle.DisposeAsync();
    }
}

internal delegate Task<Result<Unit, Error>> KafkaPublish(
    TopicPartition target, Message<string?, byte[]> message, CancellationToken token);
