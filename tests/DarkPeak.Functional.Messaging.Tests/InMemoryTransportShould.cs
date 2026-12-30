using DarkPeak.Functional.Messaging.Contracts;
using DarkPeak.Functional.Messaging.InMemory;

namespace DarkPeak.Functional.Messaging.Tests;

// The reference run of the transport contract: the in-memory transport must pass exactly what RabbitMQ, Service Bus, SQS and Kafka must pass.
[InheritsTests]
public sealed class InMemoryTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => Task.FromResult<ITransportHarness>(new Harness());

    private sealed class Harness : ITransportHarness
    {
        private readonly InMemoryTransport _transport = new();

        public IMessageTransport Transport => _transport;

        public IRequestReplyTransport RequestReply => _transport;

        public IDeadLetterTransport DeadLetters => _transport;

        public string? UnroutableDestination => null;

        public TimeSpan Patience => TimeSpan.FromSeconds(10);

        public TimeSpan Quiet => TimeSpan.FromMilliseconds(300);

        public TimeSpan ShortDelay => TimeSpan.FromMilliseconds(400);

        public string NewQueue() => $"queue-{Guid.NewGuid():N}";

        public string NewOrderedQueue() => NewQueue();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
