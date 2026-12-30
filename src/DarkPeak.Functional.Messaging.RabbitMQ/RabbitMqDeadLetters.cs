using RabbitMQ.Client;

namespace DarkPeak.Functional.Messaging.RabbitMQ;

public sealed partial class RabbitMqTransport
{
    /// <summary>
    /// Reads without acknowledgement and returns the deliveries by closing the channel. RabbitMQ has no
    /// non-destructive peek; requeueing can change the order and briefly hides the messages from other readers.
    /// </summary>
    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(
        string queue, int max, CancellationToken cancellationToken)
    {
        try
        {
            var connection = await ReceivingAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            var messages = await ReadDeadLettersAsync(channel, queue, max, cancellationToken);
            return Result.Success<IReadOnlyList<DeadLetteredMessage>, Error>([.. messages.Select(item => item.Message)]);
        }
        catch (Exception ex) when (BrokerFailure(ex, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<DeadLetteredMessage>, Error>(DeadLetterFailure(ex));
        }
    }

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(
        string queue, int max, CancellationToken cancellationToken)
    {
        try
        {
            var connection = await ReceivingAsync(cancellationToken);
            var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            var batch = new LeaseBatch(channel);
            try
            {
                var messages = await ReadDeadLettersAsync(channel, queue, max, cancellationToken);
                return Result.Success<IReadOnlyList<IDeadLetterLease>, Error>(await batch.LeasesAsync(messages));
            }
            catch
            {
                await batch.CloseAsync();
                throw;
            }
        }
        catch (Exception ex) when (BrokerFailure(ex, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(DeadLetterFailure(ex));
        }
    }

    private static async Task<List<(ulong Tag, DeadLetteredMessage Message)>> ReadDeadLettersAsync(
        IChannel channel, string queue, int max, CancellationToken token)
    {
        var messages = new List<(ulong, DeadLetteredMessage)>();
        var dead = RabbitMqTopology.DeadLetters(queue);
        while (messages.Count < max && await channel.BasicGetAsync(dead, autoAck: false, token) is { } result)
            messages.Add((result.DeliveryTag, RabbitMqEnvelope.DeadLetter(queue, result)));
        return messages;
    }

    private static MessagingError DeadLetterFailure(Exception ex) =>
        new() { Message = $"RabbitMQ dead-letter operation failed ({ex.GetType().Name})." };

    // BasicGet tags are channel-scoped: all leases in a batch share the channel until its last settlement.
    private sealed class LeaseBatch
    {
        private readonly IChannel _channel;
        private readonly SemaphoreSlim _gate = new(1);
        private volatile bool _lost;
        private bool _closed;
        private int _remaining;

        internal LeaseBatch(IChannel channel)
        {
            _channel = channel;
            channel.ChannelShutdownAsync += (_, _) =>
            {
                _lost = true;
                return Task.CompletedTask;
            };
        }

        internal async Task<IReadOnlyList<IDeadLetterLease>> LeasesAsync(List<(ulong Tag, DeadLetteredMessage Message)> messages)
        {
            if (_lost)
                throw new InvalidOperationException("The dead-letter channel closed while receiving.");
            _remaining = messages.Count;
            if (_remaining == 0)
                await CloseAsync();
            return [.. messages.Select(item => new Lease(this, item.Tag, item.Message))];
        }

        internal async ValueTask CloseAsync()
        {
            if (_closed)
                return;

            _closed = true;
            await _channel.DisposeAsync();
        }

        private sealed class Lease(LeaseBatch batch, ulong tag, DeadLetteredMessage message) : IDeadLetterLease
        {
            private bool _settled;

            public DeadLetteredMessage Message => message;

            public Task<Result<Unit, Error>> RemoveAsync(CancellationToken cancellationToken) =>
                SettleAsync(true, cancellationToken);

            public Task<Result<Unit, Error>> ReleaseAsync(CancellationToken cancellationToken) =>
                SettleAsync(false, cancellationToken);

            private async Task<Result<Unit, Error>> SettleAsync(bool remove, CancellationToken token)
            {
                await batch._gate.WaitAsync(token);
                try
                {
                    if (batch._lost)
                        await batch.CloseAsync();
                    if (_settled || batch._closed)
                        return Result.Failure<Unit, Error>(new MessagingError { Message = "The RabbitMQ lease is no longer active." });

                    _settled = true;
                    if (remove)
                        await batch._channel.BasicAckAsync(tag, multiple: false, token);
                    else
                        await batch._channel.BasicNackAsync(tag, multiple: false, requeue: true, token);

                    if (batch._lost)
                        throw new InvalidOperationException("The dead-letter channel closed during settlement.");
                    if (--batch._remaining == 0)
                        await batch.CloseAsync();
                    return Result.Success<Unit, Error>(Unit.Value);
                }
                catch (Exception ex) when (BrokerFailure(ex, token) || ex is OperationCanceledException)
                {
                    // An interrupted write has an unknown outcome. Closing returns every outstanding lease.
                    batch._lost = true;
                    await batch.CloseAsync();
                    token.ThrowIfCancellationRequested();
                    return Result.Failure<Unit, Error>(DeadLetterFailure(ex));
                }
                finally
                {
                    batch._gate.Release();
                }
            }
        }
    }
}
