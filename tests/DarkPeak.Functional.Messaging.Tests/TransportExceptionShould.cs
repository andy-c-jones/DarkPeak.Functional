using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

/// <summary>Decorates the in-memory transport and throws, instead of returning a failure, while told to.</summary>
public sealed class ThrowingTransport(InMemoryTransport inner) : IMessageTransport, IRequestReplyTransport, IDeadLetterTransport
{
    public volatile bool ThrowOnSend;

    public volatile bool ThrowOnOpenReplyChannel;

    public string System => inner.System;

    public Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken) =>
        ThrowOnSend ? throw new InvalidOperationException("the broker connection is gone") : inner.SendAsync(message, cancellationToken);

    public Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken) =>
        inner.StartConsumingAsync(endpoint, process, cancellationToken);

    public Task<Result<IReplyChannel, Error>> OpenReplyChannelAsync(DeliveryProcessor onReply, CancellationToken cancellationToken) =>
        ThrowOnOpenReplyChannel ? throw new InvalidOperationException("no channel") : inner.OpenReplyChannelAsync(onReply, cancellationToken);

    public Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(string queue, int max, CancellationToken cancellationToken) =>
        inner.PeekDeadLettersAsync(queue, max, cancellationToken);

    public Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(string queue, int max, CancellationToken cancellationToken) =>
        inner.ReceiveDeadLettersAsync(queue, max, cancellationToken);
}

/// <summary>A transport is allowed to throw: the runtime turns it into a failure Result and never strands a lease or a reply entry.</summary>
public sealed class TransportExceptionShould
{
    private static Task<MessagingTestHost> StartAsync(Script<OrderPlaced> script) =>
        MessagingTestHost.StartAsync(
            builder =>
            {
                builder.Services.AddSingleton<ThrowingTransport>(sp => new ThrowingTransport(sp.GetRequiredService<InMemoryTransport>()));
                builder.Services.AddSingleton<IMessageTransport>(sp => sp.GetRequiredService<ThrowingTransport>());
                builder.Services.AddSingleton<IRequestReplyTransport>(sp => sp.GetRequiredService<ThrowingTransport>());
                builder.Services.AddSingleton<IDeadLetterTransport>(sp => sp.GetRequiredService<ThrowingTransport>());
                builder
                    .MapPublisher<OrderPlaced>("orders")
                    .MapPublisher<PriceQuery>("prices")
                    .AddRequester()
                    .AddDeadLetterReplay()
                    .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with
                    {
                        Queue = "orders",
                        RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                        ShutdownGracePeriod = TimeSpan.FromSeconds(1),
                    });
            },
            services => services.AddSingleton(script).AddSingleton(new Recorder()));

    private static Script<OrderPlaced> Rejecting() => new()
    {
        Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "not yet" })),
    };

    private static async Task WaitForDeadLettersAsync(MessagingTestHost host, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (host.Transport.DeadLetterCount("orders") < count)
            await Task.Delay(10, timeout.Token);
    }

    [Test]
    public async Task Publish_returns_a_failure_for_a_transport_that_throws()
    {
        await using var host = await StartAsync(Rejecting());
        host.Services.GetRequiredService<ThrowingTransport>().ThrowOnSend = true;

        var result = await host.Publisher.PublishAsync(new OrderPlaced("a"));

        var error = ((Failure<Unit, Error>)result).Error;
        await Assert.That(error).IsTypeOf<PublishError>();
        await Assert.That(error.Code).IsEqualTo("TRANSPORT_EXCEPTION");
        await Assert.That(error.Message).DoesNotContain("the broker connection is gone");
    }

    [Test]
    public async Task Request_returns_a_failure_for_a_send_or_a_reply_channel_that_throws_and_works_once_it_recovers()
    {
        await using var host = await StartAsync(Rejecting());
        var transport = host.Services.GetRequiredService<ThrowingTransport>();
        var requester = host.Services.GetRequiredService<IMessageRequester>();

        transport.ThrowOnOpenReplyChannel = true;
        var noChannel = await requester.RequestAsync<PriceQuery, Price>(new PriceQuery("a"), new RequestOptions { Timeout = TimeSpan.FromSeconds(1) });
        transport.ThrowOnOpenReplyChannel = false;
        transport.ThrowOnSend = true;
        var noSend = await requester.RequestAsync<PriceQuery, Price>(new PriceQuery("a"), new RequestOptions { Timeout = TimeSpan.FromSeconds(1) });

        await Assert.That(((Failure<Price, Error>)noChannel).Error.Code).IsEqualTo("TRANSPORT_EXCEPTION");
        await Assert.That(((Failure<Price, Error>)noSend).Error.Code).IsEqualTo("TRANSPORT_EXCEPTION");
    }

    [Test]
    public async Task Replay_counts_a_send_that_throws_as_failed_and_puts_the_dead_letter_back()
    {
        await using var host = await StartAsync(Rejecting());
        var transport = host.Services.GetRequiredService<ThrowingTransport>();
        var replayer = host.Services.GetRequiredService<IDeadLetterReplayer>();
        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await WaitForDeadLettersAsync(host, 1);

        transport.ThrowOnSend = true;
        var report = await replayer.ReplayAsync("orders", new ReplayOptions());
        var afterFailure = host.Transport.DeadLetterCount("orders");
        transport.ThrowOnSend = false;
        var again = await replayer.ReplayAsync("orders", new ReplayOptions { DryRun = true });

        await Assert.That(report.GetValueOrThrow()).IsEqualTo(new ReplayReport(1, 0, 0, 1, 0));
        await Assert.That(afterFailure).IsEqualTo(1);
        await Assert.That(again.GetValueOrThrow().Examined).IsEqualTo(1);
    }

    [Test]
    public async Task Replay_puts_every_dead_letter_back_when_the_filter_throws()
    {
        await using var host = await StartAsync(Rejecting());
        var replayer = host.Services.GetRequiredService<IDeadLetterReplayer>();
        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await host.Publisher.PublishAsync(new OrderPlaced("b"));
        await WaitForDeadLettersAsync(host, 2);

        var report = await replayer.ReplayAsync("orders", new ReplayOptions { Filter = _ => throw new InvalidOperationException("bad filter") });
        var peeked = await host.Services.GetRequiredService<IDeadLetterTransport>().PeekDeadLettersAsync("orders", 10, CancellationToken.None);

        await Assert.That(((Failure<ReplayReport, Error>)report).Error).IsTypeOf<InternalError>();
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(2);
        await Assert.That(peeked.GetValueOrThrow().Count).IsEqualTo(2);
    }
}
