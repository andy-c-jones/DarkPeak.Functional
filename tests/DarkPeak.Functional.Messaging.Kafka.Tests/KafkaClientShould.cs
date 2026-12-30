using Confluent.Kafka;
using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.Kafka.Tests;

[InheritsTests]
public sealed class KafkaClientShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => Task.FromResult<ITransportHarness>(new MockKafka());

    [Test]
    public async Task Resolve_the_same_transport_for_all_capabilities_and_refuse_invalid_sends()
    {
        await using var broker = new MockKafka();
        var builder = new MessagingBuilder();
        builder.UseKafka(broker.Servers);
        using var provider = builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        var kafka = provider.GetRequiredService<KafkaTransport>();
        await Assert.That(provider.GetRequiredService<IMessageTransport>()).IsSameReferenceAs(kafka);
        await Assert.That(provider.GetRequiredService<IRequestReplyTransport>()).IsSameReferenceAs(kafka);
        await Assert.That(provider.GetRequiredService<IDeadLetterTransport>()).IsSameReferenceAs(kafka);
        await Assert.That(kafka.System).IsEqualTo("kafka");

        var scheduled = await kafka.SendAsync(ContractSupport.Message("source", "id") with
        {
            DeliverAfter = TimeSpan.FromSeconds(1),
        }, CancellationToken.None);
        await Assert.That(scheduled is Failure<Unit, Error>(PublishError { Code: PublishError.DeliverAfterUnsupportedCode })).IsTrue();
        var invalid = await kafka.SendAsync(ContractSupport.Message("bad topic", "id"), CancellationToken.None);
        await Assert.That(invalid is Failure<Unit, Error>(PublishError { Destination: "bad topic" })).IsTrue();
    }

    [Test]
    public async Task Confirm_the_counted_retry_and_dead_letter_with_the_original_envelope()
    {
        await using var broker = new MockKafka();
        var queue = broker.NewQueue();
        using var transport = new KafkaTransport(broker.Options);
        var endpoint = new ConsumeEndpoint { Queue = queue, Name = "shipping" };
        var sent = ContractSupport.Message(queue, "logical", "key") with
        {
            CorrelationId = "corr",
            ReplyTo = new ReplyAddress("replies", "instance"),
            Headers = new Dictionary<string, string> { [MessagingHeaders.TraceParent] = "trace", ["x-custom"] = "value" },
        };
        var delivered = new TaskCompletionSource<Delivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var consumer = await StartAsync(transport, endpoint, (delivery, _) =>
        {
            if (delivery.DeliveryAttempt == 1)
                return Task.FromResult<Disposition>(new Redeliver(null));
            delivered.TrySetResult(delivery);
            return Task.FromResult<Disposition>(new DeadLetter("MaxDeliveryAttemptsExceeded",
                new UnknownMessageTypeError { Message = new string('x', 240) }));
        });
        await SendAsync(transport, sent);

        var second = await delivered.Task.WaitAsync(MockKafka.Timeout);
        await Assert.That(second.Source).IsEqualTo(queue);
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Assert.That(second.MessageId).IsEqualTo(sent.MessageId);
        await Assert.That(second.CorrelationId).IsEqualTo("corr");
        await Assert.That(second.ReplyTo).IsEqualTo(sent.ReplyTo);
        await Assert.That(second.Headers[MessagingHeaders.TraceParent]).IsEqualTo("trace");
        await Assert.That(second.OrderingKey).IsEqualTo("key");
        await Assert.That(second.Body.Span.SequenceEqual(sent.Body.Span)).IsTrue();
        await consumer.StopAsync(CancellationToken.None);
        await Assert.That(broker.Committed(endpoint)).IsEquivalentTo([1L]);
        await Assert.That(broker.Committed(endpoint with { Queue = $"{queue}.retry.0" })).IsEquivalentTo([1L]);

        var peek = await transport.PeekDeadLettersAsync(queue, 5, CancellationToken.None);
        var dead = Success(peek).Single();
        await Assert.That(dead.Reason).IsEqualTo("MaxDeliveryAttemptsExceeded");
        await Assert.That(dead.ErrorType).IsEqualTo(nameof(UnknownMessageTypeError));
        await Assert.That(dead.ErrorMessage).IsEqualTo(new string('x', 200));
        await Assert.That(dead.Delivery.Headers["x-custom"]).IsEqualTo("value");
        await Assert.That(dead.Delivery.Headers["darkpeak-original-offset"]).IsEqualTo("0");
        await Assert.That(dead.Delivery.DeliveryAttempt).IsEqualTo(2);
        await Assert.That(dead.Delivery.MessageId).IsEqualTo("logical");

        var replayQueue = broker.NewQueue();
        var probe = new Probe(broker);
        await using var replay = await broker.StartAsync(new ConsumeEndpoint { Name = "replay", Queue = replayQueue }, probe.Processor);
        await broker.SendAsync(sent with
        {
            Destination = replayQueue,
            Headers = new Dictionary<string, string>(dead.Delivery.Headers) { [MessagingHeaders.ReplayCount] = "1" },
        });
        var fresh = await probe.NextAsync();
        await Assert.That(fresh.DeliveryAttempt).IsEqualTo(1);
        await Assert.That(fresh.Headers[MessagingHeaders.ReplayCount]).IsEqualTo("1");
        await Assert.That(fresh.Headers.ContainsKey(MessagingHeaders.DeadLetterReason)).IsFalse();
        await Assert.That(fresh.Headers.ContainsKey("darkpeak-original-offset")).IsFalse();
    }

    [Test]
    public async Task Hold_long_retries_on_their_tier_only_for_the_group_that_requested_them()
    {
        await using var broker = new MockKafka();
        var queue = broker.NewQueue();
        var clock = new RetryClock();
        using var transport = new KafkaTransport(broker.Options, clock);
        var source = new ConsumeEndpoint { Name = "retrying", Queue = queue };
        var other = source with { Name = "independent" };
        var retry = new Probe(broker, (_, call, _) => Task.FromResult<Disposition>(
            call == 1 ? new Redeliver(TimeSpan.FromMinutes(1)) : new Acknowledge()));
        var independent = new Probe(broker);
        await using var first = await StartAsync(transport, source, retry.Processor);
        await using var second = await StartAsync(transport, other, independent.Processor);

        await broker.SendAsync(ContractSupport.Message(queue, "original"));
        await retry.NextAsync();
        await independent.NextAsync();
        var raw = broker.ReadFirst($"{queue}.retry.2");
        await Assert.That(System.Text.Encoding.UTF8.GetString(raw.Headers.GetLastBytes("darkpeak-not-before"))).IsEqualTo("60000");
        await Assert.That(await retry.ArrivesAsync()).IsFalse();
        clock.Advance();
        await Assert.That((await retry.NextAsync()).DeliveryAttempt).IsEqualTo(2);
        await Assert.That(await independent.ArrivesAsync()).IsFalse();
        await first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);
        await Assert.That(broker.Committed(source with { Queue = $"{queue}.retry.2" })).IsEquivalentTo([1L]);
        await Assert.That(broker.Committed(other with { Queue = $"{queue}.retry.2" })).IsEquivalentTo([1L]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Leave_the_original_uncommitted_when_the_copy_is_too_large(bool retry)
    {
        await using var broker = new MockKafka();
        var queue = broker.NewQueue();
        var endpoint = new ConsumeEndpoint { Queue = queue, Name = "limited" };
        var options = broker.Options;
        options.Client.MessageMaxBytes = 1000;
        using var limited = new KafkaTransport(options);
        var called = 0;
        await using (var failing = await StartAsync(limited, endpoint, (_, _) =>
        {
            Interlocked.Increment(ref called);
            return Task.FromResult<Disposition>(retry ? new Redeliver(null)
                : new DeadLetter("Failed", new ValidationError { Message = "input" }));
        }))
        {
            await broker.SendAsync(ContractSupport.Message(queue, "original") with { Body = new byte[2000] });
            var status = await broker.UntilAsync(() => Task.FromResult(failing.Status),
                status => status.State == ConsumerState.Recovering);
            await Assert.That(status.LastError is PublishError).IsTrue();
        }

        await Assert.That(called).IsEqualTo(1);
        await Assert.That(broker.Committed(endpoint)).IsEmpty();
    }

    [Test]
    public async Task Seek_an_ordered_suffix_back_ahead_of_the_next_window_without_counting_a_retry()
    {
        await using var broker = new MockKafka();
        var queue = broker.NewOrderedQueue();
        var endpoint = new ConsumeEndpoint { Queue = queue, Name = queue, Ordered = true, MaxConcurrency = 4, MaxInFlightPerKey = 3 };
        for (var i = 1; i <= 4; i++)
            await broker.SendAsync(ContractSupport.Message(queue, $"A{i}", "A"));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe(broker, async (_, call, token) =>
        {
            if (call == 3)
                entered.SetResult();
            await entered.Task.WaitAsync(MockKafka.Timeout, token);
            return call is 2 or 3 ? new Redeliver(null) : new Acknowledge();
        });
        await using var consumer = await broker.StartAsync(endpoint, probe.Processor);
        for (var i = 0; i < 6; i++)
            await probe.NextAsync();
        await Assert.That(probe.Seen.Select(d => d.MessageId)).IsEquivalentTo(
            ["A1", "A2", "A3", "A2", "A3", "A4"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(probe.Seen.All(d => d.DeliveryAttempt == 1)).IsTrue();
    }

    [Test]
    public async Task Keep_an_unconfirmed_release_and_every_later_lease_behind_the_replay_watermark()
    {
        await using var broker = new MockKafka();
        var queue = broker.NewQueue();
        var options = broker.Options;
        options.Client.MessageMaxBytes = 1000;
        using var limited = new KafkaTransport(options);
        var destination = $"{queue}.dead-letter";
        await broker.SendAsync(ContractSupport.Message(destination, "large", "one") with { Body = new byte[2000] });
        await broker.SendAsync(ContractSupport.Message(destination, "small", "one"));
        var leases = Success(await limited.ReceiveDeadLettersAsync(queue, 2, CancellationToken.None));
        await Assert.That(leases.Select(lease => lease.Message.Delivery.MessageId)).IsEquivalentTo(
            ["large", "small"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var busy = await limited.ReceiveDeadLettersAsync(queue, 2, CancellationToken.None);
        await Assert.That(busy is Failure<IReadOnlyList<IDeadLetterLease>, Error>({ Code: "KAFKA_REPLAY_BUSY" })).IsTrue();
        await Assert.That((await leases[1].RemoveAsync(CancellationToken.None)).IsSuccess).IsTrue();
        await Assert.That((await leases[0].ReleaseAsync(CancellationToken.None)).IsFailure).IsTrue();
        await Assert.That((await leases[1].ReleaseAsync(CancellationToken.None)).IsFailure).IsTrue();
        await Assert.That(broker.Committed(new ConsumeEndpoint { Queue = destination, Name = $"{queue}.dlt-replay" })).IsEmpty();
        var peek = Success(await limited.PeekDeadLettersAsync(queue, 2, CancellationToken.None));
        await Assert.That(peek.Select(dead => dead.Delivery.MessageId)).IsEquivalentTo(["large", "small"]);
    }

    [Test]
    public async Task Cancel_work_on_forced_shutdown_without_committing_the_in_flight_record()
    {
        await using var broker = new MockKafka();
        var queue = broker.NewQueue();
        var endpoint = new ConsumeEndpoint { Queue = queue, Name = queue };
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe(broker, async (_, _, token) =>
        {
            try
            {
                await Task.Delay(MockKafka.Timeout, token);
                return new Acknowledge();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                throw;
            }
        });
        var consumer = await broker.StartAsync(endpoint, probe.Processor);
        await broker.SendAsync(ContractSupport.Message(queue, "one"));
        await probe.NextAsync();
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await Assert.That(async () => await consumer.StopAsync(stop.Token)).Throws<OperationCanceledException>();
        await consumer.DisposeAsync();
        await cancelled.Task.WaitAsync(MockKafka.Timeout);
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(broker.Committed(endpoint)).IsEmpty();
    }

    [Test]
    public async Task Refuse_a_source_that_metadata_does_not_list_at_once_and_name_the_cause()
    {
        await using var broker = new MockKafka();
        // The clock never moves, so the start can only finish without waiting for metadata or a deadline.
        using var transport = new KafkaTransport(broker.Options with { DeclareTopology = true }, new FakeTimeProvider());
        var topic = $"absent-{Guid.NewGuid():N}";

        var started = await transport.StartConsumingAsync(new ConsumeEndpoint { Queue = topic, Name = topic },
            (_, _) => Task.FromResult<Disposition>(new Acknowledge()), CancellationToken.None).WaitAsync(MockKafka.Timeout);

        var error = ((Failure<IConsumerHandle, Error>)started).Error;
        await Assert.That(error is MessagingConfigurationError { Code: "UnknownTopicOrPart" }).IsTrue();
        await Assert.That(error.Message).Contains("(UnknownTopicOrPart)");
        await Assert.That(broker.Describe(MockKafka.Timeout).Topics.Any(t => t.Topic.StartsWith(topic, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Refuse_missing_auxiliary_topics_without_creating_them_when_topology_is_disabled()
    {
        await using var broker = new MockKafka();
        var topic = $"external-{Guid.NewGuid():N}";
        broker.Declare(topic);

        var started = await broker.Transport.StartConsumingAsync(new ConsumeEndpoint { Queue = topic, Name = topic },
            (_, _) => Task.FromResult<Disposition>(new Acknowledge()), CancellationToken.None);

        await Assert.That(started is Failure<IConsumerHandle, Error>(MessagingConfigurationError { Code: "UnknownTopicOrPart" })).IsTrue();
        var matching = broker.Describe(MockKafka.Timeout).Topics.Select(t => t.Topic).Where(t => t.StartsWith(topic, StringComparison.Ordinal));
        await Assert.That(matching).IsEquivalentTo([topic]);
    }

    private static T Success<T>(Result<T, Error> result) => result switch
    {
        Success<T, Error>(var value) => value,
        Failure<T, Error>(var error) => throw new InvalidOperationException($"{error.Code}: {error.Message}"),
    };

    private static async Task<IConsumerHandle> StartAsync(KafkaTransport transport, ConsumeEndpoint endpoint, DeliveryProcessor process) =>
        Success(await transport.StartConsumingAsync(endpoint, process, CancellationToken.None));

    private static async Task SendAsync(KafkaTransport transport, OutboundMessage message) =>
        Success(await transport.SendAsync(message, CancellationToken.None));

    private sealed class MessagingBuilder : IMessagingBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
    }

    private sealed class RetryClock : TimeProvider
    {
        private volatile bool _advanced;
        internal void Advance() => _advanced = true;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMinutes(_advanced ? 2 : 0);
    }
}

// librdkafka's own loopback mock cluster speaks the wire protocol but has no CreateTopics API.
// Only the fixture uses metadata auto-creation; the transport connects with auto-creation disabled.
internal sealed class MockKafka : ITransportHarness
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly IProducer<string, byte[]> _cluster;
    private readonly IAdminClient _admin;
    private readonly KafkaTransport _transport;

    internal MockKafka()
    {
        var config = new ProducerConfig { AllowAutoCreateTopics = true };
        config.Set("test.mock.num.brokers", "1");
        _cluster = new ProducerBuilder<string, byte[]>(config).SetLogHandler((_, _) => { }).Build();
        _admin = new DependentAdminClientBuilder(_cluster.Handle).Build();
        var broker = _admin.GetMetadata(Timeout).Brokers.Single();
        Servers = $"{broker.Host}:{broker.Port}";
        _admin.GetMetadata(Options.ReplyTopic, Timeout);
        _transport = new KafkaTransport(Options);
    }

    internal string Servers { get; }
    internal KafkaTransportOptions Options => new()
    {
        Client = new ClientConfig { BootstrapServers = Servers },
        DeclareTopology = false,
        BrokerTimeout = Timeout,
        ReplyTopic = "replies",
    };

    public IMessageTransport Transport => _transport;
    public IRequestReplyTransport RequestReply => _transport;
    public IDeadLetterTransport DeadLetters => _transport;
    public bool SupportsDeliverAfter => false;
    public string UnroutableDestination => "not a topic";
    public TimeSpan Patience => Timeout;
    public TimeSpan Quiet => TimeSpan.FromMilliseconds(500);
    public TimeSpan ShortDelay => TimeSpan.FromSeconds(1);
    public string NewOrderedQueue() => NewQueue();

    internal Message<string?, byte[]> ReadFirst(string topic)
    {
        using var reader = new ConsumerBuilder<string?, byte[]>(new ConsumerConfig
        {
            BootstrapServers = Servers,
            GroupId = "observe",
            EnableAutoCommit = false,
        }).Build();
        var metadata = _admin.GetMetadata(Timeout).Topics.Single(t => t.Topic == topic);
        reader.Assign(metadata.Partitions.Select(p => new TopicPartitionOffset(topic, p.PartitionId, Offset.Beginning)));
        return reader.Consume(Timeout)?.Message ?? throw new TimeoutException("No retry copy observed.");
    }

    internal long[] Committed(ConsumeEndpoint endpoint)
    {
        using var consumer = new ConsumerBuilder<string?, byte[]>(new ConsumerConfig
        {
            BootstrapServers = Servers,
            GroupId = endpoint.Name,
            EnableAutoCommit = false,
        }).Build();
        var topic = _admin.GetMetadata(Timeout).Topics.Single(t => t.Topic == endpoint.Queue);
        var partitions = topic.Partitions.Select(p => new TopicPartition(topic.Topic, p.PartitionId));
        return [.. consumer.Committed(partitions, Timeout).Where(p => p.Offset != Offset.Unset).Select(p => p.Offset.Value)];
    }

    internal Metadata Describe(TimeSpan timeout) => _admin.GetMetadata(timeout);

    // The mock creates a topic when a client that allows it asks for the topic's metadata.
    internal void Declare(string topic) => _admin.GetMetadata(topic, Timeout);

    public string NewQueue()
    {
        var topic = $"offline-{Guid.NewGuid():N}";
        foreach (var suffix in new[] { "", ".retry.0", ".retry.1", ".retry.2", ".dead-letter" })
            Declare(topic + suffix);
        return topic;
    }

    public ValueTask DisposeAsync()
    {
        _transport.Dispose();
        _admin.Dispose();
        _cluster.Dispose();
        return ValueTask.CompletedTask;
    }
}
