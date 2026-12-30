using DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;
using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// The whole transport contract against the in-process Service Bus (Fakes/): it runs on every build with no broker, through the SDK's own types.
// ServiceBusTransportShould runs the same suite against a real namespace or the emulator.
[InheritsTests]
public sealed class FakeServiceBusTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => Task.FromResult<ITransportHarness>(new FakeServiceBusHarness());
}

/// <summary>The contract harness over the fake broker: the transport owns the client, queues are declared on demand.</summary>
internal sealed class FakeServiceBusHarness : ITransportHarness
{
    public const string ReplyQueue = "replies";

    private readonly ServiceBusTransport _transport;
    private int _queues;

    public FakeServiceBusHarness()
    {
        Bus = new FakeServiceBus();
        Bus.AddQueue(ReplyQueue, requiresSession: true);
        _transport = new ServiceBusTransport(
            Bus.CreateClient(),
            new ServiceBusTransportOptions
            {
                ReplyQueue = ReplyQueue,
                ReceiveWaitTime = TimeSpan.FromMilliseconds(250),
                SessionIdleTimeout = TimeSpan.FromMilliseconds(300),
                ShutdownGracePeriod = TimeSpan.FromSeconds(2),
                DeadLetterWaitTime = TimeSpan.FromMilliseconds(150),
            },
            ownsClient: true);
    }

    public FakeServiceBus Bus { get; }

    public IMessageTransport Transport => _transport;

    public IRequestReplyTransport RequestReply => _transport;

    public IDeadLetterTransport DeadLetters => _transport;

    public string? UnroutableDestination => "does-not-exist";

    public TimeSpan Patience => TimeSpan.FromSeconds(10);

    public TimeSpan Quiet => TimeSpan.FromMilliseconds(300);

    public TimeSpan ShortDelay => TimeSpan.FromMilliseconds(400);

    public string NewQueue() => Declare(requiresSession: false);

    public string NewOrderedQueue() => Declare(requiresSession: true);

    public ValueTask DisposeAsync() => _transport.DisposeAsync();

    private string Declare(bool requiresSession)
    {
        var name = $"{(requiresSession ? "ordered" : "queue")}-{Interlocked.Increment(ref _queues)}";
        Bus.AddQueue(name, requiresSession);
        return name;
    }
}
