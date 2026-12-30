using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

public sealed partial class ServiceBusTransport
{
    /// <summary>
    /// Starts consuming a queue. An unordered endpoint is read with one receiver and a loop that keeps up to <see cref="ConsumeEndpoint.MaxConcurrency"/>
    /// deliveries in flight; an ordered endpoint needs a session-enabled queue, takes sessions (one per unit of concurrency) and keeps a window of
    /// <see cref="ConsumeEndpoint.MaxInFlightPerKey"/> deliveries of a session in the processor, entered in sequence order. Starting fails when the queue does
    /// not exist, the credential is refused or the queue's session setting does not match the endpoint; any other problem shows up in the handle's status.
    /// </summary>
    /// <param name="endpoint">What to consume and how.</param>
    /// <param name="process">Called once per delivery.</param>
    /// <param name="cancellationToken">Cancels starting, not the consumer.</param>
    /// <returns>The handle, or why the consumer could not start.</returns>
    public async Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(process);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(endpoint.Queue))
            return Result.Failure<IConsumerHandle, Error>(Invalid("QUEUE_REQUIRED", "A consumer needs a queue name."));

        if (endpoint.MaxConcurrency < 1)
            return Result.Failure<IConsumerHandle, Error>(Invalid("CONCURRENCY_INVALID", $"The consumer's maximum concurrency must be at least 1 (it is {endpoint.MaxConcurrency})."));

        if (endpoint.Ordered && endpoint.MaxInFlightPerKey < 1)
            return Result.Failure<IConsumerHandle, Error>(Invalid("WINDOW_INVALID", $"The window of an ordered consumer must be at least 1 (it is {endpoint.MaxInFlightPerKey})."));

        if (await ProbeAsync(endpoint, cancellationToken) is { } failure)
            return Result.Failure<IConsumerHandle, Error>(failure);

        ConsumerEngine consumer = endpoint.Ordered
            ? new SessionConsumer(_context, endpoint, process, Closed)
            : new QueueConsumer(_context, endpoint, process, Closed);

        _consumers.TryAdd(consumer, 0);
        consumer.Start();
        return Result.Success<IConsumerHandle, Error>(consumer);
    }

    // Best effort, and only for what cannot fix itself: a missing or disabled queue, a refused credential, a queue whose session setting does not match.
    // A transient failure does not fail the start; the consumer retries it and reports it through its status.
    private async Task<Error?> ProbeAsync(ConsumeEndpoint endpoint, CancellationToken cancellationToken)
    {
        ServiceBusReceiver? receiver = null;
        try
        {
            if (endpoint.Ordered)
            {
                receiver = await _client.AcceptSessionAsync(
                    endpoint.Queue,
                    $"dpf-probe-{Guid.NewGuid():N}",
                    new ServiceBusSessionReceiverOptions { PrefetchCount = 0 },
                    cancellationToken);
            }
            else
            {
                receiver = _client.CreateReceiver(endpoint.Queue, new ServiceBusReceiverOptions { PrefetchCount = 0 });
                await receiver.PeekMessageAsync(cancellationToken: cancellationToken);
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (ServiceBusFailures.IsMisconfiguration(exception))
        {
            return ServiceBusFailures.ToConsumerError(exception, endpoint.Queue);
        }
        catch (Exception exception)
        {
            _logger.StartProbeFailed(endpoint.Queue, ServiceBusFailures.Reason(exception), exception.GetType().Name);
            return null;
        }
        finally
        {
            await _context.CloseAsync(receiver, endpoint.Queue);
        }
    }

    private static MessagingConfigurationError Invalid(string code, string message) => new() { Code = code, Message = message };
}
