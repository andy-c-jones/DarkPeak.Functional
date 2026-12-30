using DarkPeak.Functional.Messaging.InMemory;

namespace DarkPeak.Functional.Messaging.Tests;

// A consumer that stops must give back every delivery it has not settled, to its place in the queue, and a consumer started later on the same
// transport must get them in publish order. These tests play the runtime's side with a bare processor, so that they can hold a delivery at the
// head of a key while the consumer stops.
public sealed class InMemoryTransportHandbackShould
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static OutboundMessage Message(string queue, string id, string? key = null) => new()
    {
        Destination = queue,
        MessageId = id,
        ContentType = "text/plain",
        Body = new byte[] { 1 },
        OrderingKey = key,
    };

    private static ConsumeEndpoint Endpoint(string queue, bool ordered, int window = 1, int concurrency = 4) =>
        new() { Queue = queue, Name = queue, Ordered = ordered, MaxConcurrency = concurrency, MaxInFlightPerKey = window };

    private static async Task<IConsumerHandle> StartAsync(InMemoryTransport transport, ConsumeEndpoint endpoint, DeliveryProcessor processor) =>
        (await transport.StartConsumingAsync(endpoint, processor, CancellationToken.None)).GetValueOrThrow();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition())
            await Task.Delay(5, timeout.Token);
    }

    [Test]
    public async Task Return_a_blocked_head_and_its_successors_to_their_places_and_deliver_them_in_order_to_the_next_consumer()
    {
        var transport = new InMemoryTransport();
        var queue = "orders";
        var seen = new List<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var id in new[] { "a1", "a2", "a3" })
            await transport.SendAsync(Message(queue, id, "A"), CancellationToken.None);

        // The head blocks until the consumer is told to stop, then hands itself back, like a runtime whose grace period has run out.
        var first = await StartAsync(transport, Endpoint(queue, ordered: true), async (delivery, _) =>
        {
            lock (seen)
                seen.Add($"{delivery.MessageId}#{delivery.DeliveryAttempt}");

            await release.Task;
            return new Redeliver(null);
        });
        await WaitUntilAsync(() => seen.Count == 1);

        var stopping = first.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        var stoppedEarly = stopping.IsCompleted;
        release.SetResult();
        await stopping.WaitAsync(Patience);

        // Nothing was lost, nothing was delivered twice while stopping (no spin), and the head is still first.
        await Assert.That(stoppedEarly).IsFalse();
        await Assert.That(transport.Pending(queue)).IsEqualTo(3);
        await Assert.That(transport.Delivered(queue)).IsEqualTo(1);

        await transport.SendAsync(Message(queue, "a4", "A"), CancellationToken.None);
        var later = new List<string>();
        var second = await StartAsync(transport, Endpoint(queue, ordered: true), (delivery, _) =>
        {
            lock (later)
                later.Add($"{delivery.MessageId}#{delivery.DeliveryAttempt}");

            return Task.FromResult<Disposition>(new Acknowledge());
        });
        await WaitUntilAsync(() => later.Count == 4);
        await second.StopAsync(CancellationToken.None);

        await Assert.That(string.Join(",", later)).IsEqualTo("a1#2,a2#1,a3#1,a4#1");
        await Assert.That(transport.Pending(queue)).IsEqualTo(0);
    }

    [Test]
    public async Task Stop_without_spinning_when_the_processor_keeps_handing_a_delivery_back()
    {
        var transport = new InMemoryTransport();
        await transport.SendAsync(Message("orders", "a1", "A"), CancellationToken.None);
        var calls = 0;
        var handle = await StartAsync(transport, Endpoint("orders", ordered: true), (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<Disposition>(new Redeliver(null));
        });
        await WaitUntilAsync(() => Volatile.Read(ref calls) > 0);

        await handle.StopAsync(CancellationToken.None).WaitAsync(Patience);
        var atStop = Volatile.Read(ref calls);
        await Task.Delay(200);

        await Assert.That(Volatile.Read(ref calls)).IsEqualTo(atStop);
        await Assert.That(transport.Pending("orders")).IsEqualTo(1);
    }

    [Test]
    public async Task Keep_the_messages_of_other_keys_flowing_while_a_head_is_blocked()
    {
        var transport = new InMemoryTransport();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        await transport.SendAsync(Message("orders", "a1", "A"), CancellationToken.None);
        await transport.SendAsync(Message("orders", "a2", "A"), CancellationToken.None);
        await transport.SendAsync(Message("orders", "b1", "B"), CancellationToken.None);
        var handle = await StartAsync(transport, Endpoint("orders", ordered: true), async (delivery, _) =>
        {
            lock (seen)
                seen.Add(delivery.MessageId);

            if (delivery.MessageId == "a1")
                await release.Task;

            return new Acknowledge();
        });

        await WaitUntilAsync(() => seen.Contains("b1"));
        var whileBlocked = seen.ToArray();
        release.SetResult();
        await WaitUntilAsync(() => seen.Count == 3);
        await handle.StopAsync(CancellationToken.None);

        // b1 is not held up by A's head, and a2 does not pass it.
        await Assert.That(whileBlocked).IsEquivalentTo(["a1", "b1"]);
        await Assert.That(seen.IndexOf("a1")).IsLessThan(seen.IndexOf("a2"));
    }

    [Test]
    public async Task Keep_a_blocked_key_in_order_across_competing_ordered_consumers_and_forget_idle_keys()
    {
        var transport = new InMemoryTransport();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        await transport.SendAsync(Message("orders", "a1", "A"), CancellationToken.None);
        await transport.SendAsync(Message("orders", "a2", "A"), CancellationToken.None);
        var first = await StartAsync(transport, Endpoint("orders", ordered: true), async (delivery, _) =>
        {
            lock (seen)
                seen.Add($"first:{delivery.MessageId}");

            if (delivery.MessageId == "a1")
                await release.Task;

            return new Acknowledge();
        });
        await WaitUntilAsync(() => seen.Contains("first:a1"));

        // A second consumer on the same queue starts while the head of key A is held by the first, with its suffix and another key waiting.
        await transport.SendAsync(Message("orders", "b1", "B"), CancellationToken.None);
        var second = await StartAsync(transport, Endpoint("orders", ordered: true), (delivery, _) =>
        {
            lock (seen)
                seen.Add($"second:{delivery.MessageId}");

            return Task.FromResult<Disposition>(new Acknowledge());
        });
        await WaitUntilAsync(() => seen.Any(entry => entry.EndsWith(":b1")));
        await Task.Delay(200);
        var whileBlocked = seen.ToArray();
        var keysWhileBlocked = transport.KeysInFlight("orders");

        release.SetResult();
        await WaitUntilAsync(() => seen.Any(entry => entry.EndsWith(":a2")));
        await WaitUntilAsync(() => transport.KeysInFlight("orders") == 0);
        await first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);

        // b1 flowed, a2 did not pass a1 on either consumer, and once everything was settled the queue remembers no key.
        await Assert.That(whileBlocked.Any(entry => entry.EndsWith(":a2"))).IsFalse();
        await Assert.That(whileBlocked.Any(entry => entry.EndsWith(":b1"))).IsTrue();
        await Assert.That(keysWhileBlocked).IsEqualTo(1);
        await Assert.That(transport.Pending("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Not_let_a_second_ordered_consumer_split_a_key_that_the_first_holds_with_a_window_above_one()
    {
        var transport = new InMemoryTransport();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        foreach (var id in new[] { "a1", "a2", "a3" })
            await transport.SendAsync(Message("orders", id, "A"), CancellationToken.None);

        // The owner has room in its window for a2 and a3, but its single slot is taken by a1, so only another consumer could take them.
        var first = await StartAsync(transport, Endpoint("orders", ordered: true, window: 3, concurrency: 1), async (delivery, _) =>
        {
            lock (seen)
                seen.Add($"first:{delivery.MessageId}");

            await release.Task;
            return new Acknowledge();
        });
        await WaitUntilAsync(() => seen.Contains("first:a1"));

        await transport.SendAsync(Message("orders", "b1", "B"), CancellationToken.None);
        var second = await StartAsync(transport, Endpoint("orders", ordered: true, window: 3), (delivery, _) =>
        {
            lock (seen)
                seen.Add($"second:{delivery.MessageId}");

            return Task.FromResult<Disposition>(new Acknowledge());
        });
        await WaitUntilAsync(() => seen.Contains("second:b1"));
        await Task.Delay(200);
        var whileHeld = seen.ToArray();

        release.SetResult();
        await WaitUntilAsync(() => seen.Count == 4);
        await first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);

        // Key B flowed on the second consumer and key A was not split while the first held its head. Once that was settled the key was free
        // again, and its messages followed in publish order, whichever consumer took them.
        await Assert.That(whileHeld).IsEquivalentTo(["first:a1", "second:b1"]);
        await Assert.That(string.Join(",", seen.Where(entry => entry.Contains(":a")).Select(entry => entry[(entry.IndexOf(':') + 1)..]))).IsEqualTo("a1,a2,a3");
        await Assert.That(transport.KeysInFlight("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Let_the_owner_of_a_key_fill_its_own_window_and_take_the_next_message_while_another_consumer_takes_other_keys()
    {
        var transport = new InMemoryTransport();
        var gates = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>();
        TaskCompletionSource Gate(string id) => gates.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var seen = new List<string>();
        foreach (var id in new[] { "a1", "a2", "a3", "a4" })
            await transport.SendAsync(Message("orders", id, "A"), CancellationToken.None);

        // Three slots, a window of three: the owner fills its window with a1 to a3 and holds all of them.
        var first = await StartAsync(transport, Endpoint("orders", ordered: true, window: 3, concurrency: 3), async (delivery, _) =>
        {
            lock (seen)
                seen.Add($"first:{delivery.MessageId}");

            await Gate(delivery.MessageId).Task;
            return new Acknowledge();
        });
        await WaitUntilAsync(() => seen.Count == 3);

        await transport.SendAsync(Message("orders", "b1", "B"), CancellationToken.None);
        var second = await StartAsync(transport, Endpoint("orders", ordered: true, window: 3), (delivery, _) =>
        {
            lock (seen)
                seen.Add($"second:{delivery.MessageId}");

            return Task.FromResult<Disposition>(new Acknowledge());
        });
        await WaitUntilAsync(() => seen.Contains("second:b1"));
        await Task.Delay(200);
        var whileFull = seen.ToArray();

        // A slot frees up: the next message of the key goes to the owner, not to the other consumer.
        Gate("a1").SetResult();
        await WaitUntilAsync(() => seen.Contains("first:a4"));
        foreach (var id in new[] { "a2", "a3", "a4" })
            Gate(id).SetResult();

        await WaitUntilAsync(() => transport.KeysInFlight("orders") == 0 && transport.Pending("orders") == 0);
        await first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);

        await Assert.That(whileFull).IsEquivalentTo(["first:a1", "first:a2", "first:a3", "second:b1"]);
        await Assert.That(seen.Count(entry => entry.StartsWith("second:"))).IsEqualTo(1);
    }

    [Test]
    public async Task Not_lose_a_delivery_when_the_processor_throws_before_it_returns_a_task()
    {
        var transport = new InMemoryTransport();
        await transport.SendAsync(Message("orders", "a1"), CancellationToken.None);
        var calls = 0;
        var handle = await StartAsync(transport, Endpoint("orders", ordered: false), (delivery, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("broken processor");

            return Task.FromResult<Disposition>(new Acknowledge());
        });

        await WaitUntilAsync(() => Volatile.Read(ref calls) == 2);
        await handle.StopAsync(CancellationToken.None);

        await Assert.That(transport.Pending("orders")).IsEqualTo(0);
        await Assert.That(transport.DeadLetterCount("orders")).IsEqualTo(0);
    }

    [Test]
    public async Task Never_copy_the_message_of_an_internal_error_into_a_dead_letter()
    {
        var transport = new InMemoryTransport();
        await transport.SendAsync(Message("orders", "a1"), CancellationToken.None);
        var secret = new InternalError { Message = "connection string Password=hunter2", Code = "BOOM" };
        var handle = await StartAsync(transport, Endpoint("orders", ordered: false), (_, _) =>
            Task.FromResult<Disposition>(new DeadLetter("Permanent: InternalError", secret.AsPermanent())));

        await WaitUntilAsync(() => transport.DeadLetterCount("orders") == 1);
        await handle.StopAsync(CancellationToken.None);

        var dead = transport.DeadLetters("orders").Single();
        await Assert.That(dead.ErrorMessage).DoesNotContain("hunter2");
        await Assert.That(dead.ErrorType).IsEqualTo(nameof(InternalError));
    }
}
