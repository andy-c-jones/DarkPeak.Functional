using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// Pause, resume and stop, what a consumer reports about itself, and what it does when the service fails. Everything runs against the fake broker.
public sealed class ServiceBusConsumerLifecycleShould
{
    [Test]
    public async Task Stop_taking_messages_while_paused_and_take_them_again_when_resumed()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor, concurrency: 2);

        await consumer.PauseAsync(CancellationToken.None);
        await rig.SendAsync("q", "m-1");

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Paused);
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(500))).IsFalse();

        await consumer.ResumeAsync(CancellationToken.None);
        var delivery = await recorder.NextAsync();

        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        await Assert.That(rig.Log.With(403).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(404).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Let_a_delivery_that_is_running_finish_when_the_consumer_is_paused()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await release.Task;
            return new Acknowledge();
        });
        var consumer = await rig.StartAsync("q", recorder.Processor);
        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();

        await consumer.PauseAsync(CancellationToken.None);
        release.SetResult();

        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the delivery that was running is completed");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Paused);
    }

    [Test]
    public async Task Hand_back_a_message_that_arrives_as_the_consumer_pauses()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor);
        var armed = 1;
        rig.Bus.AfterReceive = _ =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
                consumer.PauseAsync(CancellationToken.None).GetAwaiter().GetResult();
        };

        await rig.SendAsync("q", "m-1");
        await Eventually.HoldsAsync(
            () => rig.Bus.Entries().Contains("abandon q m-1") && rig.Log.With(426).Length == 1, "the message that arrived while pausing is handed back");

        await Assert.That(recorder.Calls).IsEqualTo(0);
        await Assert.That(queue.LiveCount).IsEqualTo(1);

        await consumer.ResumeAsync(CancellationToken.None);
        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(2);
    }

    [Test]
    public async Task Return_from_a_stop_only_once_the_deliveries_in_flight_are_settled()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await release.Task;
            return new Acknowledge();
        });
        var consumer = await rig.StartAsync("q", recorder.Processor);
        await rig.SendAsync("q", "m-1");
        await rig.SendAsync("q", "m-2");
        await recorder.NextAsync();

        var stopping = consumer.StopAsync(CancellationToken.None);
        await Task.Delay(300);
        await Assert.That(stopping.IsCompleted).IsFalse();

        release.SetResult();
        await stopping;

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(rig.Bus.Entries()).Contains("complete q m-1");
        await Assert.That(recorder.Calls).IsEqualTo(1);
        await Assert.That(queue.Live().Select(message => message.Id).ToArray()).IsEquivalentTo(["m-2"]);
        await Assert.That(rig.Log.With(402).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Cancel_the_deliveries_and_hand_their_messages_back_when_the_stop_is_cancelled()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, token) =>
        {
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return new Acknowledge();
        });
        var consumer = await rig.StartAsync("q", recorder.Processor);
        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();

        using var giveUp = new CancellationTokenSource();
        var stopping = Capture.ThrownAsync(() => consumer.StopAsync(giveUp.Token));
        await giveUp.CancelAsync();
        var thrown = await stopping;

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Eventually.HoldsAsync(() => consumer.Status.State == ConsumerState.Stopped, "the consumer is stopped once the delivery has ended");
        await Assert.That(thrown is OperationCanceledException).IsTrue();
        await Assert.That(rig.Bus.Entries()).Contains("abandon q m-1");
        await Assert.That(queue.LiveCount).IsEqualTo(1);
        await Assert.That(rig.Log.With(425)).IsEmpty();
    }

    [Test]
    public async Task Stop_anyway_when_a_delivery_ignores_its_cancellation_for_longer_than_the_grace_period()
    {
        await using var rig = Rig.Create(configure: options => options with { ShutdownGracePeriod = TimeSpan.FromMilliseconds(250) });
        rig.AddQueue();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await stuck.Task;
            return new Acknowledge();
        });
        var consumer = await rig.StartAsync("q", recorder.Processor);
        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();

        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var thrown = await Capture.ThrownAsync(() => consumer.StopAsync(giveUp.Token));

        await Assert.That(thrown is OperationCanceledException).IsTrue();
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(rig.Log.With(425).Length).IsEqualTo(1);
        stuck.SetResult();
    }

    [Test]
    public async Task Stop_a_consumer_that_is_paused()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        var consumer = await rig.StartAsync("q", new Recorder().Processor);

        await consumer.PauseAsync(CancellationToken.None);
        await consumer.StopAsync(CancellationToken.None);

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await consumer.ResumeAsync(CancellationToken.None);
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
    }

    [Test]
    public async Task Fault_for_a_failure_only_a_person_can_fix_and_run_again_once_resumed()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        var broken = 1;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "receive" && Volatile.Read(ref broken) == 1)
                throw new ServiceBusException("the entity is gone", ServiceBusFailureReason.MessagingEntityNotFound);
        };

        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor);
        await Eventually.HoldsAsync(() => consumer.Status.State == ConsumerState.Faulted && rig.Log.With(407).Length == 1, "the consumer faults and says so");

        var error = consumer.Status.LastError as MessagingConfigurationError;
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(rig.Log.With(405)).IsEmpty();

        Volatile.Write(ref broken, 0);
        await consumer.ResumeAsync(CancellationToken.None);
        await rig.SendAsync("q", "m-1");
        var delivery = await recorder.NextAsync();

        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Back_off_while_the_service_fails_and_report_recovering_until_a_receive_succeeds()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue();
        var failures = 2;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "receive" && Interlocked.Decrement(ref failures) >= 0)
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        await rig.SendAsync("q", "m-1");
        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor);

        await Eventually.HoldsAsync(() => consumer.Status.State == ConsumerState.Recovering, "the first failure is reported");
        await Assert.That(consumer.Status.LastError).IsTypeOf<ExternalServiceError>();
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(100))).IsFalse();

        // The first retry is due after a second, the second after two: the delay doubles with every failure in a row.
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(1), () => recorder.Calls == 1, "the consumer receives again once the service answers");

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        var delays = rig.Log.With(405).Select(entry => (TimeSpan)entry.Property("Delay")!).ToArray();
        await Assert.That(string.Join(",", delays.Select(delay => delay.TotalSeconds))).IsEqualTo("1,2");
        await Assert.That(rig.Log.With(406).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(407)).IsEmpty();
    }

    [Test]
    public async Task Go_on_receiving_after_a_failed_receive_while_a_slow_delivery_is_still_in_flight()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();
        var receives = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            // The receive that follows the first message fails once, while the first delivery is still being handled.
            if (operation == "receive" && Interlocked.Increment(ref receives) == 2)
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (delivery, _, _) =>
        {
            if (delivery.MessageId == "m-1")
                await slow.Task;

            return new Acknowledge();
        });
        var consumer = await rig.StartAsync("q", recorder.Processor, concurrency: 2);
        try
        {
            await rig.SendAsync("q", "m-1");
            await recorder.NextAsync();
            await Eventually.HoldsAsync(() => consumer.Status.State == ConsumerState.Recovering, "the failed receive is reported");

            await rig.SendAsync("q", "m-2");
            await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(1), () => recorder.Calls == 2, "m-2 is received while m-1 is still being handled");
            await Eventually.HoldsAsync(() => rig.Bus.Entries().Contains("complete q m-2"), "m-2 is completed");

            await Assert.That(slow.Task.IsCompleted).IsFalse();
            await Assert.That(rig.Bus.Entries()).DoesNotContain("complete q m-1");
            await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        }
        finally
        {
            // A failing assertion must not leave the handler blocked, or the rig could not shut the consumer down.
            slow.TrySetResult();
        }

        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "m-1 is completed once its handler returns");
    }

    [Test]
    public async Task Receive_on_as_soon_as_a_faulted_consumer_is_resumed_whatever_deliveries_are_still_in_flight()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();
        var receives = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "receive" && Interlocked.Increment(ref receives) == 2)
                throw new ServiceBusException("the entity is disabled", ServiceBusFailureReason.MessagingEntityDisabled);
        };

        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (delivery, _, _) =>
        {
            if (delivery.MessageId == "m-1")
                await slow.Task;

            return new Acknowledge();
        });
        var consumer = await rig.StartAsync("q", recorder.Processor, concurrency: 2);
        try
        {
            await rig.SendAsync("q", "m-1");
            await recorder.NextAsync();
            await Eventually.HoldsAsync(() => consumer.Status.State == ConsumerState.Faulted, "the failure faults the consumer while m-1 is being handled");

            await consumer.ResumeAsync(CancellationToken.None);
            await rig.SendAsync("q", "m-2");
            var next = await recorder.NextAsync();

            await Assert.That(next.MessageId).IsEqualTo("m-2");
            await Assert.That(slow.Task.IsCompleted).IsFalse();
            await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        }
        finally
        {
            // The delivery that was in flight when the consumer faulted still settles through its own receiver.
            slow.TrySetResult();
        }

        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "both messages are completed");
    }

    [Test]
    public async Task Stop_its_consumers_and_close_its_senders_and_client_when_the_transport_is_disposed()
    {
        var rig = Rig.Create();
        rig.AddQueue("a");
        rig.AddQueue("b");
        var first = await rig.StartAsync("a", new Recorder().Processor, name: "first");
        var second = await rig.StartAsync("b", new Recorder().Processor, name: "second");
        await rig.SendAsync("a", "m-1");

        await rig.DisposeAsync();
        await rig.DisposeAsync();

        await Assert.That(first.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(second.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(rig.Bus.SendersClosed).IsEqualTo(1);
        await Assert.That(rig.Bus.ClientsDisposed).IsEqualTo(1);
        await Assert.That(await Capture.ThrownAsync(() => rig.SendAsync("a", "m-2")) is ObjectDisposedException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => rig.StartAsync("a", new Recorder().Processor)) is ObjectDisposedException).IsTrue();
    }

    [Test]
    [Arguments(false, "peek")]
    [Arguments(true, "accept-session")]
    public async Task Refuse_a_consumer_whose_start_was_still_checking_the_queue_when_the_transport_was_disposed(bool ordered, string probe)
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: ordered);
        var hold = rig.HoldFirst(probe);
        var endpoint = new ConsumeEndpoint { Queue = "q", Name = "late", MaxConcurrency = 1, Ordered = ordered };
        var starting = Task.Run(() => rig.Transport.StartConsumingAsync(endpoint, new Recorder().Processor, CancellationToken.None));

        try
        {
            await Eventually.HoldsAsync(() => hold.Reached, "the start is checking the queue");
            await rig.DisposeAsync();
        }
        finally
        {
            hold.Release();
        }

        var thrown = await Capture.ThrownAsync(() => starting);

        await Assert.That(thrown is ObjectDisposedException).IsTrue();
        await Assert.That(rig.Log.With(401)).IsEmpty();
    }

    [Test]
    public async Task Not_dispose_a_client_it_does_not_own()
    {
        var bus = new Fakes.FakeServiceBus();
        bus.AddQueue("q");
        var transport = new ServiceBusTransport(bus.CreateClient(), ownsClient: false);

        await transport.DisposeAsync();

        await Assert.That(bus.ClientsDisposed).IsEqualTo(0);
    }
}
