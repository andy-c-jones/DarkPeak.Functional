using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// What the contract cannot see: the order in which the transport settles, what it does when the broker refuses a settlement, and what it
// logs. Everything runs against the fake broker; the fake clock makes the delays and the lock timers exact.
public sealed class ServiceBusSettlementShould
{
    [Test]
    public async Task Complete_an_acknowledged_message()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var recorder = new Recorder();
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();

        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the acknowledged message is completed");
        await Assert.That(rig.Bus.Entries()).Contains("complete q m-1");
    }

    [Test]
    public async Task Abandon_for_an_immediate_redelivery_and_count_every_attempt()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(call < 3 ? new Redeliver(null) : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        for (var i = 0; i < 3; i++)
            await recorder.NextAsync();

        await Assert.That(string.Join(",", recorder.Seen.Select(delivery => delivery.DeliveryAttempt))).IsEqualTo("1,2,3");
        await Eventually.HoldsAsync(() => rig.Bus.Entries().Contains("complete q m-1"), "the third delivery is completed");
        await Assert.That(rig.Bus.Entries().Count(entry => entry == "abandon q m-1")).IsEqualTo(2);
        await Assert.That(rig.Bus.Entries().Any(entry => entry.StartsWith("schedule"))).IsFalse();
    }

    [Test]
    public async Task Schedule_the_retry_before_it_completes_the_original()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();
        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(call == 1 ? new Redeliver(TimeSpan.FromMinutes(5)) : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => queue.LiveCount == 1 && rig.Bus.Entries().Contains("complete q m-1"), "the original is completed after the copy is scheduled");

        var journal = rig.Bus.Entries();
        await Assert.That(Array.IndexOf(journal, "schedule q m-1:2")).IsGreaterThanOrEqualTo(0);
        await Assert.That(Array.IndexOf(journal, "schedule q m-1:2")).IsLessThan(Array.IndexOf(journal, "complete q m-1"));

        // The copy is invisible until it is due.
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(150))).IsFalse();
        rig.Clock.Advance(TimeSpan.FromMinutes(5));

        var second = await recorder.NextAsync();
        await Assert.That(second.MessageId).IsEqualTo("m-1");
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the copy is completed");
    }

    [Test]
    public async Task Give_the_copy_an_id_of_its_own_so_duplicate_detection_cannot_swallow_it()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue(dedupe: true);
        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(call == 1 ? new Redeliver(TimeSpan.FromSeconds(30)) : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => rig.Bus.Entries().Contains("complete q m-1"), "the original is completed");
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        var second = await recorder.NextAsync();

        await Assert.That(second.MessageId).IsEqualTo("m-1");
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Assert.That(rig.Bus.Entries().Any(entry => entry.StartsWith("dedupe"))).IsFalse();

        // An outbox that publishes the same message again is still absorbed: a normal publish keeps the logical id.
        await rig.SendAsync("q", "m-1");
        await Assert.That(rig.Bus.Entries()).Contains("dedupe q m-1");
    }

    [Test]
    public async Task Keep_the_original_locked_when_the_retry_cannot_be_scheduled()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "schedule")
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(call == 1 ? new Redeliver(TimeSpan.FromMinutes(1)) : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => rig.Log.With(415).Length == 1, "the failed schedule is logged");

        await Assert.That(rig.Bus.Entries().Any(entry => entry.StartsWith("complete"))).IsFalse();
        await Assert.That(queue.Live().Single().Locked).IsTrue();

        // Nothing was lost: the lock lapses, the broker returns the message with its delivery count, and the next delivery is attempt 2.
        rig.Bus.Fault = null;
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => recorder.Calls == 2, "the original comes back after its lock lapsed");
        var second = recorder.Seen[1];
        await Assert.That(second.MessageId).IsEqualTo("m-1");
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the second delivery is completed");
    }

    [Test]
    public async Task Dead_letter_with_the_reason_the_error_type_and_the_queue_it_came_from()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var recorder = new Recorder((_, _, _) => Task.FromResult<Disposition>(new DeadLetter("unreadable", new ValidationError { Message = "field x is missing" })));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await Eventually.HoldsAsync(() => queue.DeadCount == 1, "the message is dead-lettered");

        var peeked = await rig.Transport.PeekDeadLettersAsync("q", 10, CancellationToken.None);
        var dead = ((Success<IReadOnlyList<DeadLetteredMessage>, Error>)peeked).Value.Single();
        await Assert.That(dead.Delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(dead.Reason).IsEqualTo("unreadable");
        await Assert.That(dead.ErrorType).IsEqualTo(nameof(ValidationError));
        await Assert.That(dead.ErrorMessage).IsEqualTo("field x is missing");
        await Assert.That(dead.OriginalQueue).IsEqualTo("q");
        await Assert.That(dead.DeadLetteredAt).IsNotNull();
        await Assert.That(queue.LiveCount).IsEqualTo(0);
    }

    [Test]
    public async Task Dead_letter_the_cause_of_a_wrapped_error_and_never_the_text_of_an_unexpected_exception()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var unexpected = new InternalError { Message = "NullReferenceException at Orders.Handle, card 4111-1111-1111-1111", Code = "BOOM" };
        var recorder = new Recorder((delivery, _, _) => Task.FromResult<Disposition>(delivery.MessageId == "wrapped"
            ? new DeadLetter("Permanent: ValidationError", new ValidationError { Message = "the amount is negative" }.AsTransient(TimeSpan.FromSeconds(5)).AsPermanent())
            : new DeadLetter("Failed", unexpected.AsTransient())));
        await rig.StartAsync("q", recorder.Processor, concurrency: 2);

        await rig.SendAsync("q", "wrapped");
        await rig.SendAsync("q", "unexpected");
        await Eventually.HoldsAsync(() => queue.DeadCount == 2, "both messages are dead-lettered");

        var peeked = await rig.Transport.PeekDeadLettersAsync("q", 10, CancellationToken.None);
        var dead = ((Success<IReadOnlyList<DeadLetteredMessage>, Error>)peeked).Value;
        var wrapped = dead.Single(letter => letter.Delivery.MessageId == "wrapped");
        var hidden = dead.Single(letter => letter.Delivery.MessageId == "unexpected");
        await Assert.That(wrapped.ErrorType).IsEqualTo(nameof(ValidationError));
        await Assert.That(wrapped.ErrorMessage).IsEqualTo("the amount is negative");
        await Assert.That(hidden.ErrorType).IsEqualTo(nameof(InternalError));
        await Assert.That(hidden.ErrorMessage).IsEqualTo(unexpected.ForTheWire().Message);
        await Assert.That(queue.DeadLetters().Single(letter => letter.Id == "unexpected").Description).IsEqualTo(unexpected.ForTheWire().Message);
        await Assert.That(string.Join(" ", queue.DeadLetters().Select(letter => $"{letter.Reason} {letter.Description}"))).DoesNotContain("4111");
    }

    [Test]
    public async Task Cut_a_long_reason_and_error_and_name_an_empty_reason()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var recorder = new Recorder((delivery, _, _) => Task.FromResult<Disposition>(delivery.MessageId == "long"
            ? new DeadLetter(new string('r', 2000), new BadRequestError { Message = new string('e', 500) })
            : new DeadLetter(string.Empty, new BadRequestError { Message = string.Empty })));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "long");
        await rig.SendAsync("q", "empty");
        await Eventually.HoldsAsync(() => queue.DeadCount == 2, "both messages are dead-lettered");

        var dead = queue.DeadLetters();
        await Assert.That(dead.Single(letter => letter.Id == "long").Reason!.Length).IsEqualTo(ServiceBusProperties.MaxReasonLength);
        await Assert.That(dead.Single(letter => letter.Id == "long").Description!.Length).IsEqualTo(ServiceBusProperties.MaxErrorMessageLength);
        await Assert.That(dead.Single(letter => letter.Id == "empty").Reason).IsEqualTo("Unknown");
        await Assert.That(dead.Single(letter => letter.Id == "empty").Description).IsNull();
    }

    [Test]
    public async Task Hand_the_message_back_when_the_processor_throws_and_log_only_the_exception_type()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var recorder = new Recorder((_, call, _) => call == 1
            ? throw new InvalidOperationException("secret payload 4111-1111-1111-1111")
            : Task.FromResult<Disposition>(new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        var second = await recorder.NextAsync();

        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the second delivery is completed");
        var threw = rig.Log.With(418).Single();
        await Assert.That(threw.Property("ExceptionType")).IsEqualTo(nameof(InvalidOperationException));
        await Assert.That(threw.Message).DoesNotContain("secret");
        await Assert.That(threw.Exception).IsNull();
    }

    [Test]
    public async Task Keep_consuming_when_the_broker_refuses_a_settlement()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();
        var refused = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "complete" && Interlocked.Increment(ref refused) == 1)
                throw new ServiceBusException("the lock supplied is invalid", ServiceBusFailureReason.MessageLockLost);
        };

        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await rig.SendAsync("q", "m-2");
        await recorder.NextAsync();
        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => rig.Log.With(416).Length == 1, "the refused settlement is logged");

        var failure = rig.Log.With(416).Single();
        await Assert.That(failure.Property("Action")).IsEqualTo("complete");
        await Assert.That(failure.Property("Reason")).IsEqualTo("MessageLockLost");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);

        // The refused message stays locked until the lock lapses; then the broker delivers it again, and this time it is completed.
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => recorder.Calls == 3, "the refused message is delivered again");
        await Assert.That(recorder.Seen[2].MessageId).IsEqualTo("m-1");
        await Assert.That(recorder.Seen[2].DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "every message is completed in the end");
    }

    [Test]
    public async Task Leave_a_message_it_could_not_dead_letter_to_the_broker()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "deadletter")
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        var recorder = new Recorder((_, call, _) => Task.FromResult<Disposition>(call == 1
            ? new DeadLetter("bad", new BadRequestError { Message = "bad" })
            : new Acknowledge()));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => rig.Log.With(417).Length == 1, "the failed dead-lettering is logged");

        await Assert.That(queue.DeadCount).IsEqualTo(0);
        await Assert.That(queue.LiveCount).IsEqualTo(1);
        rig.Bus.Fault = null;
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => recorder.Calls == 2, "the message comes back after its lock lapsed");
    }

    [Test]
    public async Task Renew_the_lock_for_as_long_as_the_processor_runs()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue(lockDuration: TimeSpan.FromSeconds(30));
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await finish.Task;
            return new Acknowledge();
        });
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();

        // Well past the 30 seconds the broker gave the lock: only renewals can have kept it.
        await Eventually.AdvanceUntilAsync(
            rig.Clock, TimeSpan.FromSeconds(5), () => rig.Bus.Entries().Count(entry => entry == "renew q m-1") >= 3, "the lock is renewed three times");
        finish.SetResult();

        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the message is completed under its renewed lock");
        await Assert.That(rig.Log.With(416)).IsEmpty();
        await Assert.That(rig.Log.With(411)).IsEmpty();
        await Assert.That(recorder.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Cancel_the_delivery_and_skip_the_settlement_when_the_lock_is_lost()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();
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
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        queue.RevokeLock("m-1");

        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => Volatile.Read(ref cancelled) == 1, "the delivery is cancelled once the renewal finds the lock gone");
        await Eventually.HoldsAsync(() => rig.Log.With(420).Length == 1, "the settlement is skipped");

        // The broker already returned the message: the second delivery is the one that completes it.
        var second = await recorder.NextAsync();
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the redelivery is completed");
        await Assert.That(rig.Log.With(411).Length).IsEqualTo(1);
        await Assert.That(rig.Bus.Entries().Count(entry => entry == "complete q m-1")).IsEqualTo(1);
        await Assert.That(rig.Bus.Entries().Count(entry => entry == "abandon q m-1")).IsEqualTo(0);
    }

    [Test]
    public async Task Stop_renewing_at_the_limit_and_cancel_the_delivery_when_the_lock_lapses()
    {
        await using var rig = Rig.Create(fakeClock: true, options => options with { MaxLockRenewalDuration = TimeSpan.FromSeconds(50) });
        var queue = rig.AddQueue(lockDuration: TimeSpan.FromSeconds(30));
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
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => Volatile.Read(ref cancelled) == 1, "the delivery is cancelled at the limit");

        await Assert.That(rig.Bus.Entries().Count(entry => entry == "renew q m-1")).IsEqualTo(2);
        await Assert.That(rig.Log.With(413).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(411).Length).IsEqualTo(1);

        // The lock lapses, the broker returns the message and the second delivery completes it.
        var second = await recorder.NextAsync();
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the redelivery is completed");
    }

    [Test]
    public async Task Complete_a_message_whose_lock_was_renewed_after_a_failed_renewal()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue(lockDuration: TimeSpan.FromSeconds(30));
        var failures = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "renew" && Interlocked.Increment(ref failures) == 1)
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, _, _) =>
        {
            await finish.Task;
            return new Acknowledge();
        });
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(1), () => rig.Bus.Entries().Contains("renew q m-1"), "a later renewal succeeds");
        finish.SetResult();

        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the message is completed");
        await Assert.That(rig.Log.With(412).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(412).Single().Property("Reason")).IsEqualTo("ServiceBusy");
        await Assert.That(rig.Log.With(411)).IsEmpty();
    }
}
