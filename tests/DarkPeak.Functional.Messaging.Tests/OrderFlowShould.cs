using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

/// <summary>Sends the message and then reports a failure, the way a broker whose confirmation was lost does.</summary>
public sealed class LostConfirmationTransport(InMemoryTransport inner) : IMessageTransport
{
    private int _lost;

    public int ConfirmationsToLose { get; set; }

    public string System => inner.System;

    public async Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        var sent = await inner.SendAsync(message, cancellationToken);
        return sent is Success<Unit, Error> && Interlocked.Increment(ref _lost) <= ConfirmationsToLose
            ? Result.Failure<Unit, Error>(new PublishError { Message = "The confirmation never arrived.", Code = "CONFIRM_LOST" })
            : sent;
    }

    public Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken) =>
        inner.StartConsumingAsync(endpoint, process, cancellationToken);
}

/// <summary>Bills an order once: the inbox drops a message id the consumer has already handled.</summary>
public sealed class BillingHandler(Script<OrderPlaced> script, InMemoryOutboxStore store, Recorder recorder) : IMessageHandler<OrderPlaced>
{
    public async Task<Result<Unit, Error>> HandleAsync(OrderPlaced message, MessageContext context, CancellationToken cancellationToken)
    {
        var result = await script.Handle(message, context, cancellationToken);
        if (result is not Success<Unit, Error>)
            return result;

        recorder.Add(store.TryRecordInbox("billing", context.MessageId) is FirstDelivery ? $"billed:{message.Id}" : $"duplicate:{message.Id}");
        return result;
    }
}

/// <summary>The pieces working together on one host: outbox, dispatcher, consumer, inbox, dead letters, replay and requests.</summary>
public sealed class OrderFlowShould
{
    private static Task<MessagingTestHost> StartAsync(Script<OrderPlaced> script, Recorder recorder, int confirmationsToLose = 0) =>
        MessagingTestHost.StartAsync(
            builder =>
            {
                builder.UseInMemoryOutbox();
                builder.Services.AddSingleton(sp => new LostConfirmationTransport(sp.GetRequiredService<InMemoryTransport>()) { ConfirmationsToLose = confirmationsToLose });
                builder.Services.AddSingleton<IMessageTransport>(sp => sp.GetRequiredService<LostConfirmationTransport>());
                builder
                    .MapPublisher<OrderPlaced>("orders")
                    .MapPublisher<PriceQuery>("prices")
                    .AddRequester()
                    .AddDeadLetterReplay()
                    .AddOutboxDispatcher(o => o with { PollInterval = TimeSpan.FromMilliseconds(10), Backoff = _ => TimeSpan.FromMilliseconds(20) })
                    .AddConsumer<OrderPlaced, BillingHandler>(o => o with
                    {
                        Queue = "orders",
                        RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                        ShutdownGracePeriod = TimeSpan.FromSeconds(1),
                    })
                    .AddRequestHandler<PriceQuery, Price, PriceHandler>(o => o with
                    {
                        Queue = "prices",
                        RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                        ShutdownGracePeriod = TimeSpan.FromSeconds(1),
                    });
            },
            services => services.AddSingleton(script).AddSingleton(recorder).AddSingleton(new PriceService()));

    private static void Stage(MessagingTestHost host, string id)
    {
        var entry = host.Services.GetRequiredService<IOutbox>().Stage(new OrderPlaced(id)).GetValueOrThrow();
        host.Services.GetRequiredService<InMemoryOutboxStore>().Add(entry);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    [Test]
    public async Task Bill_an_order_once_when_the_dispatcher_sends_it_twice_because_a_confirmation_was_lost()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new Script<OrderPlaced>(), recorder, confirmationsToLose: 1);

        Stage(host, "a");
        await WaitForAsync(() => host.Services.GetRequiredService<InMemoryOutboxStore>().Pending == 0);
        await recorder.SettleAsync();

        var billing = recorder.Events.Where(e => e.StartsWith("billed:") || e.StartsWith("duplicate:")).ToList();
        await Assert.That(billing).IsEquivalentTo(["billed:a", "duplicate:a"]);
        await Assert.That(host.Services.GetRequiredService<LostConfirmationTransport>().ConfirmationsToLose).IsEqualTo(1);
    }

    [Test]
    public async Task Dead_letter_a_rejected_order_replay_it_after_the_fix_and_bill_it_once()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "the tax code is unknown" })),
        };
        await using var host = await StartAsync(script, recorder);

        Stage(host, "a");
        await WaitForAsync(() => host.Transport.DeadLetterCount("orders") == 1);
        script.Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Ok);
        var report = await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("orders", new ReplayOptions());
        await WaitForAsync(() => recorder.Events.Contains("billed:a"));
        await recorder.SettleAsync();

        await Assert.That(report.GetValueOrThrow().Replayed).IsEqualTo(1);
        await Assert.That(recorder.Events.Count(e => e == "billed:a")).IsEqualTo(1);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Answer_a_request_while_orders_are_flowing_through_the_outbox()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new Script<OrderPlaced>(), recorder);

        Stage(host, "a");
        var price = await host.Services.GetRequiredService<IMessageRequester>().RequestAsync<PriceQuery, Price>(new PriceQuery("sku-1"));
        await WaitForAsync(() => recorder.Events.Contains("billed:a"));

        await Assert.That(price.GetValueOrThrow()).IsEqualTo(new Price("sku-1", 9.99m));
        await Assert.That(host.Services.GetRequiredService<InMemoryOutboxStore>().Pending).IsEqualTo(0);
    }
}
