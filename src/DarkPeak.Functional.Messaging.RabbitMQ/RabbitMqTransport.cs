using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace DarkPeak.Functional.Messaging.RabbitMQ;

/// <summary>
/// A RabbitMQ transport using the default exchange, mandatory publishing with publisher confirms, manual
/// acknowledgement, and single-active-consumer queues for ordered endpoints. Reuse one instance per broker.
/// </summary>
public sealed partial class RabbitMqTransport : IMessageTransport, IRequestReplyTransport, IDeadLetterTransport, IAsyncDisposable
{
    private readonly IConnectionFactory _factory;
    private readonly RabbitMqTopology _topology;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _publish = new(1);
    private readonly SemaphoreSlim _receive = new(1);
    private IConnection? _publishing;
    private IConnection? _receiving;
    private IChannel? _publisher;
    private int _disposed;

    /// <summary>Creates a transport. Connections are opened on first use and owned by the transport.</summary>
    /// <param name="factory">A connection factory with automatic connection and topology recovery enabled.</param>
    /// <param name="declareQueues">Declare durable queues, or use externally provisioned topology when false.</param>
    /// <param name="useQuorumQueues">Use quorum rather than classic source queues when declaring topology.</param>
    /// <param name="logger">Optional transport logger.</param>
    public RabbitMqTransport(IConnectionFactory factory, bool declareQueues = true, bool useQuorumQueues = false,
        ILogger<RabbitMqTransport>? logger = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _topology = new RabbitMqTopology(declareQueues, useQuorumQueues);
        _logger = logger ?? NullLogger<RabbitMqTransport>.Instance;
    }

    /// <inheritdoc />
    public string System => "rabbitmq";

    private async Task<IConnection> ReceivingAsync(CancellationToken token)
    {
        await _receive.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return _receiving ??= await _factory.CreateConnectionAsync(token);
        }
        finally
        {
            _receive.Release();
        }
    }

    private async Task<IChannel> CreatePublisherAsync(CancellationToken token)
    {
        _publishing ??= await _factory.CreateConnectionAsync(token);
        return await _publishing.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);
    }

    /// <summary>Publishes immediately. Use the outbox for scheduled sends; TTL tiers are reserved for retries.</summary>
    /// <inheritdoc />
    public Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (message.DeliverAfter is { } delay && delay > TimeSpan.Zero)
            return Task.FromResult(Result.Failure<Unit, Error>(new PublishError
            {
                Destination = message.Destination,
                Code = PublishError.DeliverAfterUnsupportedCode,
                Message = "RabbitMQ does not support scheduled sends. Use the outbox to defer dispatch.",
            }));

        return PublishAsync(message, isCopy: false, cancellationToken);
    }

    internal async Task<Result<Unit, Error>> PublishAsync(OutboundMessage message, bool isCopy, CancellationToken cancellationToken)
    {
        // RabbitMQ.Client channels must not be shared by concurrent publishers. This also serializes
        // channel selection with opening and removing direct reply-to consumers.
        await _publish.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var properties = RabbitMqEnvelope.Properties(message);
            IChannel channel;
            if (!isCopy && message.ReplyTo is { } address && _replies.TryGetValue(address.Destination, out var replies))
            {
                channel = replies.Channel;
                properties.ReplyTo = RabbitMqTopology.DirectReply;
            }
            else
            {
                if (_publisher is { IsOpen: false })
                {
                    await _publisher.DisposeAsync();
                    _publisher = null;
                }
                channel = _publisher ??= await CreatePublisherAsync(cancellationToken);
            }

            var route = message.Destination;
            var direct = !isCopy && route.StartsWith(RabbitMqTopology.DirectReply + ".", StringComparison.Ordinal);
            if (message.DeliverAfter is { } delay && delay > TimeSpan.Zero)
                route = await _topology.DelayQueueAsync(channel, route, delay, cancellationToken);

            // Direct reply-to is volatile and older brokers return mandatory replies as unroutable.
            // All ordinary messages, including every retry and dead-letter copy, must be routed.
            await channel.BasicPublishAsync("", route, mandatory: !direct, properties, message.Body, cancellationToken);
            return Result.Success<Unit, Error>(Unit.Value);
        }
        catch (Exception ex) when (BrokerFailure(ex, cancellationToken))
        {
            PublishFailed(_logger, ex.GetType().Name);
            return Result.Failure<Unit, Error>(new PublishError
            {
                Destination = message.Destination,
                Message = $"RabbitMQ did not confirm the publish ({ex.GetType().Name}).",
            });
        }
        finally
        {
            _publish.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Queue) || endpoint.MaxConcurrency is < 1 or > ushort.MaxValue ||
            endpoint.MaxInFlightPerKey < 1 || endpoint.MaxDeliveryAttempts is < 1 or int.MaxValue)
            return Result.Failure<IConsumerHandle, Error>(new MessagingConfigurationError
            {
                Message = "RabbitMQ requires a named queue, concurrency from 1 to 65535 and positive delivery limits.",
            });

        try
        {
            var connection = await ReceivingAsync(cancellationToken);
            var channel = await connection.CreateChannelAsync(new CreateChannelOptions(false, false,
                consumerDispatchConcurrency: 1), cancellationToken);
            var handle = new RabbitMqConsumer(this, connection, channel, endpoint, process, _logger);
            try
            {
                await _topology.DeclareAsync(channel, endpoint, cancellationToken);
                await handle.StartAsync(cancellationToken);
                return Result.Success<IConsumerHandle, Error>(handle);
            }
            catch
            {
                await handle.DisposeAsync();
                throw;
            }
        }
        catch (Exception ex) when (BrokerFailure(ex, cancellationToken))
        {
            return Result.Failure<IConsumerHandle, Error>(new MessagingConfigurationError
            {
                Message = $"RabbitMQ could not start the consumer. Check the queue and its arguments ({ex.GetType().Name}).",
            });
        }
    }

    internal static bool BrokerFailure(Exception exception, CancellationToken token) =>
        exception is RabbitMQClientException or IOException or TimeoutException or InvalidOperationException
            or ArgumentException or NotSupportedException or OverflowException ||
        (exception is OperationCanceledException && !token.IsCancellationRequested);

    /// <summary>Closes both connections and every channel they own. Stop consumers before disposing the transport.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _publish.WaitAsync();
        _replies.Clear();
        _publish.Release();
        await _receive.WaitAsync();
        _receive.Release();

        // Connection shutdown drains consumer callbacks, which may themselves attempt a send.
        // Never wait for those callbacks under the publishing semaphore.
        try
        {
            if (_publishing is not null)
                await _publishing.DisposeAsync();
        }
        finally
        {
            if (_receiving is not null)
                await _receiving.DisposeAsync();
        }
    }

    [LoggerMessage(301, LogLevel.Warning, "RabbitMQ publish was not confirmed ({ErrorType}).")]
    private static partial void PublishFailed(ILogger logger, string errorType);
}
