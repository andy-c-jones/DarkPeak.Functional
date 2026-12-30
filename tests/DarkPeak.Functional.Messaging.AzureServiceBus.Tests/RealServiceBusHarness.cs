using Azure.Messaging.ServiceBus;
using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

/// <summary>
/// The contract harness over the Service Bus emulator (see <see cref="EmulatorGuard"/>: it refuses anything else). Entities are pre-provisioned (the transport never creates one): <c>dpf-q-01</c> to <c>dpf-q-16</c>
/// are plain queues, <c>dpf-s-01</c> to <c>dpf-s-04</c> have sessions enabled, and <c>dpf-replies</c> is the session-enabled reply queue with a
/// short default time to live. A test takes the next queue of its kind round-robin and the harness drains it (and its dead-letter queue) when the
/// test ends, so a queue is clean when it comes round again. A message that is scheduled but not yet due when a test ends is the one thing a drain
/// cannot see; the pool is larger than the number of tests that use it, so a queue does not come round within one run.
/// </summary>
internal sealed class RealServiceBusHarness : ITransportHarness
{
    public const string ConnectionStringVariable = "DARKPEAK_SERVICEBUS_CONNECTION_STRING";
    public const string ReplyQueue = "dpf-replies";

    private const int PlainQueues = 16;
    private const int SessionQueues = 4;

    private static int s_plain = -1;
    private static int s_ordered = -1;

    private readonly ServiceBusClient _client;
    private readonly ServiceBusTransport _transport;
    private readonly List<(string Queue, bool Ordered)> _used = [];

    public RealServiceBusHarness(string connectionString)
    {
        EmulatorGuard.ThrowUnlessEmulator(connectionString);
        _client = new ServiceBusClient(connectionString);
        _transport = new ServiceBusTransport(
            _client,
            new ServiceBusTransportOptions
            {
                ReplyQueue = ReplyQueue,
                ReceiveWaitTime = TimeSpan.FromSeconds(2),
                SessionIdleTimeout = TimeSpan.FromSeconds(2),
                ShutdownGracePeriod = TimeSpan.FromSeconds(10),
                DeadLetterWaitTime = TimeSpan.FromSeconds(1),
            });
    }

    public IMessageTransport Transport => _transport;

    public IRequestReplyTransport RequestReply => _transport;

    public IDeadLetterTransport DeadLetters => _transport;

    public string? UnroutableDestination => "dpf-does-not-exist";

    public TimeSpan Patience => TimeSpan.FromSeconds(30);

    public TimeSpan Quiet => TimeSpan.FromSeconds(2);

    public TimeSpan ShortDelay => TimeSpan.FromSeconds(2);

    public string NewQueue() => Take($"dpf-q-{(Interlocked.Increment(ref s_plain) % PlainQueues) + 1:00}", ordered: false);

    public string NewOrderedQueue() => Take($"dpf-s-{(Interlocked.Increment(ref s_ordered) % SessionQueues) + 1:00}", ordered: true);

    public async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync();
        foreach (var (queue, ordered) in _used)
            await DrainAsync(queue, ordered);

        await _client.DisposeAsync();
    }

    private string Take(string queue, bool ordered)
    {
        _used.Add((queue, ordered));
        return queue;
    }

    private async Task DrainAsync(string queue, bool ordered)
    {
        try
        {
            if (ordered)
            {
                await DrainSessionsAsync(queue);
            }
            else
            {
                await using var receiver = _client.CreateReceiver(queue);
                await DrainAsync(receiver);
            }

            await using var deadLetters = _client.CreateReceiver(queue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
            await DrainAsync(deadLetters);
        }
        catch (Exception)
        {
            // Best effort: a queue that cannot be drained only matters if it comes round again within the run.
        }
    }

    private async Task DrainSessionsAsync(string queue)
    {
        while (true)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            ServiceBusSessionReceiver session;
            try
            {
                session = await _client.AcceptNextSessionAsync(queue, cancellationToken: timeout.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ServiceBusException)
            {
                return;
            }

            await using (session)
                await DrainAsync(session);
        }
    }

    private static async Task DrainAsync(ServiceBusReceiver receiver)
    {
        while (true)
        {
            var messages = await receiver.ReceiveMessagesAsync(100, TimeSpan.FromMilliseconds(500));
            if (messages.Count == 0)
                return;

            foreach (var message in messages)
                await receiver.CompleteMessageAsync(message);
        }
    }
}
