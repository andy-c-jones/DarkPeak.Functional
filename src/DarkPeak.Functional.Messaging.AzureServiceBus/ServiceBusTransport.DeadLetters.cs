using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

public sealed partial class ServiceBusTransport
{
    /// <summary>
    /// Reads up to <paramref name="max"/> messages of a queue's dead-letter sub-queue without locking or removing them, oldest first (by sequence
    /// number), with the reason, the failure type and the original queue the transport recorded when it dead-lettered them (a message the broker
    /// dead-lettered itself shows the broker's reason).
    /// </summary>
    /// <param name="queue">The source queue, not its dead-letter sub-queue.</param>
    /// <param name="max">The most to read.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The dead letters, or why they could not be read.</returns>
    public async Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(string queue, int max, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var found = new List<DeadLetteredMessage>();
        if (max == 0)
            return Result.Success<IReadOnlyList<DeadLetteredMessage>, Error>(found);

        ServiceBusReceiver? receiver = null;
        try
        {
            receiver = DeadLetterReceiver(queue);
            long? from = null;
            while (found.Count < max)
            {
                var page = await receiver.PeekMessagesAsync(max - found.Count, from, cancellationToken);
                if (page.Count == 0)
                    break;

                found.AddRange(page.Select(message => ServiceBusMessageMapper.ToDeadLettered(message, queue)));
                from = page[^1].SequenceNumber + 1;
            }

            return Result.Success<IReadOnlyList<DeadLetteredMessage>, Error>(found);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result.Failure<IReadOnlyList<DeadLetteredMessage>, Error>(ServiceBusFailures.ToConsumerError(exception, queue));
        }
        finally
        {
            await _context.CloseAsync(receiver, queue);
        }
    }

    /// <summary>
    /// Takes up to <paramref name="max"/> messages off a queue's dead-letter sub-queue under a lock, which the transport renews (up to
    /// <see cref="ServiceBusTransportOptions.MaxLockRenewalDuration"/>) until the lease is removed or released. It keeps receiving until it has
    /// <paramref name="max"/> messages or the sub-queue yields nothing for <see cref="ServiceBusTransportOptions.DeadLetterWaitTime"/>.
    /// </summary>
    /// <param name="queue">The source queue, not its dead-letter sub-queue.</param>
    /// <param name="max">The most to take.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One lease per message taken, or why they could not be taken.</returns>
    public async Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(string queue, int max, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var taken = new List<(ServiceBusReceivedMessage Message, DateTimeOffset ReceivedAt)>();
        if (max == 0)
            return Result.Success<IReadOnlyList<IDeadLetterLease>, Error>([]);

        ServiceBusReceiver? receiver = null;
        try
        {
            receiver = DeadLetterReceiver(queue);
            while (taken.Count < max)
            {
                var page = await receiver.ReceiveMessagesAsync(max - taken.Count, _options.DeadLetterWaitTime, cancellationToken);
                if (page.Count == 0)
                    break;

                var receivedAt = _time.GetUtcNow();
                taken.AddRange(page.Select(message => (message, receivedAt)));
            }
        }
        catch (Exception exception)
        {
            // What was taken goes back at once instead of staying locked until the lock lapses.
            foreach (var (message, _) in taken)
            {
                try
                {
                    await receiver!.AbandonMessageAsync(message, null, CancellationToken.None);
                }
                catch (Exception abandonFailure)
                {
                    _logger.SettleFailed("abandon", ServiceBusMessageMapper.LogicalIdOf(message, queue), queue, ServiceBusFailures.Reason(abandonFailure));
                }
            }

            await _context.CloseAsync(receiver, queue);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;

            return Result.Failure<IReadOnlyList<IDeadLetterLease>, Error>(ServiceBusFailures.ToConsumerError(exception, queue));
        }

        if (taken.Count == 0)
        {
            await _context.CloseAsync(receiver, queue);
            return Result.Success<IReadOnlyList<IDeadLetterLease>, Error>([]);
        }

        var group = new DeadLetterGroup(receiver, queue, _context, taken.Count);
        var leases = new List<IDeadLetterLease>(taken.Count);
        foreach (var (message, receivedAt) in taken)
            leases.Add(new DeadLetterLease(group, message, receivedAt));

        return Result.Success<IReadOnlyList<IDeadLetterLease>, Error>(leases);
    }

    private ServiceBusReceiver DeadLetterReceiver(string queue) => _client.CreateReceiver(
        queue,
        new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter, ReceiveMode = ServiceBusReceiveMode.PeekLock, PrefetchCount = 0 });
}
