using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

public sealed class DeadLetterReplayShould
{
    private static Task<MessagingTestHost> StartAsync(Script<OrderPlaced> script, Recorder recorder) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("orders")
                .AddDeadLetterReplay()
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with
                {
                    Queue = "orders",
                    RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                    ShutdownGracePeriod = TimeSpan.FromSeconds(1),
                }),
            services => services.AddSingleton(script).AddSingleton(recorder));

    private static Script<OrderPlaced> Rejecting(string id) => new()
    {
        Handle = (message, _, _) => Task.FromResult(message.Id == id
            ? Script<OrderPlaced>.Fail(new ValidationError { Message = "not yet" })
            : Script<OrderPlaced>.Ok),
    };

    private static async Task WaitForDeadLettersAsync(MessagingTestHost host, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (host.Transport.DeadLetterCount("orders") < count)
            await Task.Delay(10, timeout.Token);
    }

    [Test]
    public async Task Replay_a_dead_letter_as_a_fresh_message_once_the_cause_is_fixed()
    {
        var recorder = new Recorder();
        var script = Rejecting("a");
        await using var host = await StartAsync(script, recorder);
        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await WaitForDeadLettersAsync(host, 1);

        script.Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Ok);
        var report = await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("orders", new ReplayOptions());
        var events = await recorder.WaitForAsync(2);

        await Assert.That(report.GetValueOrThrow()).IsEqualTo(new ReplayReport(1, 1, 0, 0, 0));
        await Assert.That(events).IsEquivalentTo(["a#1", "a#1"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Count_each_replay_in_a_header_and_clear_the_dead_letter_headers()
    {
        var recorder = new Recorder();
        var seen = new List<IReadOnlyDictionary<string, string>>();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, context, _) =>
            {
                lock (seen)
                    seen.Add(context.Headers);

                return Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "still wrong" }));
            },
        };
        await using var host = await StartAsync(script, recorder);
        var replayer = host.Services.GetRequiredService<IDeadLetterReplayer>();

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await WaitForDeadLettersAsync(host, 1);
        (await replayer.ReplayAsync("orders", new ReplayOptions())).GetValueOrThrow();
        await recorder.WaitForAsync(2);
        await WaitForDeadLettersAsync(host, 1);
        (await replayer.ReplayAsync("orders", new ReplayOptions())).GetValueOrThrow();
        await recorder.WaitForAsync(3);

        await Assert.That(seen[0].ContainsKey(MessagingHeaders.ReplayCount)).IsFalse();
        await Assert.That(seen[1][MessagingHeaders.ReplayCount]).IsEqualTo("1");
        await Assert.That(seen[2][MessagingHeaders.ReplayCount]).IsEqualTo("2");
        await Assert.That(seen[2].ContainsKey(MessagingHeaders.DeadLetterReason)).IsFalse();
    }

    [Test]
    public async Task Replay_only_the_dead_letters_the_filter_accepts_and_leave_the_rest()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "no" })),
        };
        await using var host = await StartAsync(script, recorder);
        await host.Publisher.PublishAsync(new OrderPlaced("keep"));
        await host.Publisher.PublishAsync(new OrderPlaced("move"));
        await WaitForDeadLettersAsync(host, 2);

        script.Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Ok);
        var report = await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync(
            "orders", new ReplayOptions { Filter = message => System.Text.Encoding.UTF8.GetString(message.Delivery.Body.Span).Contains("move") });
        await recorder.WaitForAsync(3);

        await Assert.That(report.GetValueOrThrow()).IsEqualTo(new ReplayReport(2, 1, 1, 0, 0));
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
    }

    [Test]
    public async Task Change_nothing_on_a_dry_run()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(Rejecting("a"), recorder);
        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await WaitForDeadLettersAsync(host, 1);

        var report = await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("orders", new ReplayOptions { DryRun = true });
        await recorder.SettleAsync();

        await Assert.That(report.GetValueOrThrow()).IsEqualTo(new ReplayReport(1, 0, 0, 0, 0));
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
        await Assert.That(recorder.Events).IsEquivalentTo(["a#1"]);
    }

    [Test]
    public async Task Replay_no_more_than_the_limit()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced> { Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "no" })) };
        await using var host = await StartAsync(script, recorder);
        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        await WaitForDeadLettersAsync(host, 3);

        script.Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Ok);
        var report = await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("orders", new ReplayOptions { MaxMessages = 2 });

        await Assert.That(report.GetValueOrThrow().Replayed).IsEqualTo(2);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
    }

    [Test]
    public async Task Stop_with_the_cancellation_and_put_every_dead_letter_back_when_cancelled_before_it_starts()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced> { Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "no" })) };
        await using var host = await StartAsync(script, recorder);
        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        await WaitForDeadLettersAsync(host, 3);

        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var caught = await CaughtAsync(() => host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("orders", new ReplayOptions(), cancel.Token));

        // Cancelling is not a report of success: the caller is told, nothing was replayed and nothing is stuck on a lease nobody will settle.
        await Assert.That(caught).IsAssignableTo<OperationCanceledException>();
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(3);
    }

    [Test]
    public async Task Put_back_only_the_dead_letters_it_did_not_replay_when_cancelled_while_throttled()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced> { Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "no" })) };
        await using var host = await StartAsync(script, recorder);
        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        await WaitForDeadLettersAsync(host, 3);
        await recorder.WaitForAsync(3);

        script.Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Ok);
        using var cancel = new CancellationTokenSource();
        var replay = host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync(
            "orders", new ReplayOptions { Throttle = TimeSpan.FromMinutes(1) }, cancel.Token);
        await recorder.WaitForAsync(4);
        await cancel.CancelAsync();
        var caught = await CaughtAsync(() => replay);
        var events = await recorder.SettleAsync();

        // The first was replayed and stays replayed: putting its lease back would bring the same dead letter back and send it twice.
        await Assert.That(caught).IsAssignableTo<OperationCanceledException>();
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(2);
        await Assert.That(events.Count).IsEqualTo(4);
    }

    [Test]
    public async Task Keep_the_route_back_of_a_replayed_request()
    {
        var service = new PriceService
        {
            Answer = _ => Result.Failure<Price, Error>(new InternalError { Message = "the price database is down" }),
        };
        var recorder = new Recorder();
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<PriceQuery>("prices")
                .AddRequester()
                .AddDeadLetterReplay()
                .AddRequestHandler<PriceQuery, Price, PriceHandler>(o => o with
                {
                    Queue = "prices",
                    MaxDeliveryAttempts = 1,
                    ShutdownGracePeriod = TimeSpan.FromSeconds(1),
                }),
            services => services.AddSingleton(service).AddSingleton(recorder));

        var answer = await host.Services.GetRequiredService<IMessageRequester>()
            .RequestAsync<PriceQuery, Price>(new PriceQuery("sku"), new RequestOptions { Timeout = TimeSpan.FromSeconds(5) });
        var original = host.Transport.DeadLetters("prices").Single().Delivery.ReplyTo;

        service.Answer = query => Result.Success<Price, Error>(new Price(query.Sku, 1m));
        var report = await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("prices", new ReplayOptions());
        await recorder.WaitForAsync(2);
        await recorder.SettleAsync();

        // The request is handled again and its answer is addressed to the requester: it was not dead-lettered as a request nobody can answer.
        await Assert.That(answer).IsTypeOf<Failure<Price, Error>>();
        await Assert.That(original).IsNotNull();
        await Assert.That(report.GetValueOrThrow()).IsEqualTo(new ReplayReport(1, 1, 0, 0, 0));
        await Assert.That(host.Transport.DeadLetterCount("prices")).IsEqualTo(0);
    }

    [Test]
    public async Task Report_a_dead_letter_it_could_not_put_back()
    {
        var recorder = new Recorder();
        await using var host = await MessagingTestHost.StartAsync(
            builder =>
            {
                builder.Services.AddSingleton<IDeadLetterTransport>(sp => new ReleaseRefusingTransport(sp.GetRequiredService<InMemoryTransport>()));
                builder
                    .MapPublisher<OrderPlaced>("orders")
                    .AddDeadLetterReplay()
                    .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with { Queue = "orders", ShutdownGracePeriod = TimeSpan.FromSeconds(1) });
            },
            services => services.AddSingleton(Rejecting("a")).AddSingleton(recorder));
        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await WaitForDeadLettersAsync(host, 1);

        var report = await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("orders", new ReplayOptions { Filter = _ => false });

        await Assert.That(report.GetValueOrThrow()).IsEqualTo(new ReplayReport(1, 0, 1, 0, 0));
        await Assert.That(host.Logs.Entries.Count(entry => entry.EventId == 229)).IsEqualTo(1);
    }

    private static async Task<Exception?> CaughtAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    /// <summary>Hands out the dead letters of the in-memory transport, but its leases cannot be released.</summary>
    private sealed class ReleaseRefusingTransport(InMemoryTransport inner) : IDeadLetterTransport
    {
        public Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(string queue, int max, CancellationToken cancellationToken) =>
            inner.PeekDeadLettersAsync(queue, max, cancellationToken);

        public async Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(string queue, int max, CancellationToken cancellationToken) =>
            (await inner.ReceiveDeadLettersAsync(queue, max, cancellationToken)).Map<IReadOnlyList<IDeadLetterLease>>(
                leases => [.. leases.Select(lease => (IDeadLetterLease)new RefusingLease(lease))]);
    }

    private sealed class RefusingLease(IDeadLetterLease inner) : IDeadLetterLease
    {
        public DeadLetteredMessage Message => inner.Message;

        public Task<Result<Unit, Error>> RemoveAsync(CancellationToken cancellationToken) => inner.RemoveAsync(cancellationToken);

        public Task<Result<Unit, Error>> ReleaseAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure<Unit, Error>(new ExternalServiceError { Message = "the lock was lost" }));
    }
}
