using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

public sealed partial class ServiceBusTransport
{
    // Replies are small and unordered, so a window of this many is plenty; the channel's processor only completes a waiting request.
    private const int ReplyConcurrency = 8;

    /// <summary>
    /// Opens a reply channel: a session with a unique id on <see cref="ServiceBusTransportOptions.ReplyQueue"/>, which must be provisioned with sessions
    /// enabled. The channel's <see cref="IReplyChannel.Address"/> is the reply queue and that session id; a responder sends its reply to the queue with the
    /// session id as the ordering key, and it reaches only this channel. Disposing the channel releases the session; replies that arrive afterwards wait on
    /// the queue until its time to live removes them. Fails with a <see cref="MessagingConfigurationError"/> when no reply queue is configured.
    /// </summary>
    /// <param name="onReply">Called for every reply.</param>
    /// <param name="cancellationToken">Cancels opening the channel.</param>
    /// <returns>The channel, or why it could not open.</returns>
    public async Task<Result<IReplyChannel, Error>> OpenReplyChannelAsync(DeliveryProcessor onReply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onReply);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (_options.ReplyQueue is not { } queue)
        {
            return Result.Failure<IReplyChannel, Error>(Invalid(
                "REPLY_QUEUE_NOT_CONFIGURED",
                "Request/reply over Azure Service Bus needs ServiceBusTransportOptions.ReplyQueue: the name of a session-enabled queue you provision for replies."));
        }

        var sessionId = $"dpf-reply-{Guid.NewGuid():N}";
        ServiceBusSessionReceiver receiver;
        try
        {
            receiver = await _client.AcceptSessionAsync(
                queue, sessionId, new ServiceBusSessionReceiverOptions { PrefetchCount = 0 }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result.Failure<IReplyChannel, Error>(ServiceBusFailures.ToConsumerError(exception, queue));
        }

        var endpoint = new ConsumeEndpoint
        {
            Queue = queue,
            Name = "servicebus-replies",
            MaxConcurrency = ReplyConcurrency,
            MaxInFlightPerKey = ReplyConcurrency,
        };

        var consumer = new SessionConsumer(_context, endpoint, onReply, Closed, sessionId, receiver);
        try
        {
            Register(consumer);
        }
        catch
        {
            // The session was accepted before the consumer existed, and only a running consumer would release it.
            await _context.CloseAsync(receiver, queue);
            throw;
        }

        _logger.ReplyChannelOpened(queue);
        return Result.Success<IReplyChannel, Error>(new ReplyChannel(consumer, new ReplyAddress(queue, sessionId), queue, _logger));
    }

    private sealed class ReplyChannel(ConsumerEngine consumer, ReplyAddress address, string queue, ILogger logger) : IReplyChannel
    {
        private int _disposed;

        public ReplyAddress Address { get; } = address;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await consumer.DisposeAsync();
            logger.ReplyChannelClosed(queue);
        }
    }
}
