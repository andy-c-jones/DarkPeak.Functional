using Azure.Messaging.ServiceBus;
using DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// Reading and taking dead letters: paging, leases that settle once, locks that are renewed and then lapse, and the failures of the broker.
public sealed class ServiceBusDeadLettersShould
{
    [Test]
    public async Task Peek_page_by_page_until_it_has_what_was_asked_for_or_there_is_no_more()
    {
        await using var rig = Rig.Create();
        var queue = await WithDeadLettersAsync(rig, 7);
        rig.Bus.PeekPageLimit = 3;
        var peeks = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "peek-dlq")
                Interlocked.Increment(ref peeks);
        };

        var all = Peeked(await rig.Transport.PeekDeadLettersAsync("q", 100, CancellationToken.None));
        var some = Peeked(await rig.Transport.PeekDeadLettersAsync("q", 5, CancellationToken.None));

        await Assert.That(string.Join(",", all.Select(message => message.Delivery.MessageId))).IsEqualTo("d-1,d-2,d-3,d-4,d-5,d-6,d-7");
        await Assert.That(string.Join(",", some.Select(message => message.Delivery.MessageId))).IsEqualTo("d-1,d-2,d-3,d-4,d-5");

        // Seven with pages of three: 3, 3, 1 and an empty page. Five asked for: 3 and 2. Peeking neither locks nor removes anything.
        await Assert.That(Volatile.Read(ref peeks)).IsEqualTo(6);
        await Assert.That(queue.DeadCount).IsEqualTo(7);
    }

    [Test]
    public async Task Describe_a_dead_letter_with_its_reason_its_error_and_the_queue_it_came_from()
    {
        await using var rig = Rig.Create();
        await WithDeadLettersAsync(rig, 1);

        var dead = Peeked(await rig.Transport.PeekDeadLettersAsync("q", 10, CancellationToken.None)).Single();

        await Assert.That(dead.Reason).IsEqualTo("Permanent: ValidationError");
        await Assert.That(dead.ErrorType).IsEqualTo("ValidationError");
        await Assert.That(dead.ErrorMessage).IsEqualTo("the amount is negative");
        await Assert.That(dead.OriginalQueue).IsEqualTo("q");
        await Assert.That(dead.Delivery.MessageId).IsEqualTo("d-1");
    }

    [Test]
    public async Task Show_why_the_broker_dead_lettered_a_message_that_ran_out_of_deliveries()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(maxDelivery: 2);
        var recorder = new Recorder((_, _, _) => Task.FromResult<Disposition>(new Redeliver(null)));
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1");
        await Eventually.HoldsAsync(() => queue.DeadCount == 1, "the broker dead-letters the message after its last delivery");

        var dead = Peeked(await rig.Transport.PeekDeadLettersAsync("q", 10, CancellationToken.None)).Single();
        await Assert.That(dead.Reason).IsEqualTo("MaxDeliveryCountExceeded");
        await Assert.That(dead.Delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(dead.OriginalQueue).IsEqualTo("q");
        await Assert.That(recorder.Calls).IsEqualTo(2);
    }

    [Test]
    public async Task Take_dead_letters_under_a_lock_until_it_has_enough_or_the_queue_is_drained()
    {
        await using var rig = Rig.Create();
        await WithDeadLettersAsync(rig, 5);

        var first = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 3, CancellationToken.None));
        var second = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 10, CancellationToken.None));
        var third = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 10, CancellationToken.None));

        // The first lease holder keeps its three: the second call finds only what is left and gives up after the wait time.
        await Assert.That(string.Join(",", first.Select(lease => lease.Message.Delivery.MessageId))).IsEqualTo("d-1,d-2,d-3");
        await Assert.That(string.Join(",", second.Select(lease => lease.Message.Delivery.MessageId))).IsEqualTo("d-4,d-5");
        await Assert.That(third).IsEmpty();

        foreach (var lease in first.Concat(second))
            await lease.ReleaseAsync(CancellationToken.None);
    }

    [Test]
    public async Task Remove_a_lease_for_good_give_a_released_one_back_and_settle_each_only_once()
    {
        await using var rig = Rig.Create();
        var queue = await WithDeadLettersAsync(rig, 2);
        var leases = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 2, CancellationToken.None));

        var removed = await leases[0].RemoveAsync(CancellationToken.None);
        var released = await leases[1].ReleaseAsync(CancellationToken.None);
        var removedAgain = await leases[0].RemoveAsync(CancellationToken.None);
        var removedAfterRelease = await leases[1].RemoveAsync(CancellationToken.None);

        await Assert.That(removed is Success<Unit, Error>).IsTrue();
        await Assert.That(released is Success<Unit, Error>).IsTrue();
        await AssertConflictAsync(removedAgain, "LEASE_SETTLED");
        await AssertConflictAsync(removedAfterRelease, "LEASE_SETTLED");
        await Assert.That(queue.DeadLetters().Select(dead => dead.Id).ToArray()).IsEquivalentTo(["d-2"]);
        await Assert.That(rig.Bus.Entries()).Contains("complete q d-1");
        await Assert.That(rig.Bus.Entries()).Contains("abandon q d-2");

        // The released one can be taken again.
        var again = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 5, CancellationToken.None));
        await Assert.That(again.Select(lease => lease.Message.Delivery.MessageId).ToArray()).IsEquivalentTo(["d-2"]);
    }

    [Test]
    public async Task Keep_a_lease_locked_by_renewing_it_until_the_limit_and_report_it_expired_after_that()
    {
        await using var rig = Rig.Create(fakeClock: true, options => options with { MaxLockRenewalDuration = TimeSpan.FromSeconds(50) });
        var queue = await WithDeadLettersAsync(rig, 1);
        var lease = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 1, CancellationToken.None)).Single();

        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => rig.Log.With(423).Length == 1, "the lease lapses after the limit");

        await Assert.That(rig.Bus.Entries().Count(entry => entry == "renew q d-1")).IsGreaterThanOrEqualTo(2);
        await Assert.That(rig.Log.With(413).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(411)).IsEmpty();
        await AssertConflictAsync(await lease.RemoveAsync(CancellationToken.None), "LEASE_EXPIRED");
        await Assert.That(queue.DeadCount).IsEqualTo(1);

        // The dead letter is back in the queue, ready to be taken again.
        var again = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 1, CancellationToken.None)).Single();
        await Assert.That(again.Message.Delivery.MessageId).IsEqualTo("d-1");
        await again.ReleaseAsync(CancellationToken.None);
    }

    [Test]
    public async Task Report_a_lease_expired_when_renewing_finds_its_lock_gone()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = await WithDeadLettersAsync(rig, 1);
        var lease = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 1, CancellationToken.None)).Single();

        queue.RevokeLock("d-1");
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => rig.Log.With(423).Length == 1, "the renewal finds the lock gone");

        await AssertConflictAsync(await lease.ReleaseAsync(CancellationToken.None), "LEASE_EXPIRED");
        await Assert.That(rig.Log.With(423).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Report_a_lease_expired_when_settling_finds_its_lock_gone()
    {
        await using var rig = Rig.Create();
        var queue = await WithDeadLettersAsync(rig, 1);
        var lease = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 1, CancellationToken.None)).Single();

        queue.RevokeLock("d-1");
        var removed = await lease.RemoveAsync(CancellationToken.None);

        await AssertConflictAsync(removed, "LEASE_EXPIRED");
        await Assert.That(rig.Log.With(423).Length).IsEqualTo(1);
        await Assert.That(queue.DeadCount).IsEqualTo(1);
    }

    [Test]
    public async Task Let_a_lease_be_settled_again_after_a_failure_that_says_nothing_about_the_lock()
    {
        await using var rig = Rig.Create();
        var queue = await WithDeadLettersAsync(rig, 1);
        var lease = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 1, CancellationToken.None)).Single();
        var failing = 1;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "complete" && Interlocked.Exchange(ref failing, 0) == 1)
                throw new ServiceBusException("the connection dropped", ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var first = await lease.RemoveAsync(CancellationToken.None);
        var second = await lease.RemoveAsync(CancellationToken.None);

        await Assert.That(((Failure<Unit, Error>)first).Error).IsTypeOf<ExternalServiceError>();
        await Assert.That(second is Success<Unit, Error>).IsTrue();
        await Assert.That(queue.DeadCount).IsEqualTo(0);
    }

    [Test]
    public async Task Hand_back_what_it_took_when_a_later_receive_fails()
    {
        await using var rig = Rig.Create();
        var queue = await WithDeadLettersAsync(rig, 3);
        var calls = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "receive-dlq" && Interlocked.Increment(ref calls) == 2)
                throw new ServiceBusException("the connection dropped", ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var result = await rig.Transport.ReceiveDeadLettersAsync("q", 10, CancellationToken.None);

        await Assert.That(((Failure<IReadOnlyList<IDeadLetterLease>, Error>)result).Error).IsTypeOf<ExternalServiceError>();
        await Assert.That(rig.Bus.Entries().Count(entry => entry.StartsWith("abandon q d-"))).IsEqualTo(3);
        await Assert.That(queue.DeadCount).IsEqualTo(3);

        rig.Bus.Fault = null;
        var again = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 3, CancellationToken.None));
        await Assert.That(again.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Say_so_when_the_queue_does_not_exist()
    {
        await using var rig = Rig.Create();

        var peeked = await rig.Transport.PeekDeadLettersAsync("nowhere", 5, CancellationToken.None);
        var taken = await rig.Transport.ReceiveDeadLettersAsync("nowhere", 5, CancellationToken.None);

        var peekError = ((Failure<IReadOnlyList<DeadLetteredMessage>, Error>)peeked).Error;
        var takeError = ((Failure<IReadOnlyList<IDeadLetterLease>, Error>)taken).Error;
        await Assert.That(peekError).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(peekError.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(takeError).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(takeError.Code).IsEqualTo("ENTITY_NOT_FOUND");
    }

    [Test]
    public async Task Return_nothing_for_zero_and_refuse_a_negative_count_or_a_blank_queue()
    {
        await using var rig = Rig.Create();
        var touched = 0;
        rig.Bus.Fault = (_, _) => Interlocked.Increment(ref touched);

        var none = Peeked(await rig.Transport.PeekDeadLettersAsync("q", 0, CancellationToken.None));
        var noLeases = Taken(await rig.Transport.ReceiveDeadLettersAsync("q", 0, CancellationToken.None));

        await Assert.That(none).IsEmpty();
        await Assert.That(noLeases).IsEmpty();
        await Assert.That(Volatile.Read(ref touched)).IsEqualTo(0);
        await Assert.That(await Capture.ThrownAsync(() => rig.Transport.PeekDeadLettersAsync("q", -1, CancellationToken.None)) is ArgumentOutOfRangeException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => rig.Transport.ReceiveDeadLettersAsync("q", -1, CancellationToken.None)) is ArgumentOutOfRangeException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => rig.Transport.PeekDeadLettersAsync(" ", 1, CancellationToken.None)) is ArgumentException).IsTrue();
    }

    private static async Task<FakeQueue> WithDeadLettersAsync(Rig rig, int count)
    {
        var queue = rig.AddQueue();
        var recorder = new Recorder((_, _, _) => Task.FromResult<Disposition>(
            new DeadLetter("Permanent: ValidationError", new ValidationError { Message = "the amount is negative" })));
        var consumer = await rig.StartAsync("q", recorder.Processor);
        for (var i = 1; i <= count; i++)
            await rig.SendAsync("q", $"d-{i}");

        await Eventually.HoldsAsync(() => queue.DeadCount == count, "every message is dead-lettered");
        await consumer.StopAsync(CancellationToken.None);
        return queue;
    }

    private static IReadOnlyList<DeadLetteredMessage> Peeked(Result<IReadOnlyList<DeadLetteredMessage>, Error> result) =>
        ((Success<IReadOnlyList<DeadLetteredMessage>, Error>)result).Value;

    private static IReadOnlyList<IDeadLetterLease> Taken(Result<IReadOnlyList<IDeadLetterLease>, Error> result) =>
        ((Success<IReadOnlyList<IDeadLetterLease>, Error>)result).Value;

    private static async Task AssertConflictAsync(Result<Unit, Error> result, string code)
    {
        var error = ((Failure<Unit, Error>)result).Error;
        await Assert.That(error).IsTypeOf<ConflictError>();
        await Assert.That(error.Code).IsEqualTo(code);
    }
}
