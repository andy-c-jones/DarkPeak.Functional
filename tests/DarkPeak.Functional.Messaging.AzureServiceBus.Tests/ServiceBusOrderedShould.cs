using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// Ordered endpoints: one session per key, a window of the key's messages entering the processor in sequence order, a handback that keeps
// its place, and what the transport does when a session lock is lost.
public sealed class ServiceBusOrderedShould
{
    [Test]
    public async Task Enter_a_window_of_one_key_in_publish_order_and_no_more_than_the_window_allows()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);
        for (var i = 1; i <= 5; i++)
            await rig.SendAsync("q", $"A{i}", key: "A");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await release.Task;
            return new Acknowledge();
        });
        await rig.StartAsync("q", recorder.Processor, concurrency: 6, ordered: true, window: 3);

        for (var i = 0; i < 3; i++)
            await recorder.NextAsync();

        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A2,A3");
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(300))).IsFalse();

        release.SetResult();
        await recorder.NextAsync();
        await recorder.NextAsync();
        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A2,A3,A4,A5");
    }

    [Test]
    public async Task Never_keep_more_of_a_key_in_flight_than_the_endpoint_runs_at_once()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);
        for (var i = 1; i <= 4; i++)
            await rig.SendAsync("q", $"A{i}", key: "A");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await release.Task;
            return new Acknowledge();
        });
        await rig.StartAsync("q", recorder.Processor, concurrency: 2, ordered: true, window: 10);

        await recorder.NextAsync();
        await recorder.NextAsync();

        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(300))).IsFalse();
        release.SetResult();
        await recorder.NextAsync();
        await recorder.NextAsync();
        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A2,A3,A4");
    }

    [Test]
    public async Task Work_on_several_keys_at_once_and_on_one_key_one_after_the_other()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);
        foreach (var id in new[] { "A1", "A2", "B1", "B2" })
            await rig.SendAsync("q", id, key: id[..1]);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await release.Task;
            return new Acknowledge();
        });
        await rig.StartAsync("q", recorder.Processor, concurrency: 2, ordered: true, window: 1);

        await recorder.NextAsync();
        await recorder.NextAsync();
        await Assert.That(string.Join(",", recorder.Ids.Order())).IsEqualTo("A1,B1");
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(300))).IsFalse();

        release.SetResult();
        await recorder.NextAsync();
        await recorder.NextAsync();
        var ids = recorder.Ids;
        await Assert.That(Array.IndexOf(ids, "A1")).IsLessThan(Array.IndexOf(ids, "A2"));
        await Assert.That(Array.IndexOf(ids, "B1")).IsLessThan(Array.IndexOf(ids, "B2"));
    }

    [Test]
    public async Task Hand_a_message_back_in_place_and_take_nothing_newer_until_the_window_has_settled()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);
        for (var i = 1; i <= 4; i++)
            await rig.SendAsync("q", $"A{i}", key: "A");

        var handBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (delivery, _, _) =>
        {
            if (delivery is { MessageId: "A1", DeliveryAttempt: 1 })
            {
                await handBack.Task;
                return new Redeliver(null);
            }

            if (delivery.MessageId is "A2" or "A3")
                await release.Task;

            return new Acknowledge();
        });
        await rig.StartAsync("q", recorder.Processor, concurrency: 6, ordered: true, window: 3);

        for (var i = 0; i < 3; i++)
            await recorder.NextAsync();

        // A2 and A3 are in flight when A1 is handed back. A4 must not overtake the handed-back A1, so nothing newer is taken until they have settled.
        handBack.SetResult();
        await Eventually.HoldsAsync(() => rig.Bus.Entries().Contains("abandon q A1"), "A1 is abandoned in place");
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(300))).IsFalse();

        release.SetResult();
        var again = await recorder.NextAsync();
        await recorder.NextAsync();

        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A2,A3,A1,A4");
        await Assert.That(again.DeliveryAttempt).IsEqualTo(2);
        await Assert.That(rig.Bus.Entries().Any(entry => entry.StartsWith("schedule"))).IsFalse();
    }

    [Test]
    public async Task Hold_a_handed_back_message_for_its_delay_and_never_copy_it_behind_the_messages_that_follow()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue(sessions: true);
        await rig.SendAsync("q", "A1", key: "A");
        await rig.SendAsync("q", "A2", key: "A");
        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(call == 1 ? new Redeliver(TimeSpan.FromSeconds(30)) : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await recorder.NextAsync();
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(200))).IsFalse();
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => recorder.Calls >= 3, "A1 is delivered again, then A2");

        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A1,A2");
        await Assert.That(string.Join(",", recorder.Seen.Select(delivery => delivery.DeliveryAttempt))).IsEqualTo("1,2,1");
        await Assert.That(rig.Bus.Entries().Any(entry => entry.StartsWith("schedule"))).IsFalse();
    }

    [Test]
    public async Task Give_up_a_session_whose_lock_was_lost_cancel_its_deliveries_and_take_the_session_again()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue(sessions: true);
        var cancelled = 0;
        var recorder = new Recorder(async (_, call, token) =>
        {
            if (call > 1)
                return new Acknowledge();

            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }

            return new Acknowledge();
        });
        await rig.SendAsync("q", "A1", key: "A");
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await recorder.NextAsync();
        queue.RevokeSession("A");
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => Volatile.Read(ref cancelled) == 1, "the delivery is cancelled once the renewal finds the session lock gone");

        // The broker returned the message when the lock was taken away; the session is accepted again and the second delivery completes it.
        var second = await recorder.NextAsync();
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the redelivery is completed");
        await Assert.That(rig.Log.With(410).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(420).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(409).Any(entry => (string?)entry.Property("Why") == "lost")).IsTrue();
        await Assert.That(rig.Bus.Entries().Count(entry => entry == "complete q A1")).IsEqualTo(1);
    }

    [Test]
    public async Task Give_the_session_up_at_once_when_settling_shows_its_lock_is_gone()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, call, _) =>
        {
            if (call == 1)
                await finish.Task;

            return new Acknowledge();
        });
        await rig.SendAsync("q", "A1", key: "A");
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await recorder.NextAsync();
        queue.RevokeSession("A");
        finish.SetResult();

        await Eventually.HoldsAsync(() => rig.Log.With(410).Length == 1, "the lost session lock is noticed when settling fails");
        var failure = rig.Log.With(416).Single();
        await Assert.That(failure.Property("Action")).IsEqualTo("complete");
        await Assert.That(failure.Property("Reason")).IsEqualTo("SessionLockLost");

        var second = await recorder.NextAsync();
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the redelivery is completed");
    }

    [Test]
    public async Task Release_a_session_that_has_been_idle_and_take_it_again_when_a_message_comes()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue(sessions: true);
        var recorder = new Recorder();
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await rig.SendAsync("q", "A1", key: "A");
        await recorder.NextAsync();
        await Eventually.AdvanceUntilAsync(
            rig.Clock,
            TimeSpan.FromSeconds(1),
            () => rig.Log.With(409).Any(entry => (string?)entry.Property("Why") == "idle"),
            "the idle session is released");

        await Assert.That(rig.Bus.Entries()).Contains("release-session q");

        await rig.SendAsync("q", "A2", key: "A");
        var next = await recorder.NextAsync();
        await Assert.That(next.MessageId).IsEqualTo("A2");
        await Assert.That(next.DeliveryAttempt).IsEqualTo(1);
    }

    [Test]
    public async Task Cancel_a_delivery_at_the_renewal_limit_and_hand_it_back_in_place()
    {
        await using var rig = Rig.Create(fakeClock: true, options => options with { MaxLockRenewalDuration = TimeSpan.FromSeconds(40) });
        var queue = rig.AddQueue(sessions: true);
        var cancelled = 0;
        var recorder = new Recorder(async (_, call, token) =>
        {
            if (call > 1)
                return new Acknowledge();

            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }

            return new Acknowledge();
        });
        await rig.SendAsync("q", "A1", key: "A");
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await recorder.NextAsync();
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => Volatile.Read(ref cancelled) == 1, "the delivery is cancelled at the limit");

        var second = await recorder.NextAsync();
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the redelivery is completed");
        await Assert.That(rig.Log.With(429).Length).IsEqualTo(1);
        await Assert.That(rig.Bus.Entries()).Contains("abandon q A1");
        await Assert.That(rig.Bus.Entries()).Contains("renew-session q");
        await Assert.That(rig.Bus.Entries().Any(entry => entry.StartsWith("renew q"))).IsFalse();
        await Assert.That(rig.Bus.Entries().Any(entry => entry.StartsWith("schedule"))).IsFalse();
    }

    [Test]
    public async Task Stop_taking_messages_while_paused_and_take_them_again_when_resumed()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);
        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor, concurrency: 2, ordered: true, window: 1);

        await consumer.PauseAsync(CancellationToken.None);
        await rig.SendAsync("q", "A1", key: "A");

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Paused);
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(500))).IsFalse();

        await consumer.ResumeAsync(CancellationToken.None);
        var delivery = await recorder.NextAsync();

        await Assert.That(delivery.MessageId).IsEqualTo("A1");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Hand_back_a_message_that_arrives_as_the_consumer_pauses()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);
        var armed = 1;
        rig.Bus.AfterReceive = _ =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
                consumer.PauseAsync(CancellationToken.None).GetAwaiter().GetResult();
        };

        await rig.SendAsync("q", "A1", key: "A");
        await Eventually.HoldsAsync(
            () => rig.Bus.Entries().Contains("abandon q A1") && rig.Log.With(426).Length == 1, "the message that arrived while pausing is handed back");

        await Assert.That(recorder.Calls).IsEqualTo(0);
        await Assert.That(queue.LiveCount).IsEqualTo(1);

        await consumer.ResumeAsync(CancellationToken.None);
        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("A1");
        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(2);
    }

    [Test]
    public async Task Treat_no_session_having_a_message_as_idle_not_as_a_failure()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue(sessions: true);
        var accepts = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "accept-next-session")
                Interlocked.Increment(ref accepts);
        };

        var consumer = await rig.StartAsync("q", new Recorder().Processor, concurrency: 2, ordered: true, window: 1);

        // The fake service times an accept out after 100 ms with the same failure reason the real one uses.
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromMilliseconds(100), () => Volatile.Read(ref accepts) >= 6, "the accepts time out and are asked for again");

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        await Assert.That(rig.Log.With(405)).IsEmpty();
        await Assert.That(rig.Log.With(407)).IsEmpty();
    }

    [Test]
    public async Task Fault_once_however_many_accept_workers_fail_and_run_again_when_resumed()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);
        var denied = 1;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "accept-next-session" && Volatile.Read(ref denied) == 1)
                throw new ServiceBusException("unauthorized", ServiceBusFailureReason.MessagingEntityDisabled);
        };

        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor, concurrency: 3, ordered: true, window: 1);

        await Eventually.HoldsAsync(
            () => consumer.Status.State == ConsumerState.Faulted && rig.Log.With(407).Length == 1, "the consumer faults, however many workers fail, and says so once");
        await Assert.That(consumer.Status.LastError).IsTypeOf<MessagingConfigurationError>();

        Volatile.Write(ref denied, 0);
        await consumer.ResumeAsync(CancellationToken.None);
        await rig.SendAsync("q", "A1", key: "A");
        var delivery = await recorder.NextAsync();

        await Assert.That(delivery.MessageId).IsEqualTo("A1");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        await Assert.That(rig.Log.With(407).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Not_fault_again_for_a_failure_that_began_before_the_consumer_was_resumed()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);
        var accepts = 0;
        using var otherIsFailing = new ManualResetEventSlim();
        using var releaseOther = new ManualResetEventSlim();
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation != "accept-next-session")
                return;

            switch (Interlocked.Increment(ref accepts))
            {
                case 1:
                    // Fails only once the other accept is under way, so that this failure faults the consumer while that one is still in flight.
                    otherIsFailing.Wait(Eventually.Limit);
                    throw new ServiceBusException("unauthorized", ServiceBusFailureReason.MessagingEntityDisabled);
                case 2:
                    // Already on its way to failing when the consumer is resumed; the fix the resume stands for has nothing to do with this failure.
                    otherIsFailing.Set();
                    releaseOther.Wait(Eventually.Limit);
                    throw new ServiceBusException("unauthorized", ServiceBusFailureReason.MessagingEntityDisabled);
            }
        };

        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor, concurrency: 2, ordered: true, window: 1);
        await Eventually.HoldsAsync(
            () => consumer.Status.State == ConsumerState.Faulted && rig.Log.With(407).Length == 1, "one accept faulted the consumer while the other was still failing");

        await consumer.ResumeAsync(CancellationToken.None);
        releaseOther.Set();
        await rig.SendAsync("q", "A1", key: "A");
        var delivery = await recorder.NextAsync(Eventually.Limit);

        await Assert.That(delivery.MessageId).IsEqualTo("A1");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        await Assert.That(rig.Log.With(407).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Take_nothing_after_a_message_whose_completion_the_broker_did_not_confirm()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue(sessions: true);
        await rig.SendAsync("q", "A1", key: "A");
        await rig.SendAsync("q", "A2", key: "A");
        var completes = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "complete" && Interlocked.Increment(ref completes) == 1)
                throw new ServiceBusException("the connection dropped", ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var recorder = new Recorder();
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => rig.Log.With(431).Length == 1, "the session is given up");

        // A2 is what the session would hand out next, so nothing may be received until the session is released and taken again, and that waits for the back-off.
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(200))).IsFalse();
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromMilliseconds(500), () => recorder.Calls >= 3, "A1 is delivered again, then A2");

        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A1,A2");
        await Assert.That(string.Join(",", recorder.Seen.Select(delivery => delivery.DeliveryAttempt))).IsEqualTo("1,2,1");
        await Assert.That(rig.Log.With(416).Single().Property("Action")).IsEqualTo("complete");
        await Assert.That(rig.Log.With(409).Count(entry => (string?)entry.Property("Why") == "unsettled")).IsEqualTo(1);
    }

    [Test]
    public async Task Take_nothing_after_a_message_whose_dead_lettering_the_broker_did_not_confirm()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue(sessions: true);
        await rig.SendAsync("q", "A1", key: "A");
        await rig.SendAsync("q", "A2", key: "A");
        var attempts = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "deadletter" && Interlocked.Increment(ref attempts) == 1)
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(
            call == 1 ? new DeadLetter("bad", new BadRequestError { Message = "bad" }) : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => rig.Log.With(431).Length == 1, "the session is given up");

        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(200))).IsFalse();
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromMilliseconds(500), () => recorder.Calls >= 3, "A1 is delivered again, then A2");

        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A1,A2");
        await Assert.That(rig.Log.With(417).Length).IsEqualTo(1);
        await Assert.That(queue.DeadCount).IsEqualTo(0);
    }

    [Test]
    public async Task Take_nothing_after_a_message_whose_handback_the_broker_did_not_confirm()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue(sessions: true);
        await rig.SendAsync("q", "A1", key: "A");
        await rig.SendAsync("q", "A2", key: "A");
        var abandons = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "abandon" && Interlocked.Increment(ref abandons) == 1)
                throw new ServiceBusException("the connection dropped", ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(call == 1 ? new Redeliver(null) : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => rig.Log.With(431).Length == 1, "the session is given up");

        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(200))).IsFalse();
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromMilliseconds(500), () => recorder.Calls >= 3, "A1 is delivered again, then A2");

        await Assert.That(string.Join(",", recorder.Ids)).IsEqualTo("A1,A1,A2");
        await Assert.That(rig.Log.With(416).Single().Property("Action")).IsEqualTo("abandon");
    }

    [Test]
    public async Task Keep_a_key_back_for_as_long_as_its_message_cannot_be_settled_and_go_on_once_it_can()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue(sessions: true);
        await rig.SendAsync("q", "A1", key: "A");
        await rig.SendAsync("q", "A2", key: "A");
        var broken = 1;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "complete" && Volatile.Read(ref broken) == 1)
                throw new ServiceBusException("the connection dropped", ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var recorder = new Recorder();
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        // The session is given up each time, and each time in a row waits longer (1, 2, 4 seconds) before it is taken again.
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromMilliseconds(500), () => recorder.Calls >= 4, "A1 is delivered again and again");

        await Assert.That(recorder.Ids.Distinct().ToArray()).IsEquivalentTo(["A1"]);
        await Assert.That(string.Join(",", recorder.Seen.Select(delivery => delivery.DeliveryAttempt))).StartsWith("1,2,3,4");
        await Assert.That(rig.Log.With(431).Length).IsGreaterThanOrEqualTo(3);

        Volatile.Write(ref broken, 0);
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromMilliseconds(500), () => recorder.Ids.Contains("A2"), "A2 follows once A1 can be completed");
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "both messages are completed in the end");

        await Assert.That(rig.Bus.Entries()).Contains("complete q A1");
        await Assert.That(rig.Bus.Entries()).Contains("complete q A2");
    }
}
