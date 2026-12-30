using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DarkPeak.Functional.Messaging.Contracts;
using Testcontainers.Kafka;
using TUnit.Core.Interfaces;

namespace DarkPeak.Functional.Messaging.Kafka.Tests;

[InheritsTests]
[ClassDataSource<KafkaFixture>(Shared = SharedType.PerClass)]
[NotInParallel]
[Category("Docker")]
public sealed class KafkaTransportShould(KafkaFixture fixture) : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() =>
        Task.FromResult<ITransportHarness>(new KafkaHarness(fixture.Servers));

    [Test]
    public async Task Never_create_the_source_or_provision_auxiliary_topics_when_disabled()
    {
        await using var harness = new KafkaHarness(fixture.Servers);
        var missing = harness.UnroutableDestination;
        var probe = new Probe(harness);
        var endpoint = new ConsumeEndpoint { Queue = missing, Name = missing };
        var refused = await harness.Transport.StartConsumingAsync(endpoint, probe.Processor, CancellationToken.None);
        await Assert.That(refused.IsFailure).IsTrue();

        using var external = new KafkaTransport(harness.Options with { DeclareTopology = false });
        var topic = harness.NewQueue();
        var start = await external.StartConsumingAsync(endpoint with { Queue = topic }, probe.Processor, CancellationToken.None);
        await Assert.That(start.IsFailure).IsTrue();
        await Assert.That(harness.Topics().Select(t => t.Topic)).IsEquivalentTo([topic]);
    }

    [Test]
    public async Task Mirror_source_partitions_and_resume_from_the_last_settled_prefix()
    {
        await using var harness = new KafkaHarness(fixture.Servers);
        var topic = harness.NewQueue();
        var endpoint = new ConsumeEndpoint { Queue = topic, Name = topic };
        var probe = new Probe(harness);
        await using (var consumer = await harness.StartAsync(endpoint, probe.Processor))
        {
            await harness.SendAsync(ContractSupport.Message(topic, "before", "one"));
            await probe.NextAsync();
        }

        var topics = harness.Topics();
        await Assert.That(topics.Select(t => t.Topic)).IsEquivalentTo(
            [topic, $"{topic}.dead-letter", $"{topic}.retry.0", $"{topic}.retry.1", $"{topic}.retry.2"]);
        await Assert.That(topics.All(t => t.Partitions.Count == 2 && t.Partitions.All(p => p.Replicas.Length == 1))).IsTrue();

        using var external = new KafkaTransport(harness.Options with { DeclareTopology = false });
        var start = await external.StartConsumingAsync(endpoint, probe.Processor, CancellationToken.None);
        await using var restarted = ((Success<IConsumerHandle, Error>)start).Value;
        await harness.SendAsync(ContractSupport.Message(topic, "after", "one"));
        await Assert.That((await probe.NextAsync()).MessageId).IsEqualTo("after");
    }

    [Test]
    public async Task Revoke_in_flight_records_and_deliver_them_to_the_new_group_member()
    {
        await using var harness = new KafkaHarness(fixture.Servers);
        var queue = harness.NewQueue();
        var endpoint = new ConsumeEndpoint { Name = queue, Queue = queue, MaxConcurrency = 8 };
        var revoked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Probe(harness, async (delivery, _, token) =>
        {
            try
            {
                await finish.Task.WaitAsync(harness.Patience, token);
                return new Acknowledge();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                revoked.TrySetResult(delivery.MessageId);
                throw;
            }
        });
        await using var first = await harness.StartAsync(endpoint, owner.Processor);
        using var producer = new ProducerBuilder<string, byte[]>(harness.Options.Client).Build();
        try
        {
            // Fill every assigned partition. The cooperative assignor may move any subset of them.
            foreach (var topic in harness.Topics().Where(t => !t.Topic.EndsWith(".dead-letter", StringComparison.Ordinal)))
            {
                foreach (var partition in topic.Partitions)
                    await producer.ProduceAsync(new TopicPartition(topic.Topic, partition.PartitionId),
                        new Message<string, byte[]> { Value = [42] });
            }

            for (var i = 0; i < endpoint.MaxConcurrency; i++)
                await owner.NextAsync();

            var other = new Probe(harness);
            await using var second = await harness.StartAsync(endpoint, other.Processor);
            var returned = await revoked.Task.WaitAsync(harness.Patience);
            var seen = await harness.UntilAsync(() => Task.FromResult(other.Seen), list => list.Any(d => d.MessageId == returned));
            await Assert.That(seen.Any(d => d.MessageId == returned)).IsTrue();
        }
        finally
        {
            finish.TrySetResult();
        }
    }
}

public sealed class KafkaFixture : IAsyncInitializer, IAsyncDisposable
{
    private readonly KafkaContainer _container = new KafkaBuilder("confluentinc/cp-kafka:7.7.1")
        .WithKRaft()
        .WithEnvironment("KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS", "0")
        .Build();

    public string Servers => _container.GetBootstrapAddress();
    public Task InitializeAsync() => _container.StartAsync();
    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

internal sealed class KafkaHarness : ITransportHarness
{
    private readonly string _prefix = $"contract-{Guid.NewGuid():N}";
    private readonly KafkaTransport _transport;
    private readonly IAdminClient _admin;

    internal KafkaHarness(string servers)
    {
        Options = new KafkaTransportOptions
        {
            Client = new ClientConfig { BootstrapServers = servers },
            ReplyTopic = $"{_prefix}.replies",
        };
        _admin = new AdminClientBuilder(Options.Client).Build();
        _transport = new KafkaTransport(Options);
    }

    internal KafkaTransportOptions Options { get; }
    public IMessageTransport Transport => _transport;
    public IRequestReplyTransport RequestReply => _transport;
    public IDeadLetterTransport DeadLetters => _transport;
    public bool SupportsDeliverAfter => false;
    public string UnroutableDestination => $"{_prefix}.missing";
    public TimeSpan Patience => TimeSpan.FromSeconds(45);
    public TimeSpan Quiet => TimeSpan.FromSeconds(1);
    public TimeSpan ShortDelay => TimeSpan.FromSeconds(2);

    public string NewOrderedQueue() => NewQueue();

    public string NewQueue()
    {
        var name = $"{_prefix}.{Guid.NewGuid():N}";
        var pending = KafkaTopicReadiness.WaitAsync(async readiness =>
        {
            using var admin = new AdminClientBuilder(Options.Client).Build();
            var remaining = readiness.Remaining;
            await admin.CreateTopicsAsync([new TopicSpecification { Name = name, NumPartitions = 2, ReplicationFactor = 1 }],
                new CreateTopicsOptions { OperationTimeout = remaining, RequestTimeout = remaining });
            await readiness.PollAsync(admin.GetMetadata, new Dictionary<string, int> { [name] = 2 }, _ => { });
        }, Patience, TimeProvider.System, CancellationToken.None).GetAwaiter().GetResult();
        return pending == ErrorCode.NoError ? name : throw new TimeoutException($"Kafka source topic was not ready ({pending}).");
    }

    internal List<TopicMetadata> Topics() =>
        [.. _admin.GetMetadata(Patience).Topics.Where(t => t.Topic.StartsWith(_prefix, StringComparison.Ordinal))];

    public async ValueTask DisposeAsync()
    {
        using (_admin)
        {
            _transport.Dispose();
            var topics = Topics();
            if (topics.Count > 0)
                await _admin.DeleteTopicsAsync(topics.Select(topic => topic.Topic));
        }
    }
}
