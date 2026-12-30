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
    public async Task Put_back_the_dead_letters_it_did_not_get_to_when_cancelled()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced> { Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "no" })) };
        await using var host = await StartAsync(script, recorder);
        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        await WaitForDeadLettersAsync(host, 3);

        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync("orders", new ReplayOptions(), cancel.Token);

        // Nothing was replayed, and nothing is stuck on a lease that nobody will settle.
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(3);
    }
}
