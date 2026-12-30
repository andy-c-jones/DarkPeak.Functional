using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

// These tests run the real runtime: a ServiceProvider built with ValidateOnBuild and ValidateScopes, the hosted services started the way a
// host starts them, and the in-memory transport underneath. A broker only changes how messages travel, not what the runtime decides.
public sealed class ConsumerShould
{
    private static readonly TimeSpan Brief = TimeSpan.FromMilliseconds(5);

    private static ConsumerOptions Fast(ConsumerOptions options, string queue = "orders") =>
        options with { Queue = queue, RedeliveryBackoff = _ => Brief, ShutdownGracePeriod = TimeSpan.FromSeconds(1) };

    private static Task<MessagingTestHost> StartOrdersAsync(
        Script<OrderPlaced> script, Recorder recorder, Func<ConsumerOptions, ConsumerOptions>? options = null) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("orders")
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(options?.Invoke(o) ?? o)),
            services => services.AddSingleton(script).AddSingleton(recorder));

    [Test]
    public async Task Acknowledge_a_message_the_handler_accepts()
    {
        var recorder = new Recorder();
        await using var host = await StartOrdersAsync(new Script<OrderPlaced>(), recorder);

        var sent = await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(1);
        var events = await recorder.SettleAsync();

        await Assert.That(sent.IsSuccess).IsTrue();
        await Assert.That(events).IsEquivalentTo(["a#1"]);
        await Assert.That(host.Transport.Pending("orders")).IsEqualTo(0);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Retry_a_transient_failure_with_a_rising_attempt_number_until_it_succeeds()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, context, _) => Task.FromResult(context.DeliveryAttempt < 3
                ? Script<OrderPlaced>.Fail(new ExternalServiceError { Message = "down" })
                : Script<OrderPlaced>.Ok),
        };
        await using var host = await StartOrdersAsync(script, recorder);

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(3);
        var events = await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["a#1", "a#2", "a#3"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Dead_letter_a_message_that_keeps_failing_at_the_delivery_limit()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced> { Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ExternalServiceError { Message = "down" })) };
        await using var host = await StartOrdersAsync(script, recorder, o => o with { MaxDeliveryAttempts = 3 });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(3);
        var events = await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["a#1", "a#2", "a#3"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
        await Assert.That(host.Transport.DeadLetters("orders").Single().Reason).IsEqualTo("MaxDeliveryAttemptsExceeded");
    }

    [Test]
    [Arguments("validation")]
    [Arguments("bad_request")]
    [Arguments("permanent")]
    public async Task Dead_letter_a_permanent_failure_at_once(string kind)
    {
        var recorder = new Recorder();
        Error error = kind switch
        {
            "validation" => new ValidationError { Message = "invalid" },
            "bad_request" => new BadRequestError { Message = "bad" },
            _ => new InternalError { Message = "never works" }.AsPermanent(),
        };
        var script = new Script<OrderPlaced> { Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(error)) };
        await using var host = await StartOrdersAsync(script, recorder);

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(1);
        var events = await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["a#1"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
    }

    [Test]
    public async Task Treat_an_exception_in_a_handler_as_a_transient_internal_error()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, context, _) => context.DeliveryAttempt == 1
                ? throw new InvalidOperationException("connection string: Password=hunter2")
                : Task.FromResult(Script<OrderPlaced>.Ok),
        };
        await using var host = await StartOrdersAsync(script, recorder);

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(2);
        await recorder.SettleAsync();

        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Never_write_an_exception_message_to_the_logs_at_the_default_level()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, _, _) => throw new InvalidOperationException("Password=hunter2"),
        };
        await using var host = await StartOrdersAsync(script, recorder, o => o with { MaxDeliveryAttempts = 1 });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(1);
        await recorder.SettleAsync();

        await Assert.That(host.Logs.Entries.Any(entry => entry.Message.Contains("hunter2"))).IsFalse();
        await Assert.That(host.Logs.Entries.Any(entry => entry.EventId is >= 201 and <= 299)).IsTrue();
    }

    [Test]
    public async Task Dead_letter_a_malformed_payload_at_once_without_calling_the_handler()
    {
        var recorder = new Recorder();
        await using var host = await StartOrdersAsync(new Script<OrderPlaced>(), recorder);

        var sent = await host.Transport.SendAsync(
            new OutboundMessage
            {
                Destination = "orders",
                MessageId = "bad",
                ContentType = "application/json",
                Body = "{ not json"u8.ToArray(),
            },
            CancellationToken.None);
        await Task.Delay(300);

        await Assert.That(sent.IsSuccess).IsTrue();
        await Assert.That(recorder.Events).IsEmpty();
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
        await Assert.That(host.Transport.DeadLetters("orders").Single().ErrorType).IsEqualTo("DeserializationError");
    }

    [Test]
    public async Task Count_a_redelivery_after_a_rate_limit_and_honour_its_retry_after()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, context, _) => Task.FromResult(context.DeliveryAttempt == 1
                ? Script<OrderPlaced>.Fail(new RateLimitError { Message = "slow down", RetryAfter = TimeSpan.FromMilliseconds(150) })
                : Script<OrderPlaced>.Ok),
        };
        await using var host = await StartOrdersAsync(script, recorder);

        var started = TimeProvider.System.GetTimestamp();
        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(2);
        var waited = TimeProvider.System.GetElapsedTime(started);

        await Assert.That(waited).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(140));
    }

    [Test]
    public async Task Dispatch_several_message_types_on_one_queue_by_their_wire_names()
    {
        var recorder = new Recorder();
        var shipped = new Script<OrderShipped>();
        var paid = new Script<OrderPaid>();
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderShipped>("events")
                .MapPublisher<OrderPaid>("events")
                .AddConsumer(
                    o => Fast(o, "events"),
                    routes => routes
                        .Handle<OrderShipped, ScriptedHandler<OrderShipped>>()
                        .Handle<OrderPaid, ScriptedHandler<OrderPaid>>()),
            services => services.AddSingleton(shipped).AddSingleton(paid).AddSingleton(recorder));

        await host.Publisher.PublishAsync(new OrderShipped("s1"));
        await host.Publisher.PublishAsync(new OrderPaid("p1"));
        var events = await recorder.WaitForAsync(2);

        await Assert.That(events).IsEquivalentTo(["s1#1", "p1#1"]);
    }

    [Test]
    public async Task Accept_an_old_alias_of_a_wire_name()
    {
        var recorder = new Recorder();
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .AddConsumer(
                    o => Fast(o, "events"),
                    routes => routes
                        .Handle<OrderShipped, ScriptedHandler<OrderShipped>>()
                        .Handle<OrderPaid, ScriptedHandler<OrderPaid>>()),
            services => services.AddSingleton(new Script<OrderShipped>()).AddSingleton(new Script<OrderPaid>()).AddSingleton(recorder));

        await host.Transport.SendAsync(
            new OutboundMessage
            {
                Destination = "events",
                MessageId = "old",
                Type = "shipment.sent",
                ContentType = "application/json",
                Body = """{"Id":"s9"}"""u8.ToArray(),
            },
            CancellationToken.None);

        var events = await recorder.WaitForAsync(1);

        await Assert.That(events).IsEquivalentTo(["s9#1"]);
    }

    [Test]
    public async Task Retry_an_unknown_message_type_up_to_the_delivery_limit_and_then_dead_letter_it()
    {
        var recorder = new Recorder();
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder.AddConsumer(
                o => Fast(o, "events") with { MaxDeliveryAttempts = 3 },
                routes => routes
                    .Handle<OrderShipped, ScriptedHandler<OrderShipped>>()
                    .Handle<OrderPaid, ScriptedHandler<OrderPaid>>()),
            services => services.AddSingleton(new Script<OrderShipped>()).AddSingleton(new Script<OrderPaid>()).AddSingleton(recorder));

        await host.Transport.SendAsync(
            new OutboundMessage
            {
                Destination = "events",
                MessageId = "future",
                Type = "order.refunded",
                ContentType = "application/json",
                Body = """{"Id":"r1"}"""u8.ToArray(),
            },
            CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (host.Transport.DeadLetterCount("events") == 0)
            await Task.Delay(10, timeout.Token);

        var dead = host.Transport.DeadLetters("events").Single();
        await Assert.That(recorder.Events).IsEmpty();
        await Assert.That(host.Transport.Delivered("events")).IsEqualTo(3);
        await Assert.That(dead.Reason).IsEqualTo("MaxDeliveryAttemptsExceeded");
        await Assert.That(dead.ErrorType).IsEqualTo("UnknownMessageTypeError");
    }

    [Test]
    public async Task Fail_the_build_when_no_transport_is_registered()
    {
        var services = new ServiceCollection();
        services.AddDarkPeakMessaging(builder => builder
            .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with { Queue = "orders" }));
        services.AddSingleton(new Script<OrderPlaced>()).AddSingleton(new Recorder());

        await Assert.That(() => services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }))
            .Throws<AggregateException>();
    }

    [Test]
    public async Task Reject_two_consumers_with_the_same_name_when_registering()
    {
        await Assert.That(() => new ServiceCollection().AddDarkPeakMessaging(builder => builder
                .UseInMemory()
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with { Queue = "orders" })
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with { Queue = "orders" })))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Reject_a_message_type_with_two_different_handlers()
    {
        await Assert.That(() => new ServiceCollection().AddDarkPeakMessaging(builder => builder
                .UseInMemory()
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with { Queue = "a" })
                .AddConsumer<OrderPlaced, OtherOrderHandler>(o => o with { Queue = "b" })))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Reject_a_wire_name_that_is_not_lower_case()
    {
        await Assert.That(() => new ServiceCollection().AddDarkPeakMessaging(builder => builder
                .UseInMemory()
                .MapPublisher<OrderPlaced>("orders", "Order.Placed")))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Reject_a_consumer_of_several_types_when_one_has_no_wire_name()
    {
        await Assert.That(() => new ServiceCollection().AddDarkPeakMessaging(builder => builder
                .UseInMemory()
                .AddConsumer(
                    o => o with { Queue = "events" },
                    routes => routes
                        .Handle<OrderPlaced, ScriptedHandler<OrderPlaced>>()
                        .Handle<OrderPaid, ScriptedHandler<OrderPaid>>())))
            .Throws<ArgumentException>();
    }

    private sealed class OtherOrderHandler : IMessageHandler<OrderPlaced>
    {
        public Task<Result<Unit, Error>> HandleAsync(OrderPlaced message, MessageContext context, CancellationToken cancellationToken) =>
            Task.FromResult(Script<OrderPlaced>.Ok);
    }
}
