using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace DarkPeak.Functional.Messaging.RabbitMQ;

public sealed partial class RabbitMqTransport
{
    private readonly Dictionary<string, ReplyChannel> _replies = new();

    /// <summary>
    /// Opens a direct reply-to consumer. Opening requires permission to create and delete one temporary
    /// exclusive queue, even when durable queue declaration is disabled. Replies are inherently at most once.
    /// </summary>
    /// <inheritdoc />
    public async Task<Result<IReplyChannel, Error>> OpenReplyChannelAsync(DeliveryProcessor onReply, CancellationToken cancellationToken)
    {
        await _publish.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var channel = await CreatePublisherAsync(cancellationToken);
            try
            {
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, args) =>
                {
                    try
                    {
                        await onReply(RabbitMqEnvelope.Read(args.RoutingKey, args.BasicProperties, args.Body,
                            args.Redelivered), args.CancellationToken);
                    }
                    catch (Exception ex)
                    {
                        // Direct reply-to requires auto-ack: no delivery tag exists to requeue a failed callback.
                        ReplyFailed(_logger, ex.GetType().Name);
                    }
                };
                await channel.BasicConsumeAsync(RabbitMqTopology.DirectReply, autoAck: true, consumer, cancellationToken);
                var address = await DiscoverAddressAsync(channel, cancellationToken);
                var replies = new ReplyChannel(this, channel, new ReplyAddress(address));
                _replies.Add(address, replies);
                return Result.Success<IReplyChannel, Error>(replies);
            }
            catch
            {
                await channel.DisposeAsync();
                throw;
            }
        }
        catch (Exception ex) when (BrokerFailure(ex, cancellationToken))
        {
            return Result.Failure<IReplyChannel, Error>(new MessagingError
            {
                Message = $"RabbitMQ could not open the direct reply channel ({ex.GetType().Name}).",
            });
        }
        finally
        {
            _publish.Release();
        }
    }

    private static async Task<string> DiscoverAddressAsync(IChannel channel, CancellationToken token)
    {
        // The pseudo-queue is identical for every requester. The broker rewrites ReplyTo to the actual,
        // opaque routing key only at publish time. Read it once so Address works before the first request.
        var probe = await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true,
            arguments: new Dictionary<string, object?> { ["x-expires"] = 60000 }, cancellationToken: token);
        try
        {
            var properties = new BasicProperties { ReplyTo = RabbitMqTopology.DirectReply };
            await channel.BasicPublishAsync("", probe.QueueName, mandatory: true, properties, ReadOnlyMemory<byte>.Empty, token);
            var result = await channel.BasicGetAsync(probe.QueueName, autoAck: true, token);
            return result?.BasicProperties.ReplyTo is { } route &&
                route.StartsWith(RabbitMqTopology.DirectReply + ".", StringComparison.Ordinal)
                ? route
                : throw new InvalidOperationException("The broker did not assign a direct reply address.");
        }
        finally
        {
            if (channel.IsOpen)
                await channel.QueueDeleteAsync(probe.QueueName, ifUnused: false, ifEmpty: false, cancellationToken: CancellationToken.None);
        }
    }

    private sealed class ReplyChannel(RabbitMqTransport transport, IChannel channel, ReplyAddress address) : IReplyChannel
    {
        public ReplyAddress Address => address;
        internal IChannel Channel => channel;

        public async ValueTask DisposeAsync()
        {
            await transport._publish.WaitAsync();
            try
            {
                if (!transport._replies.Remove(address.Destination))
                    return;
            }
            finally
            {
                transport._publish.Release();
            }

            await channel.DisposeAsync();
        }
    }

    [LoggerMessage(302, LogLevel.Error, "RabbitMQ direct reply callback failed ({ErrorType}); the reply cannot be redelivered.")]
    private static partial void ReplyFailed(ILogger logger, string errorType);
}
