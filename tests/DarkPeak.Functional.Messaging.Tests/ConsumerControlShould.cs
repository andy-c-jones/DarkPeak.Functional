using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

public sealed class ConsumerControlShould
{
    private static ConsumerOptions Fast(ConsumerOptions options) =>
        options with { Queue = "orders", RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5), ShutdownGracePeriod = TimeSpan.FromSeconds(1) };

    private static Task<MessagingTestHost> StartAsync(
        Script<OrderPlaced> script, Recorder recorder, Func<ConsumerOptions, ConsumerOptions>? options = null) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("orders")
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(options?.Invoke(o) ?? o)),
            services => services.AddSingleton(script).AddSingleton(recorder));

    private static CircuitBreakerOpenError Open(int retryAfterMs) =>
        new() { Message = "open", RetryAfter = TimeSpan.FromMilliseconds(retryAfterMs) };

    // The handler fails with each of the errors in turn (null succeeds) and then succeeds, counting calls rather than deliveries.
    private static Script<OrderPlaced> Scripted(params Error?[] failures)
    {
        var calls = 0;
        return new Script<OrderPlaced>
        {
            Handle = (_, _, _) =>
            {
                var call = Interlocked.Increment(ref calls) - 1;
                return Task.FromResult(call < failures.Length && failures[call] is { } error ? Script<OrderPlaced>.Fail(error) : Script<OrderPlaced>.Ok);
            },
        };
    }

    [Test]
    public async Task Report_a_running_consumer_by_its_queue_name()
    {
        await using var host = await StartAsync(new Script<OrderPlaced>(), new Recorder());

        var status = host.Control.Status("orders").GetValueOrThrow();

        await Assert.That(host.Control.Consumers).IsEquivalentTo(["orders"]);
        await Assert.That(status.State).IsEqualTo(ConsumerState.Running);
        await Assert.That(status.PausedManually).IsFalse();
    }

    [Test]
    public async Task Pause_and_resume_a_consumer_on_an_operators_behalf()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new Script<OrderPlaced>(), recorder);

        (await host.Control.PauseAsync("orders")).GetValueOrThrow();
        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        var whilePaused = await recorder.SettleAsync();
        var paused = host.Control.Status("orders").GetValueOrThrow();

        (await host.Control.ResumeAsync("orders")).GetValueOrThrow();
        var afterResume = await recorder.WaitForAsync(1);

        await Assert.That(whilePaused).IsEmpty();
        await Assert.That(paused.IsPaused).IsTrue();
        await Assert.That(paused.PausedManually).IsTrue();
        await Assert.That(afterResume).IsEquivalentTo(["a#1"]);
    }

    [Test]
    public async Task Answer_not_found_for_a_consumer_that_does_not_exist()
    {
        await using var host = await StartAsync(new Script<OrderPlaced>(), new Recorder());

        var paused = await host.Control.PauseAsync("nope");
        var status = host.Control.Status("nope");

        await Assert.That(paused).IsTypeOf<Failure<Unit, Error>>();
        await Assert.That(((Failure<Unit, Error>)paused).Error).IsTypeOf<NotFoundError>();
        await Assert.That(status.IsFailure).IsTrue();
    }

    [Test]
    public async Task Pause_while_the_circuit_is_open_and_resume_by_itself_without_losing_the_message()
    {
        var recorder = new Recorder();
        var script = Scripted(Open(400));
        await using var host = await StartAsync(script, recorder);

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(1);
        await Task.Delay(100);
        var during = host.Control.Status("orders").GetValueOrThrow();

        var events = await recorder.WaitForAsync(2);

        // The refused delivery stays with the consumer: the broker never sees a second one.
        await Assert.That(during.IsPaused).IsTrue();
        await Assert.That(during.PausedByCircuitUntil).IsNotNull();
        await Assert.That(during.PausedManually).IsFalse();
        await Assert.That(events).IsEquivalentTo(["a#1", "a#1"]);
        await Assert.That(host.Transport.Delivered("orders")).IsEqualTo(1);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Never_dead_letter_a_message_for_an_open_circuit_however_often_it_is_refused()
    {
        var recorder = new Recorder();
        var script = Scripted(Open(5), Open(5), Open(5), Open(5), Open(5), Open(5));
        await using var host = await StartAsync(script, recorder, o => o with { MaxDeliveryAttempts = 2 });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        var events = await recorder.WaitForAsync(7);
        await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(Enumerable.Repeat("a#1", 7));
        await Assert.That(host.Transport.Delivered("orders")).IsEqualTo(1);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Keep_taking_messages_when_the_pause_for_a_circuit_is_switched_off()
    {
        var recorder = new Recorder();
        var script = Scripted(Open(400));
        await using var host = await StartAsync(script, recorder, o => o with { PauseWhenCircuitOpen = false });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(1);
        await Task.Delay(100);
        var during = host.Control.Status("orders").GetValueOrThrow();
        var events = await recorder.WaitForAsync(2);

        // The message still waits out the delay the open circuit asked for; the consumer itself is not paused.
        await Assert.That(during.IsPaused).IsFalse();
        await Assert.That(during.PausedByCircuitUntil).IsNull();
        await Assert.That(events).IsEquivalentTo(["a#1", "a#1"]);
    }

    [Test]
    public async Task Stop_the_line_when_a_message_is_dead_lettered_and_resume_on_request()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (message, _, _) => Task.FromResult(message.Id == "poison"
                ? Script<OrderPlaced>.Fail(new ValidationError { Message = "cannot be read" })
                : Script<OrderPlaced>.Ok),
        };
        await using var host = await StartAsync(script, recorder, o => o with { PauseOnDeadLetter = true });

        await host.Publisher.PublishAsync(new OrderPlaced("poison"));
        await host.Publisher.PublishAsync(new OrderPlaced("next"));
        await recorder.WaitForAsync(1);
        var stopped = await recorder.SettleAsync();
        var status = host.Control.Status("orders").GetValueOrThrow();

        (await host.Control.ResumeAsync("orders")).GetValueOrThrow();
        var resumed = await recorder.WaitForAsync(2);

        await Assert.That(stopped).IsEquivalentTo(["poison#1"]);
        await Assert.That(status.IsPaused).IsTrue();
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
        await Assert.That(resumed).IsEquivalentTo(["poison#1", "next#1"]);
    }

    [Test]
    public async Task Stop_cleanly_and_report_the_consumer_as_stopped()
    {
        var host = await StartAsync(new Script<OrderPlaced>(), new Recorder());
        var control = host.Control;

        await host.DisposeAsync();

        await Assert.That(control.Status("orders").GetValueOrThrow().State).IsEqualTo(ConsumerState.Stopped);
    }
}
