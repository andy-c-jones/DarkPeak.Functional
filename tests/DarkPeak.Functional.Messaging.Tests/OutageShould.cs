using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

// An outage (an open circuit by default) says nothing about the message, so the delivery that met it stays with the consumer, keeps its attempt
// number and is tried again when the gate opens. The broker never sees a second delivery, so no other consumer can take the message and judge
// it by a count it did not make. These tests count handler calls, because the attempt number the handler sees does not move during an outage.
public sealed class OutageShould
{
    private static readonly PublishOptions KeyA = new() { OrderingKey = "A" };

    private static CircuitBreakerOpenError Open(int retryAfterMs = 5) =>
        new() { Message = "open", RetryAfter = TimeSpan.FromMilliseconds(retryAfterMs) };

    private static ExternalServiceError Ordinary() => new() { Message = "down" };

    // Fails with each of the errors in turn (null succeeds), then with `then` (success when null), counting calls rather than deliveries.
    private static Script<OrderPlaced> Scripted(Error? then, params Error?[] failures)
    {
        var calls = 0;
        return new Script<OrderPlaced>
        {
            Handle = (_, _, _) =>
            {
                var call = Interlocked.Increment(ref calls) - 1;
                var error = call < failures.Length ? failures[call] : then;
                return Task.FromResult(error is null ? Script<OrderPlaced>.Ok : Script<OrderPlaced>.Fail(error));
            },
        };
    }

