using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

// The whole transport contract against the in-memory SQS: it runs everywhere, with no broker, and checks the transport's own logic.
// SqsTransportShould runs the same contract against ElasticMQ in CI, which checks that the SQS protocol the fake implements is the one the
// real service speaks.
[InheritsTests]
public sealed class SqsTransportAgainstFakeShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => Task.FromResult<ITransportHarness>(new FakeSqsHarness());

    private sealed class FakeSqsHarness : ITransportHarness
    {
        private readonly FakeSqsBroker _broker = new();
        private readonly SqsTransport _transport;
        private readonly SqsQueues _topology;

        public FakeSqsHarness()
        {
            var options = new SqsOptions { ReceiveWait = TimeSpan.FromSeconds(1), ReplyPollWait = TimeSpan.FromSeconds(1) };
            _transport = new SqsTransport(_broker.Client, options);
            _topology = new SqsQueues(_broker.Client, options, TimeProvider.System, NullLogger.Instance);
        }

        public IMessageTransport Transport => _transport;

        public IRequestReplyTransport RequestReply => _transport;

        public IDeadLetterTransport DeadLetters => _transport;

        public string? UnroutableDestination => $"missing-{Guid.NewGuid():N}";

        public TimeSpan Patience => TimeSpan.FromSeconds(20);

        public TimeSpan Quiet => TimeSpan.FromSeconds(1);

        public TimeSpan ShortDelay => TimeSpan.FromSeconds(2);

        public string NewQueue() => Declare($"q-{Guid.NewGuid():N}", ordered: false);

        public string NewOrderedQueue() => Declare($"q-{Guid.NewGuid():N}.fifo", ordered: true);

        public ValueTask DisposeAsync() => _transport.DisposeAsync();

        // The queue and its dead-letter queue are declared the way the transport declares them for a consumer, which a test that sends
        // before it consumes needs.
        private string Declare(string name, bool ordered)
        {
            _topology
                .PrepareConsumerAsync(new ConsumeEndpoint { Queue = name, Name = name, Ordered = ordered }, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            return name;
        }
    }
}
