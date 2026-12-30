using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>
/// Consumes a standard queue with one receiver and our own receive loop (not the SDK's processor): the loop asks for as many messages as there are
/// free slots, so a delivery never waits in the transport for a slot, and a pause cancels the receive in progress at once.
/// </summary>
internal sealed class QueueConsumer(ServiceBusContext context, ConsumeEndpoint endpoint, DeliveryProcessor process, Action<ConsumerEngine>? onClosed)
    : ConsumerEngine(context, endpoint, process, onClosed)
{
    protected override int WorkerCount => 1;

    protected override async Task RunWorkerAsync(int index, CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            // A consumer that has not started yet waits here until it is resumed.
            await Gate.WaitUntilOpenAsync(stop);
            var epoch = Gate.Token;
            var inFlight = new InFlight();
            ServiceBusReceiver? receiver = null;
            try
            {
                receiver = Context.Client.CreateReceiver(Endpoint.Queue, new ServiceBusReceiverOptions
                {
                    ReceiveMode = ServiceBusReceiveMode.PeekLock,
                    PrefetchCount = Context.Options.PrefetchCount,
                });

                failures = 0;
                await ReceiveLoopAsync(receiver, inFlight, stop);
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                failures++;
                await RecoverAsync(exception, failures, epoch, stop);
            }
            finally
            {
                // The deliveries in flight settle through this receiver, so it outlives them.
                await inFlight.WhenIdle;
                await Context.CloseAsync(receiver, Endpoint.Queue);
            }
        }
    }

    // One receiver serves the consumer for as long as it runs, as the SDK's own processor does: the receiver re-opens its link by itself after a failure, so a
    // failed receive is recovered from here, on the same receiver, and never waits for the deliveries in flight (a slow handler would otherwise stall the whole
    // consumer). Pausing and faulting keep the receiver and park the loop at the gate.
    private async Task ReceiveLoopAsync(ServiceBusReceiver receiver, InFlight inFlight, CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            await Gate.WaitUntilOpenAsync(stop);
            var epoch = Gate.Token;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(epoch, stop);
            var held = 0;
            Exception? failure = null;
            try
            {
                await Slots.WaitAsync(linked.Token);
                held = 1;
                while (held < Endpoint.MaxConcurrency && Slots.Wait(0))
                    held++;

                var messages = await receiver.ReceiveMessagesAsync(held, Context.Options.ReceiveWaitTime, linked.Token);
                failures = 0;
                MarkRunning();
                var receivedAt = Context.Time.GetUtcNow();

                for (var i = 0; i < messages.Count; i++)
                {
                    if (stop.IsCancellationRequested || Gate.IsPaused)
                    {
                        // Received just as the consumer paused or stopped: give them back untouched rather than start a delivery.
                        await HandBackAsync(receiver, messages.Skip(i));
                        break;
                    }

                    held--;
                    StartDelivery(JobFor(receiver, messages[i], receivedAt, inFlight), inline: false);
                }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // Paused or stopping: the gate and the loop condition decide what happens next.
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                if (held > 0)
                    Slots.Release(held);
            }

            if (failure is not null)
            {
                failures++;
                await RecoverAsync(failure, failures, epoch, stop);
            }
        }
    }

    private DeliveryJob JobFor(ServiceBusReceiver receiver, ServiceBusReceivedMessage message, DateTimeOffset receivedAt, InFlight inFlight) => new()
    {
        Receiver = receiver,
        Message = message,
        Delivery = ServiceBusMessageMapper.ToDelivery(message, Endpoint.Queue),
        ReceivedAt = receivedAt,
        Tracker = inFlight,
        Release = () => Slots.Release(),
    };
}