    private static ConsumerOptions Fast(ConsumerOptions options) =>
        options with { Queue = "orders", RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5), ShutdownGracePeriod = TimeSpan.FromSeconds(1) };

    private static Task<MessagingTestHost> StartAsync(Script<OrderPlaced> script, Recorder recorder, Func<ConsumerOptions, ConsumerOptions>? options = null) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("orders")
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(options?.Invoke(o) ?? o)),
            services => services.AddSingleton(script).AddSingleton(recorder));

    private static Task<MessagingTestHost> StartBatchAsync(Batches batches, Recorder recorder, bool ordered, int maxAttempts = 2) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("orders")
                .AddBatchConsumer<OrderPlaced, ScriptedBatchHandler>(o => Fast(o with
                {
                    Ordered = ordered,
                    MaxBatchSize = 3,
                    MaxBatchWait = TimeSpan.FromMilliseconds(100),
                    MaxConcurrency = 2,
                    MaxDeliveryAttempts = maxAttempts,
                })),
            services => services.AddSingleton(batches).AddSingleton(recorder));

    [Test]
    public async Task Yield_between_the_retries_of_an_outage_that_asks_for_no_delay_and_stop_when_the_consumer_stops()
    {
        var calls = 0;
        var script = new Script<OrderPlaced>
        {
            Handle = (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(Script<OrderPlaced>.Fail(Open(0)));
            },
        };
        await using var host = await StartAsync(script, new Recorder());

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await Task.Delay(300);
        var whileOpen = Volatile.Read(ref calls);
        var deadLettered = host.Transport.DeadLetterCount("orders");
        await host.DisposeAsync();
        var atStop = Volatile.Read(ref calls);
        await Task.Delay(100);

        // Without a floor the handler would have been called hundreds of thousands of times by a thread that never awaited anything real.
        await Assert.That(whileOpen).IsGreaterThan(1);
        await Assert.That(whileOpen).IsLessThan(100);
        await Assert.That(Volatile.Read(ref calls)).IsEqualTo(atStop);
        await Assert.That(deadLettered).IsEqualTo(0);
    }

    [Test]
    public async Task Not_dead_letter_the_first_ordinary_failure_after_an_outage_when_the_limit_is_two()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(Scripted(null, Open(), Ordinary()), recorder, o => o with { MaxDeliveryAttempts = 2 });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        var events = await recorder.WaitForAsync(3);

        // The outage was retried in place (a#1 twice). Only the ordinary failure went back to the broker, as the second delivery.
        await Assert.That(events).IsEquivalentTo(["a#1", "a#1", "a#2"]);
        await Assert.That(host.Transport.Delivered("orders")).IsEqualTo(2);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Dead_letter_after_as_many_ordinary_failures_as_the_limit_whatever_outages_came_before()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(Scripted(Ordinary(), Open(), Open()), recorder, o => o with { MaxDeliveryAttempts = 2 });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(4);
        var events = await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["a#1", "a#1", "a#1", "a#2"]);
        await Assert.That(host.Transport.DeadLetters("orders").Single().Reason).IsEqualTo("MaxDeliveryAttemptsExceeded");
        await Assert.That(host.Transport.Delivered("orders")).IsEqualTo(2);
    }

    [Test]
    public async Task Keep_counting_rate_limits_as_ordinary_failures()
    {
        var recorder = new Recorder();
        var limited = new RateLimitError { Message = "slow down", RetryAfter = TimeSpan.FromMilliseconds(5) };
        await using var host = await StartAsync(Scripted(limited), recorder, o => o with { MaxDeliveryAttempts = 2 });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(2);
        var events = await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["a#1", "a#2"]);
        await Assert.That(host.Transport.DeadLetters("orders").Single().Reason).IsEqualTo("MaxDeliveryAttemptsExceeded");
    }

    [Test]
    public async Task Charge_an_open_circuit_after_all_when_it_is_not_in_the_outage_set()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(Scripted(Open()), recorder, o => o with { MaxDeliveryAttempts = 2, IsOutage = _ => false });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(2);
        var events = await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["a#1", "a#2"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(1);
    }

    [Test]
    public async Task Hold_an_outage_in_place_on_an_ordered_endpoint_and_count_only_the_ordinary_retry()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(Scripted(null, Open(), Ordinary()), recorder, o => o with { MaxDeliveryAttempts = 2, Ordered = true });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        var events = await recorder.WaitForAsync(3);

        // An ordered endpoint retries every failure in place: the outage keeps the attempt number, the ordinary failure raises it.
        await Assert.That(events).IsEquivalentTo(["a#1", "a#1", "a#2"]);
        await Assert.That(host.Transport.Delivered("orders")).IsEqualTo(1);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Hand_a_held_message_back_without_dead_lettering_it_when_the_consumer_stops()
    {
        var recorder = new Recorder();
        var host = await StartAsync(Scripted(Open(60_000)), recorder, o => o with { MaxDeliveryAttempts = 1 });

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await recorder.WaitForAsync(1);
        var transport = host.Transport;
        await host.DisposeAsync();

        await Assert.That(transport.Pending("orders")).IsEqualTo(1);
        await Assert.That(transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Hold_a_batch_item_that_met_an_outage_and_handle_it_again_without_a_redelivery()
    {
        var recorder = new Recorder();
        var calls = 0;
        var batches = new Batches
        {
            Sorted = true,
            Handle = batch => [.. batch.Select(item => item.Message.Id == "b" && Interlocked.Increment(ref calls) == 1
                ? Script<OrderPlaced>.Fail(Open())
                : Script<OrderPlaced>.Ok)],
        };
        await using var host = await StartBatchAsync(batches, recorder, ordered: false);

        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        var events = await recorder.WaitForAsync(2);
        await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["[a#1,b#1,c#1]", "[b#1]"]);
        await Assert.That(host.Transport.Delivered("orders")).IsEqualTo(3);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Not_dead_letter_a_batch_item_for_an_ordinary_failure_that_follows_an_outage()
    {
        var recorder = new Recorder();
        var calls = 0;
        var batches = new Batches
        {
            Sorted = true,
            Handle = batch => [.. batch.Select(item => item.Message.Id == "b"
                ? Interlocked.Increment(ref calls) switch
                {
                    1 => Script<OrderPlaced>.Fail(Open()),
                    2 => Script<OrderPlaced>.Fail(Ordinary()),
                    _ => Script<OrderPlaced>.Ok,
                }
                : Script<OrderPlaced>.Ok)],
        };
        await using var host = await StartBatchAsync(batches, recorder, ordered: false);

        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        var events = await recorder.WaitForAsync(3);
        await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["[a#1,b#1,c#1]", "[b#1]", "[b#2]"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Retry_an_outage_of_an_ordered_batch_in_place_and_keep_the_order()
    {
        var recorder = new Recorder();
        var calls = 0;
        var batches = new Batches
        {
            Sorted = true,
            Handle = batch => [.. batch.Select(item => item.Message.Id == "a" && Interlocked.Increment(ref calls) == 1
                ? Script<OrderPlaced>.Fail(Open())
                : Script<OrderPlaced>.Ok)],
        };
        await using var host = await StartBatchAsync(batches, recorder, ordered: true);

        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id), KeyA);
        var events = await recorder.WaitForAsync(2);
        await recorder.SettleAsync();

        // The head failed with an outage, so the whole window is handled again, in order, on the same deliveries.
        await Assert.That(events).IsEquivalentTo(["[a#1,b#1,c#1]", "[a#1,b#1,c#1]"]);
        await Assert.That(host.Transport.Delivered("orders")).IsEqualTo(3);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }
}
