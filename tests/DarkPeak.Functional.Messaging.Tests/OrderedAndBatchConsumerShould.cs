using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

public sealed class OrderedAndBatchConsumerShould
{
    private static readonly PublishOptions KeyA = new() { OrderingKey = "A" };
    private static readonly PublishOptions KeyB = new() { OrderingKey = "B" };

    private static ConsumerOptions Fast(ConsumerOptions options, TimeSpan? backoff = null) =>
        options with
        {
            Queue = "orders",
            RedeliveryBackoff = _ => backoff ?? TimeSpan.FromMilliseconds(5),
            ShutdownGracePeriod = TimeSpan.FromSeconds(1),
        };

    private static Task<MessagingTestHost> StartOrderedAsync(Script<OrderPlaced> script, Recorder recorder, TimeSpan? backoff = null) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("orders")
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(o with { Ordered = true, MaxConcurrency = 4 }, backoff)),
            services => services.AddSingleton(script).AddSingleton(recorder));

    private static Task<MessagingTestHost> StartBatchAsync(Batches batches, Recorder recorder, bool ordered) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("orders")
                .AddBatchConsumer<OrderPlaced, ScriptedBatchHandler>(o => Fast(o with
                {
                    Ordered = ordered,
                    MaxBatchSize = 3,
                    MaxBatchWait = TimeSpan.FromMilliseconds(300),
                    MaxConcurrency = 2,
                })),
            services => services.AddSingleton(batches).AddSingleton(recorder));

    [Test]
    public async Task Retry_a_failed_message_in_place_so_no_later_message_of_the_key_overtakes_it()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (message, context, _) => Task.FromResult(message.Id == "a1" && context.DeliveryAttempt == 1
                ? Script<OrderPlaced>.Fail(new ExternalServiceError { Message = "down" })
                : Script<OrderPlaced>.Ok),
        };
        await using var host = await StartOrderedAsync(script, recorder, TimeSpan.FromMilliseconds(300));

        await host.Publisher.PublishAsync(new OrderPlaced("a1"), KeyA);
        await host.Publisher.PublishAsync(new OrderPlaced("a2"), KeyA);
        await host.Publisher.PublishAsync(new OrderPlaced("b1"), KeyB);
        var events = await recorder.WaitForAsync(4);

        // The key A messages stay in order, and key B is not held up by A's retry.
        var order = events.ToList();
        await Assert.That(order.Where(e => e.StartsWith('a'))).IsEquivalentTo(["a1#1", "a1#2", "a2#1"]);
        await Assert.That(order.IndexOf("b1#1")).IsLessThan(order.IndexOf("a1#2"));
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Stay_blocked_on_a_failing_message_until_it_can_be_handled()
    {
        var recorder = new Recorder();
        var script = new Script<OrderPlaced>
        {
            Handle = (message, context, _) => Task.FromResult(message.Id == "a1" && context.DeliveryAttempt < 4
                ? Script<OrderPlaced>.Fail(new ExternalServiceError { Message = "down" })
                : Script<OrderPlaced>.Ok),
        };
        await using var host = await StartOrderedAsync(script, recorder);

        await host.Publisher.PublishAsync(new OrderPlaced("a1"), KeyA);
        await host.Publisher.PublishAsync(new OrderPlaced("a2"), KeyA);
        var events = await recorder.WaitForAsync(5);

        await Assert.That(events).IsEquivalentTo(["a1#1", "a1#2", "a1#3", "a1#4", "a2#1"]);
    }

    [Test]
    public async Task Hand_a_batch_to_the_handler_and_acknowledge_every_item_that_succeeded()
    {
        var recorder = new Recorder();
        await using var host = await StartBatchAsync(new Batches { Sorted = true }, recorder, ordered: false);

        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        var events = await recorder.WaitForAsync(1);
        await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["[a#1,b#1,c#1]"]);
        await Assert.That(host.Transport.Pending("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Settle_only_the_failed_item_of_a_batch_and_handle_it_alone_next_time()
    {
        var recorder = new Recorder();
        var batches = new Batches
        {
            Sorted = true,
            Handle = batch => [.. batch.Select(item => item.Message.Id == "b" && item.Context.DeliveryAttempt == 1
                ? Script<OrderPlaced>.Fail(new ExternalServiceError { Message = "down" })
                : Script<OrderPlaced>.Ok)],
        };
        await using var host = await StartBatchAsync(batches, recorder, ordered: false);

        foreach (var id in new[] { "a", "b", "c" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        var events = await recorder.WaitForAsync(2);
        await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["[a#1,b#1,c#1]", "[b#2]"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Fail_every_item_when_the_handler_returns_the_wrong_number_of_results()
    {
        var recorder = new Recorder();
        var calls = 0;
        var batches = new Batches
        {
            Sorted = true,
            Handle = batch => Interlocked.Increment(ref calls) == 1 ? [] : [.. batch.Select(_ => Script<OrderPlaced>.Ok)],
        };
        await using var host = await StartBatchAsync(batches, recorder, ordered: false);

        foreach (var id in new[] { "a", "b" })
            await host.Publisher.PublishAsync(new OrderPlaced(id));
        await recorder.WaitForAsync(3);
        var events = await recorder.SettleAsync();

        await Assert.That(events.First()).IsEqualTo("[a#1,b#1]");
        await Assert.That(events.Skip(1).All(e => e is "[a#2]" or "[b#2]" or "[a#2,b#2]")).IsTrue();
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Never_mix_ordering_keys_in_an_ordered_batch()
    {
        var recorder = new Recorder();
        await using var host = await StartBatchAsync(new Batches(), recorder, ordered: true);

        await host.Publisher.PublishAsync(new OrderPlaced("a1"), KeyA);
        await host.Publisher.PublishAsync(new OrderPlaced("b1"), KeyB);
        await host.Publisher.PublishAsync(new OrderPlaced("a2"), KeyA);
        await host.Publisher.PublishAsync(new OrderPlaced("b2"), KeyB);
        await recorder.WaitForAsync(2);
        var events = await recorder.SettleAsync();

        await Assert.That(events.Select(e => e.Trim('[', ']').Split(',').Select(i => i[0]).Distinct().Count()).All(n => n == 1)).IsTrue();
        await Assert.That(events.SelectMany(e => e.Trim('[', ']').Split(',')).Order()).IsEquivalentTo(["a1#1", "a2#1", "b1#1", "b2#1"]);
    }

    [Test]
    public async Task Retry_the_head_of_an_ordered_batch_alone_and_run_the_items_behind_it_again_in_order()
    {
        var recorder = new Recorder();
        var batches = new Batches
        {
            // A handler for an ordered consumer stops at its first failure and fails the rest.
            Handle = batch =>
            {
                var failed = false;
                return [.. batch.Select(item =>
                {
                    failed |= item.Message.Id == "a2" && item.Context.DeliveryAttempt == 1;
                    return failed ? Script<OrderPlaced>.Fail(new ExternalServiceError { Message = "down" }) : Script<OrderPlaced>.Ok;
                })];
            },
        };
        await using var host = await StartBatchAsync(batches, recorder, ordered: true);

        foreach (var id in new[] { "a1", "a2", "a3" })
            await host.Publisher.PublishAsync(new OrderPlaced(id), KeyA);
        await recorder.WaitForAsync(3);
        var events = await recorder.SettleAsync();

        await Assert.That(events).IsEquivalentTo(["[a1#1,a2#1,a3#1]", "[a2#2]", "[a3#1]"]);
        await Assert.That(host.Transport.DeadLetterCount("orders")).IsEqualTo(0);
    }
}
