using DarkPeak.Functional.Messaging.Contracts;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using TUnit.Core.Interfaces;

namespace DarkPeak.Functional.Messaging.RabbitMQ.Tests;

[InheritsTests]
[ClassDataSource<RabbitMqFixture>(Shared = SharedType.PerClass)]
public sealed class RabbitMqTransportShould(RabbitMqFixture fixture) : TransportContract
{
    protected override async Task<ITransportHarness> CreateHarnessAsync()
    {
        var harness = new Harness(fixture.Factory);
        try
        {
            await harness.DeclareAsync();
            return harness;
        }
        catch
        {
            await harness.DisposeAsync();
            throw;
        }
    }

    private sealed class Harness(ConnectionFactory factory) : ITransportHarness
    {
        private readonly RabbitMqTransport _transport = new(factory);
        private readonly string _queue = $"contract-{Guid.NewGuid():N}";
        private readonly string _ordered = $"ordered-{Guid.NewGuid():N}";

        public IMessageTransport Transport => _transport;
        public IRequestReplyTransport RequestReply => _transport;
        public IDeadLetterTransport DeadLetters => _transport;
        public string UnroutableDestination => $"absent-{Guid.NewGuid():N}";
        public bool SupportsDeliverAfter => false;
        public TimeSpan Patience => TimeSpan.FromSeconds(15);
        public TimeSpan Quiet => TimeSpan.FromMilliseconds(400);
        public TimeSpan ShortDelay => TimeSpan.FromMilliseconds(500);

        public string NewQueue() => _queue;
        public string NewOrderedQueue() => _ordered;

        public async Task DeclareAsync()
        {
            // Use the provider's declarations, including the immutable single-active-consumer flag,
            // before the suite preloads messages. Both queues are empty and private to this test.
            foreach (var queue in new[] { _queue, _ordered })
            {
                var endpoint = new ConsumeEndpoint { Queue = queue, Name = queue, Ordered = queue == _ordered };
                await using var consumer = await this.StartAsync(endpoint, new Probe(this).Processor);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _transport.DisposeAsync();
            await using var connection = await factory.CreateConnectionAsync();
            await using var channel = await connection.CreateChannelAsync();
            foreach (var queue in new[] { _queue, _ordered })
            {
                await channel.QueueDeleteAsync($"{queue}.retry.500", ifUnused: false, ifEmpty: false);
                await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false);
                await channel.QueueDeleteAsync($"{queue}.dead-letter", ifUnused: false, ifEmpty: false);
            }
        }
    }
}

public sealed class RabbitMqFixture : IAsyncInitializer, IAsyncDisposable
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4.2-alpine").Build();

    public ConnectionFactory Factory => new() { Uri = new Uri(_container.GetConnectionString()) };

    public Task InitializeAsync() => _container.StartAsync();

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
