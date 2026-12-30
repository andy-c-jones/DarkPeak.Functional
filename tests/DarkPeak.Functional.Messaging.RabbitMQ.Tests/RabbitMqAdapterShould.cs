using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace DarkPeak.Functional.Messaging.RabbitMQ.Tests;

public sealed class RabbitMqAdapterShould
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private static readonly ConsumeEndpoint Endpoint = new() { Queue = "orders", Name = "fulfil" };

    [Test]
    public async Task Register_one_lazy_transport_and_refuse_scheduled_sends_without_connecting()
    {
        var factory = Substitute.For<IConnectionFactory>();
        var builder = new Builder();
        builder.UseRabbitMQ(factory);
        await using var services = builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        var transport = services.GetRequiredService<IMessageTransport>();
        await Assert.That(ReferenceEquals(transport, services.GetRequiredService<IRequestReplyTransport>())).IsTrue();
        await Assert.That(ReferenceEquals(transport, services.GetRequiredService<IDeadLetterTransport>())).IsTrue();
        var scheduled = ContractSupport.Message("orders", "id") with { DeliverAfter = TimeSpan.FromMinutes(1) };
        var result = await transport.SendAsync(scheduled, CancellationToken.None);

        await Assert.That(result is Failure<Unit, Error>(PublishError { Code: PublishError.DeliverAfterUnsupportedCode })).IsTrue();
        await factory.DidNotReceiveWithAnyArgs().CreateConnectionAsync(CancellationToken.None);
    }

    [Test]
    public async Task Confirm_a_mandatory_counted_copy_before_acknowledging_a_classic_delivery()
    {
        await using var broker = new Broker();
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.Confirm = () => new ValueTask(confirm.Task);
        await using var handle = await broker.StartAsync(Endpoint, (_, _) => Task.FromResult<Disposition>(new Redeliver(null)));
        var bytes = "hello"u8.ToArray();
        var properties = new BasicProperties
        {
            MessageId = "logical",
            CorrelationId = "correlation",
            ReplyTo = "amq.rabbitmq.reply-to.opaque",
            Type = "order",
            ContentType = "text/plain",
            Headers = new Dictionary<string, object?>
            {
                [MessagingHeaders.DeliveryAttempt] = "1"u8.ToArray(),
                [MessagingHeaders.TraceParent] = "trace"u8.ToArray(),
            },
        };
        await broker.DeliverAsync(9, properties, bytes, redelivered: true);
        Array.Clear(bytes);
        var copy = await broker.NextPublishAsync();
        try
        {
            await Assert.That(copy.Route).IsEqualTo("orders");
            await Assert.That(copy.Mandatory && copy.Properties.Persistent).IsTrue();
            await Assert.That(broker.PublisherOptions is
            { PublisherConfirmationsEnabled: true, PublisherConfirmationTrackingEnabled: true }).IsTrue();
            await Assert.That(copy.Properties.Headers![MessagingHeaders.DeliveryAttempt]).IsEqualTo("3");
            await Assert.That(copy.Properties.Headers[MessagingHeaders.TraceParent]).IsEqualTo("trace");
            await Assert.That(copy.Properties.ReplyTo).IsEqualTo(properties.ReplyTo);
            await Assert.That(copy.Properties.CorrelationId).IsEqualTo(properties.CorrelationId);
            await Assert.That(copy.Properties.MessageId).IsEqualTo(properties.MessageId);
            await Assert.That(copy.Properties.Type).IsEqualTo(properties.Type);
            await Assert.That(Encoding.UTF8.GetString(copy.Body.Span)).IsEqualTo("hello");
            await Assert.That(broker.Acks.Reader.TryPeek(out _)).IsFalse();
        }
        finally
        {
            confirm.SetResult();
        }

        await Assert.That(await broker.NextAckAsync()).IsEqualTo(9UL);
        await broker.Receiver.DidNotReceiveWithAnyArgs().BasicNackAsync(0, false, false);
    }

    [Test]
    public async Task Keep_an_unroutable_dead_letter_unacknowledged_and_show_recovery()
    {
        await using var broker = new Broker();
        broker.Confirm = () => ValueTask.FromException(new PublishException(1, true));
        var dead = new DeadLetter("Permanent", new ValidationError { Message = new string('x', 300) });
        await using var handle = await broker.StartAsync(Endpoint, (_, _) => Task.FromResult<Disposition>(dead));
        await broker.DeliverAsync(8, new BasicProperties { MessageId = "stable" });
        var copy = await broker.NextPublishAsync();
        await handle.PauseAsync(CancellationToken.None).WaitAsync(Patience);

        await Assert.That(handle.Status.State).IsEqualTo(ConsumerState.Recovering);
        await Assert.That(handle.Status.LastError is PublishError).IsTrue();
        await Assert.That(copy.Route).IsEqualTo("orders.dead-letter");
        await Assert.That(copy.Mandatory).IsTrue();
        await Assert.That(copy.Properties.Headers![MessagingHeaders.DeadLetterErrorMessage]).IsEqualTo(new string('x', 200));
        await Assert.That(copy.Properties.Headers[MessagingHeaders.DeadLetterErrorType]).IsEqualTo(nameof(ValidationError));
        await Assert.That(copy.Properties.Headers[MessagingHeaders.OriginalQueue]).IsEqualTo("orders");
        await handle.StopAsync(CancellationToken.None);
        await broker.Receiver.DidNotReceiveWithAnyArgs().BasicAckAsync(0, false);
        await broker.Receiver.Received().DisposeAsync();
    }

    [Test]
    public async Task Retry_an_unconfirmed_copy_without_running_the_processor_or_counting_the_retry_again()
    {
        await using var broker = new Broker();
        var confirms = 0;
        broker.Confirm = () => ++confirms == 1
            ? ValueTask.FromException(new PublishException(1, false)) : ValueTask.CompletedTask;
        var calls = 0;
        await using var handle = await broker.StartAsync(Endpoint, (_, _) =>
        {
            calls++;
            return Task.FromResult<Disposition>(new Redeliver(null));
        });

        await broker.DeliverAsync(1, new BasicProperties { MessageId = "original" });
        var first = await broker.NextPublishAsync();
        var retry = await broker.NextPublishAsync();
        await Assert.That(first.Properties.Headers![MessagingHeaders.DeliveryAttempt]).IsEqualTo("1");
        await Assert.That(retry.Properties.Headers![MessagingHeaders.DeliveryAttempt]).IsEqualTo("1");
        await Assert.That(retry.Properties.MessageId).IsEqualTo("original");
        await Assert.That(await broker.NextAckAsync()).IsEqualTo(1UL);
        await Assert.That(calls).IsEqualTo(1);
        await handle.ResumeAsync(CancellationToken.None);
        await Assert.That(handle.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Provision_the_quorum_limit_and_retry_tier_and_include_native_returns()
    {
        await using var broker = new Broker(quorum: true);
        var endpoint = Endpoint with { MaxDeliveryAttempts = 15 };
        await using var handle = await broker.StartAsync(endpoint, (_, _) =>
            Task.FromResult<Disposition>(new Redeliver(TimeSpan.FromMilliseconds(300))));
        await broker.DeliverAsync(1, new BasicProperties
        {
            MessageId = "original",
            Headers = new Dictionary<string, object?> { ["x-delivery-count"] = 4L },
        }, redelivered: true);
        var copy = await broker.NextPublishAsync();
        var source = broker.Declarations["orders"];
        await Assert.That((int)source["x-delivery-limit"]!).IsGreaterThan(endpoint.MaxDeliveryAttempts);
        await Assert.That(source["x-queue-type"]).IsEqualTo("quorum");
        await Assert.That(copy.Properties.Headers![MessagingHeaders.DeliveryAttempt]).IsEqualTo("5");
        await Assert.That(copy.Route).IsEqualTo("orders.retry.500");
        var tier = broker.Declarations[copy.Route];
        await Assert.That(tier["x-message-ttl"]).IsEqualTo(500L);
        await Assert.That(tier["x-dead-letter-routing-key"]).IsEqualTo("orders");
        await Assert.That(tier["x-dead-letter-exchange"]).IsEqualTo("");
        await Assert.That(tier["x-dead-letter-strategy"]).IsEqualTo("at-least-once");
        await Assert.That(tier["x-overflow"]).IsEqualTo("reject-publish");
        await Assert.That(copy.Properties.Headers.ContainsKey("x-delivery-count")).IsFalse();
        await Assert.That(await broker.NextAckAsync()).IsEqualTo(1UL);
    }

    [Test]
    public async Task Leave_provisioned_topology_alone_even_for_delayed_retries()
    {
        await using var broker = new Broker(declare: false);
        await using var handle = await broker.StartAsync(Endpoint, (_, _) =>
            Task.FromResult<Disposition>(new Redeliver(TimeSpan.FromSeconds(1))));
        await broker.DeliverAsync(1, new BasicProperties());
        await Assert.That((await broker.NextPublishAsync()).Route).IsEqualTo("orders.retry.1000");
        await Assert.That(await broker.NextAckAsync()).IsEqualTo(1UL);
        await broker.Receiver.Received().QueueDeclarePassiveAsync("orders", Arg.Any<CancellationToken>());
        await Assert.That(broker.Declarations.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Replay_an_ordered_suffix_in_place_without_blocking_another_key()
    {
        await using var broker = new Broker();
        var entered = Channel.CreateUnbounded<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = Endpoint with { Ordered = true, MaxConcurrency = 4, MaxInFlightPerKey = 2 };
        await using var handle = await broker.StartAsync(endpoint, async (delivery, _) =>
        {
            entered.Writer.TryWrite(delivery.MessageId);
            if (delivery.OrderingKey == "A" && delivery.DeliveryAttempt == 1 && delivery.MessageId != "A3")
            {
                if (delivery.MessageId == "A1")
                    await release.Task;
                return new Redeliver(null);
            }
            return new Acknowledge();
        });

        try
        {
            await Assert.That(broker.Declarations["orders"]["x-single-active-consumer"] is true).IsTrue();
            await broker.Receiver.Received().BasicQosAsync(0, 4, false, Arg.Any<CancellationToken>());
            foreach (var (tag, id) in new[] { (1UL, "A1"), (2UL, "A2"), (3UL, "A3"), (4UL, "B1") })
            {
                await broker.Transport.SendAsync(ContractSupport.Message("orders", id, id[..1]), CancellationToken.None);
                await broker.DeliverAsync(tag, (await broker.NextPublishAsync()).Properties);
            }
            await Assert.That(await broker.NextAckAsync()).IsEqualTo(4UL);
        }
        finally
        {
            release.TrySetResult();
        }

        for (ulong i = 1; i <= 3; i++)
            await Assert.That(await broker.NextAckAsync()).IsEqualTo(i);
        entered.Writer.Complete();
        await Assert.That(await entered.Reader.ReadAllAsync().ToListAsync())
            .IsEquivalentTo(["A1", "A2", "B1", "A1", "A2", "A3"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(broker.Publishes.Reader.TryPeek(out _)).IsFalse();
    }

    [Test]
    public async Task Discard_stale_tags_on_connection_loss_and_preserve_a_pause_through_recovery()
    {
        await using var broker = new Broker();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var handle = await broker.StartAsync(Endpoint with { Ordered = true }, async (delivery, token) =>
        {
            if (delivery.MessageId == "old")
            {
                entered.TrySetResult();
                using var registration = token.Register(() => cancelled.TrySetResult());
                await cancelled.Task.WaitAsync(Patience);
            }
            return new Acknowledge();
        });
        await broker.DeliverAsync(1, new BasicProperties { MessageId = "old" });
        await entered.Task.WaitAsync(Patience);
        broker.Connection.ConnectionShutdownAsync += Raise.Event<AsyncEventHandler<ShutdownEventArgs>>(broker.Connection,
            new ShutdownEventArgs(ShutdownInitiator.Library, 0, "lost"));
        await cancelled.Task.WaitAsync(Patience);
        await Assert.That(handle.Status.State).IsEqualTo(ConsumerState.Recovering);
        await handle.PauseAsync(CancellationToken.None);
        broker.Connection.RecoverySucceededAsync += Raise.Event<AsyncEventHandler<AsyncEventArgs>>(broker.Connection,
            AsyncEventArgs.Empty);
        await broker.DeliverAsync(2, new BasicProperties { MessageId = "new" });
        await handle.PauseAsync(CancellationToken.None);
        await Assert.That(handle.Status.State).IsEqualTo(ConsumerState.Paused);
        await Assert.That(broker.Acks.Reader.TryPeek(out _)).IsFalse();
        await handle.ResumeAsync(CancellationToken.None);
        await Assert.That(await broker.NextAckAsync()).IsEqualTo(2UL);
        await Assert.That(handle.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Return_an_unordered_delivery_racing_with_pause_and_fault_on_server_cancel()
    {
        await using var broker = new Broker();
        await using var handle = await broker.StartAsync(Endpoint, (_, _) => Task.FromResult<Disposition>(new Acknowledge()));
        await handle.PauseAsync(CancellationToken.None);
        await broker.Receiver.Received(1).BasicCancelAsync(Arg.Any<string>(), false, Arg.Any<CancellationToken>());
        await broker.DeliverAsync(1, new BasicProperties());
        await handle.ResumeAsync(CancellationToken.None);
        await broker.Receiver.Received().BasicNackAsync(1, false, true, Arg.Any<CancellationToken>());
        await broker.DeliverAsync(2, new BasicProperties());
        await Assert.That(await broker.NextAckAsync()).IsEqualTo(2UL);
        await broker.CancelAsync();
        await handle.PauseAsync(CancellationToken.None);
        await Assert.That(handle.Status.State).IsEqualTo(ConsumerState.Faulted);
    }

    [Test]
    public async Task Report_a_broker_failure_to_the_pause_caller_and_not_show_the_consumer_as_paused()
    {
        await using var broker = new Broker();
        await using var handle = await broker.StartAsync(Endpoint, (_, _) => Task.FromResult<Disposition>(new Acknowledge()));
        broker.Receiver.BasicCancelAsync(Arg.Any<string>(), false, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("channel gone")));

        await Assert.That(async () => await handle.PauseAsync(CancellationToken.None).WaitAsync(Patience)).Throws<IOException>();

        await Assert.That(handle.Status.State).IsNotEqualTo(ConsumerState.Paused);
    }

    [Test]
    public async Task Refuse_an_old_dead_letter_tag_after_channel_recovery()
    {
        await using var broker = new Broker();
        broker.Receiver.BasicGetAsync("orders.dead-letter", false, Arg.Any<CancellationToken>())
            .Returns(new BasicGetResult(1, false, "", "orders.dead-letter", 0, new BasicProperties(), default));
        var leases = (await broker.Transport.ReceiveDeadLettersAsync("orders", 1, CancellationToken.None)).GetValueOrThrow();
        broker.Receiver.ChannelShutdownAsync += Raise.Event<AsyncEventHandler<ShutdownEventArgs>>(broker.Receiver,
            new ShutdownEventArgs(ShutdownInitiator.Library, 0, "lost"));

        await Assert.That((await leases.Single().RemoveAsync(CancellationToken.None)).IsFailure).IsTrue();
        await broker.Receiver.DidNotReceiveWithAnyArgs().BasicAckAsync(0, false);
        await broker.Receiver.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Hold_one_channel_for_the_batch_and_settle_only_the_requested_lease()
    {
        await using var broker = new Broker();
        BasicGetResult Dead(ulong tag) => new(tag, true, "", "orders.dead-letter", 0,
            new BasicProperties
            {
                MessageId = $"m{tag}",
                Headers = new Dictionary<string, object?>
                {
                    [MessagingHeaders.DeadLetterReason] = "limit"u8.ToArray(),
                    [MessagingHeaders.DeliveryAttempt] = "4"u8.ToArray(),
                },
            }, "data"u8.ToArray());
        broker.Receiver.BasicGetAsync("orders.dead-letter", false, Arg.Any<CancellationToken>())
            .Returns(Dead(1), Dead(2), (BasicGetResult?)null);
        var leases = (await broker.Transport.ReceiveDeadLettersAsync("orders", 10, CancellationToken.None)).GetValueOrThrow();

        await Assert.That(leases.Count).IsEqualTo(2);
        await Assert.That(leases[0].Message.Delivery.DeliveryAttempt).IsEqualTo(5);
        await Assert.That(leases[0].Message.Reason).IsEqualTo("limit");
        await Assert.That((await leases[1].ReleaseAsync(CancellationToken.None)).IsSuccess).IsTrue();
        await broker.Receiver.Received().BasicNackAsync(2, false, true, Arg.Any<CancellationToken>());
        await broker.Receiver.DidNotReceive().DisposeAsync();
        await Assert.That((await leases[1].RemoveAsync(CancellationToken.None)).IsFailure).IsTrue();
        await Assert.That((await leases[0].RemoveAsync(CancellationToken.None)).IsSuccess).IsTrue();
        await Assert.That(await broker.NextAckAsync()).IsEqualTo(1UL);
        await broker.Receiver.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Publish_requests_on_the_direct_reply_consumer_channel_and_preserve_the_opaque_return_route()
    {
        await using var broker = new Broker();
        const string route = "amq.rabbitmq.reply-to.opaque";
        broker.Publisher.BasicGetAsync("probe", true, Arg.Any<CancellationToken>()).Returns(
            new BasicGetResult(1, false, "", "probe", 0, new BasicProperties { ReplyTo = route }, default));
        await using var replies = (await broker.Transport.OpenReplyChannelAsync((_, _) =>
            Task.FromResult<Disposition>(new Acknowledge()), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(replies.Address).IsEqualTo(new ReplyAddress(route));
        await broker.Publisher.Received().BasicConsumeAsync("amq.rabbitmq.reply-to", true, Arg.Any<string>(),
            false, false, null, Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>());
        await Assert.That((await broker.NextPublishAsync()).Route).IsEqualTo("probe");
        var request = ContractSupport.Message("orders", "request") with { ReplyTo = replies.Address };
        await Assert.That((await broker.Transport.SendAsync(request, CancellationToken.None)).IsSuccess).IsTrue();
        var send = await broker.NextPublishAsync();
        await Assert.That(send.Properties.ReplyTo).IsEqualTo("amq.rabbitmq.reply-to");
        await Assert.That(send.Mandatory).IsTrue();
        await broker.Connection.Received(1).CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Deliver_the_trace_context_the_publisher_set_when_the_clients_own_tracing_overwrites_it()
    {
        const string traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        await using var broker = new Broker();
        var received = new TaskCompletionSource<Delivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var handle = await broker.StartAsync(Endpoint, (delivery, _) =>
        {
            received.TrySetResult(delivery);
            return Task.FromResult<Disposition>(new Acknowledge());
        });
        var message = ContractSupport.Message("orders", "traced") with
        {
            Headers = new Dictionary<string, string>
            {
                [MessagingHeaders.TraceParent] = traceParent,
                [MessagingHeaders.TraceState] = "vendor=1",
            },
        };
        await broker.Transport.SendAsync(message, CancellationToken.None);
        var sent = (await broker.NextPublishAsync()).Properties;

        // What the client does inside BasicPublishAsync when anything listens to its publisher source.
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("RabbitMqAdapterShould");
        using var clientSpan = source.StartActivity("client send");
        RabbitMQActivitySource.ContextInjector(clientSpan!, sent.Headers!);
        await Assert.That(sent.Headers![MessagingHeaders.TraceParent]).IsNotEqualTo(traceParent);

        await broker.DeliverAsync(1, sent);
        var delivery = await received.Task.WaitAsync(Patience);

        await Assert.That(delivery.Headers[MessagingHeaders.TraceParent]).IsEqualTo(traceParent);
        await Assert.That(delivery.Headers[MessagingHeaders.TraceState]).IsEqualTo("vendor=1");
        await Assert.That(delivery.Headers.Keys.Any(key => key.StartsWith(MessagingHeaders.Prefix + "trace", StringComparison.Ordinal))).IsFalse();
    }

    private sealed class Builder : IMessagingBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
    }

    private sealed record Published(string Route, bool Mandatory, BasicProperties Properties, ReadOnlyMemory<byte> Body);

    private sealed class Broker : IAsyncDisposable
    {
        public IConnection Connection { get; } = Substitute.For<IConnection>();
        public IChannel Receiver { get; } = Substitute.For<IChannel>();
        public IChannel Publisher { get; } = Substitute.For<IChannel>();
        public RabbitMqTransport Transport { get; }
        public CreateChannelOptions? PublisherOptions { get; private set; }
        public ConcurrentDictionary<string, IDictionary<string, object?>> Declarations { get; } = new();
        public Channel<ulong> Acks { get; } = Channel.CreateUnbounded<ulong>();
        public Channel<Published> Publishes { get; } = Channel.CreateUnbounded<Published>();
        public Func<ValueTask> Confirm { get; set; } = () => ValueTask.CompletedTask;
        private IAsyncBasicConsumer? _consumer;

        public Broker(bool quorum = false, bool declare = true)
        {
            var factory = Substitute.For<IConnectionFactory>();
            factory.CreateConnectionAsync(Arg.Any<CancellationToken>()).Returns(Connection);
            Connection.IsOpen.Returns(true);
            Connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                if (call[0] is not CreateChannelOptions { PublisherConfirmationsEnabled: true } options)
                    return Receiver;
                PublisherOptions = options;
                return Publisher;
            });
            foreach (var channel in new[] { Receiver, Publisher })
            {
                channel.IsOpen.Returns(true);
                channel.QueueDeclareAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<IDictionary<string, object?>>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                    .Returns(call =>
                    {
                        var queue = call.ArgAt<string>(0);
                        Declarations[queue] = call.ArgAt<IDictionary<string, object?>>(4);
                        return new QueueDeclareOk(queue.Length == 0 ? "probe" : queue, 0, 0);
                    });
            }
            Receiver.BasicConsumeAsync(Arg.Any<string>(), false, Arg.Any<string>(), false, false, null,
                Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                _consumer = call.Arg<IAsyncBasicConsumer>();
                return "consumer";
            });
            Receiver.BasicAckAsync(Arg.Any<ulong>(), false, Arg.Any<CancellationToken>()).Returns(call =>
            {
                Acks.Writer.TryWrite(call.Arg<ulong>());
                return ValueTask.CompletedTask;
            });
            Publisher.BasicPublishAsync("", Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                Publishes.Writer.TryWrite(new Published(call.ArgAt<string>(1), call.Arg<bool>(),
                    call.Arg<BasicProperties>(), call.Arg<ReadOnlyMemory<byte>>()));
                return Confirm();
            });
            Transport = new RabbitMqTransport(factory, declare, quorum);
        }

        public async Task<IConsumerHandle> StartAsync(ConsumeEndpoint endpoint, DeliveryProcessor processor) =>
            (await Transport.StartConsumingAsync(endpoint, processor, CancellationToken.None)).GetValueOrThrow();

        public Task DeliverAsync(ulong tag, BasicProperties properties, byte[]? body = null, bool redelivered = false) =>
            (_consumer ?? throw new InvalidOperationException("Consumer not started.")).HandleBasicDeliverAsync(
                "consumer", tag, redelivered, "", "orders", properties, body ?? []);

        public Task CancelAsync() =>
            (_consumer ?? throw new InvalidOperationException("Consumer not started.")).HandleBasicCancelAsync("consumer");

        public Task<Published> NextPublishAsync() => Publishes.Reader.ReadAsync().AsTask().WaitAsync(Patience);
        public Task<ulong> NextAckAsync() => Acks.Reader.ReadAsync().AsTask().WaitAsync(Patience);
        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }
}
