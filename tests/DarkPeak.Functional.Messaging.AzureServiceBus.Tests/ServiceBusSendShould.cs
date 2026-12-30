using Azure.Messaging.ServiceBus;
using DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// Sending: what reaches the broker for one message and for a batch, how batches are cut, and what a failure looks like to the caller.
public sealed class ServiceBusSendShould
{
    [Test]
    public async Task Send_a_message_with_its_logical_id_as_the_brokers_id_and_let_duplicate_detection_absorb_a_re_send()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(dedupe: true);

        await rig.SendAsync("q", "m-1");
        await rig.SendAsync("q", "m-1");
        await rig.SendAsync("q", "m-2");

        await Assert.That(queue.Live().Select(message => message.Id).ToArray()).IsEquivalentTo(["m-1", "m-2"]);
        await Assert.That(rig.Bus.Entries()).Contains("dedupe q m-1");
    }

    [Test]
    public async Task Give_a_replay_an_id_of_its_own_so_that_duplicate_detection_cannot_swallow_it()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(dedupe: true);

        await rig.SendAsync("q", "m-1");
        await rig.SendAsync("q", "m-1", headers: new Dictionary<string, string> { [MessagingHeaders.ReplayCount] = "1" });

        await Assert.That(queue.Live().Select(message => message.Id).ToArray()).IsEquivalentTo(["m-1", "m-1:replay-1"]);
    }

    [Test]
    public async Task Schedule_a_message_with_a_delivery_delay_and_hold_it_back_until_it_is_due()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue();
        var recorder = new Recorder();
        await rig.StartAsync("q", recorder.Processor);

        await rig.SendAsync("q", "m-1", deliverAfter: TimeSpan.FromMinutes(10));

        await Assert.That(rig.Bus.Entries()).Contains("schedule q m-1");
        await Assert.That(await recorder.ArrivesAsync(TimeSpan.FromMilliseconds(200))).IsFalse();
        rig.Clock.Advance(TimeSpan.FromMinutes(10));
        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
    }

    [Test]
    public async Task Refuse_a_delivery_delay_on_a_message_with_an_ordering_key()
    {
        await using var rig = Rig.Create();
        rig.AddQueue(sessions: true);

        var sent = await rig.Transport.SendAsync(Messages.Outbound("q", "m-1", "A") with { DeliverAfter = TimeSpan.FromSeconds(5) }, CancellationToken.None);

        var error = ((Failure<Unit, Error>)sent).Error;
        await Assert.That(error).IsTypeOf<PublishError>();
        await Assert.That(error.Code).IsEqualTo(PublishError.DeliverAfterUnsupportedCode);
        await Assert.That(rig.Bus.Entries()).IsEmpty();
    }

    [Test]
    public async Task Report_a_failed_send_as_a_publish_error_and_never_throw_for_the_broker()
    {
        await using var rig = Rig.Create();
        rig.AddQueue("sessions", sessions: true);

        var missing = await rig.Transport.SendAsync(Messages.Outbound("nowhere", "m-1"), CancellationToken.None);
        var withoutSession = await rig.Transport.SendAsync(Messages.Outbound("sessions", "m-2"), CancellationToken.None);

        var missingError = (PublishError)((Failure<Unit, Error>)missing).Error;
        var rejected = (PublishError)((Failure<Unit, Error>)withoutSession).Error;
        await Assert.That(missingError.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(missingError.Destination).IsEqualTo("nowhere");
        await Assert.That(rejected.Code).IsEqualTo("BROKER_REJECTED");
        await Assert.That(rejected.Destination).IsEqualTo("sessions");
    }

    [Test]
    public async Task Throw_only_for_the_callers_cancellation()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var single = await Capture.ThrownAsync(() => rig.Transport.SendAsync(Messages.Outbound("q", "m-1"), cancelled.Token));
        var batch = await Capture.ThrownAsync(() => rig.Transport.SendBatchAsync([Messages.Outbound("q", "m-1")], cancelled.Token));

        await Assert.That(single is OperationCanceledException).IsTrue();
        await Assert.That(batch is OperationCanceledException).IsTrue();
        await Assert.That(rig.Bus.Entries()).IsEmpty();
    }

    [Test]
    public async Task Send_a_batch_as_native_batches_with_one_result_per_message_in_order()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var batches = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "create-batch")
                Interlocked.Increment(ref batches);
        };

        var results = await rig.Transport.SendBatchAsync([.. Enumerable.Range(1, 5).Select(i => Messages.Outbound("q", $"m-{i}"))], CancellationToken.None);

        await Assert.That(results.Count).IsEqualTo(5);
        await Assert.That(results.All(result => result is Success<Unit, Error>)).IsTrue();
        await Assert.That(Volatile.Read(ref batches)).IsEqualTo(1);
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("m-1,m-2,m-3,m-4,m-5");
    }

    [Test]
    public async Task Start_a_new_batch_when_one_is_full_and_fail_a_message_that_does_not_fit_in_an_empty_one()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        rig.Bus.MaxBatchBytes = 1200;
        var batches = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "send-batch")
                Interlocked.Increment(ref batches);
        };

        OutboundMessage Sized(string id, int bytes) => Messages.Outbound("q", id) with { Body = new byte[bytes] };

        // Each message costs its body plus a fixed 256, so two of 300 bytes fit a batch of 1200 and a third does not.
        var results = await rig.Transport.SendBatchAsync(
            [Sized("a", 300), Sized("b", 300), Sized("huge", 5000), Sized("c", 300), Sized("d", 300)], CancellationToken.None);

        await Assert.That(results.Select(result => result is Success<Unit, Error>).ToArray()).IsEquivalentTo([true, true, false, true, true], CollectionOrdering.Matching);
        var tooLarge = (PublishError)((Failure<Unit, Error>)results[2]).Error;
        await Assert.That(tooLarge.Code).IsEqualTo("MESSAGE_TOO_LARGE");
        await Assert.That(tooLarge.Destination).IsEqualTo("q");
        await Assert.That(Volatile.Read(ref batches)).IsEqualTo(2);
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("a,b,c,d");
    }

    [Test]
    public async Task Fail_every_member_of_a_batch_the_broker_refuses_and_none_of_the_others()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        rig.Bus.MaxBatchBytes = 1200;
        var refused = 1;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "send-batch" && Interlocked.Exchange(ref refused, 0) == 1)
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        OutboundMessage Sized(string id) => Messages.Outbound("q", id) with { Body = new byte[300] };

        var results = await rig.Transport.SendBatchAsync([Sized("a"), Sized("b"), Sized("c"), Sized("d")], CancellationToken.None);

        // Two fit in a batch: the first batch (a, b) is refused as a whole, the second (c, d) is accepted.
        await Assert.That(results.Select(result => result is Success<Unit, Error>).ToArray()).IsEquivalentTo([false, false, true, true], CollectionOrdering.Matching);
        await Assert.That(((PublishError)((Failure<Unit, Error>)results[0]).Error).Code).IsEqualTo("SERVER_BUSY");
        await Assert.That(((PublishError)((Failure<Unit, Error>)results[1]).Error).Code).IsEqualTo("SERVER_BUSY");
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("c,d");
    }

    [Test]
    public async Task Never_put_messages_of_different_ordering_keys_in_one_native_batch()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        rig.Bus.RefuseBatchesAcrossSessions = true;
        var batches = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "send-batch")
                Interlocked.Increment(ref batches);
        };

        var results = await rig.Transport.SendBatchAsync(
            [
                Messages.Outbound("q", "A1", "A"),
                Messages.Outbound("q", "B1", "B"),
                Messages.Outbound("q", "A2", "A"),
                Messages.Outbound("q", "C1", "C"),
                Messages.Outbound("q", "B2", "B"),
            ],
            CancellationToken.None);

        // A partitioned entity refuses a batch across sessions: one batch per key, so each key's messages stay together and in order.
        await Assert.That(results.All(result => result is Success<Unit, Error>)).IsTrue();
        await Assert.That(Volatile.Read(ref batches)).IsEqualTo(3);
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("A1,A2,B1,B2,C1");
    }

    [Test]
    public async Task Keep_the_messages_of_one_batch_for_different_destinations_apart_and_those_without_a_key_together()
    {
        await using var rig = Rig.Create();
        var first = rig.AddQueue("one");
        var second = rig.AddQueue("two");
        var batches = new List<string>();
        rig.Bus.Fault = (operation, queue) =>
        {
            if (operation == "send-batch")
            {
                lock (batches)
                    batches.Add(queue);
            }
        };

        var results = await rig.Transport.SendBatchAsync(
            [Messages.Outbound("one", "m-1"), Messages.Outbound("two", "m-2"), Messages.Outbound("one", "m-3"), Messages.Outbound("two", "m-4")],
            CancellationToken.None);

        await Assert.That(results.All(result => result is Success<Unit, Error>)).IsTrue();
        await Assert.That(string.Join(",", batches)).IsEqualTo("one,two");
        await Assert.That(string.Join(",", first.Live().Select(message => message.Id))).IsEqualTo("m-1,m-3");
        await Assert.That(string.Join(",", second.Live().Select(message => message.Id))).IsEqualTo("m-2,m-4");
    }

    [Test]
    [Arguments(Refusals.TooLarge, "MESSAGE_TOO_LARGE")]
    [Arguments(Refusals.NotAllowed, "BROKER_REJECTED")]
    [Arguments(Refusals.Invalid, "INVALID_REQUEST")]
    [Arguments(Refusals.Unsupported, "UNKNOWN")]
    [Arguments(Refusals.General, "BROKER_REJECTED")]
    public async Task Send_the_messages_of_a_refused_batch_one_at_a_time_so_that_only_the_message_the_broker_refuses_fails(string refusal, string code)
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        rig.Bus.Refuse = Poisoned(refusal);

        var results = await rig.Transport.SendBatchAsync([Messages.Outbound("q", "a"), Poison("b"), Messages.Outbound("q", "c")], CancellationToken.None);

        await Assert.That(results.Select(result => result is Success<Unit, Error>).ToArray()).IsEquivalentTo([true, false, true], CollectionOrdering.Matching);
        await Assert.That(((Failure<Unit, Error>)results[1]).Error.Code).IsEqualTo(code);
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("a,c");
        var logged = rig.Log.With(432).Single();
        await Assert.That(logged.Property("Count")).IsEqualTo(3);
        await Assert.That(logged.Property("Reason")).IsEqualTo(refusal);
    }

    [Test]
    [Arguments(ServiceBusFailureReason.ServiceTimeout, "TIMEOUT")]
    [Arguments(ServiceBusFailureReason.QuotaExceeded, "QUOTA_EXCEEDED")]
    public async Task Fail_the_whole_batch_and_send_nothing_again_when_the_refusal_says_nothing_about_its_messages(ServiceBusFailureReason reason, string code)
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "send-batch")
                throw new ServiceBusException("failed", reason);
        };

        var results = await rig.Transport.SendBatchAsync([Messages.Outbound("q", "a"), Messages.Outbound("q", "b"), Messages.Outbound("q", "c")], CancellationToken.None);

        await Assert.That(string.Join(",", results.Select(result => ((Failure<Unit, Error>)result).Error.Code))).IsEqualTo($"{code},{code},{code}");
        await Assert.That(queue.LiveCount).IsEqualTo(0);
        await Assert.That(rig.Log.With(432)).IsEmpty();
    }

    [Test]
    public async Task Fail_the_whole_batch_and_send_nothing_again_when_the_sdk_reports_a_broker_condition_it_does_not_know()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "send-batch")
                throw Refusals.UnknownCondition("failed");
        };

        var results = await rig.Transport.SendBatchAsync([Messages.Outbound("q", "a"), Messages.Outbound("q", "b"), Messages.Outbound("q", "c")], CancellationToken.None);

        // The batch may have been accepted before the failure showed, so sending its messages again could duplicate them.
        await Assert.That(string.Join(",", results.Select(result => ((Failure<Unit, Error>)result).Error.Code))).IsEqualTo("BROKER_ERROR,BROKER_ERROR,BROKER_ERROR");
        await Assert.That(queue.LiveCount).IsEqualTo(0);
        await Assert.That(rig.Log.With(432)).IsEmpty();
    }

    [Test]
    [Arguments(Refusals.TooLarge, "MESSAGE_TOO_LARGE")]
    [Arguments(Refusals.NotAllowed, "BROKER_REJECTED")]
    public async Task Stop_the_messages_of_an_ordering_key_at_the_first_failure_and_go_on_with_the_other_keys(string refusal, string code)
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        rig.Bus.Refuse = Poisoned(refusal);

        var results = await rig.Transport.SendBatchAsync(
            [
                Messages.Outbound("q", "A1", "A"),
                Poison("A2", "A"),
                Messages.Outbound("q", "A3", "A"),
                Messages.Outbound("q", "B1", "B"),
                Messages.Outbound("q", "B2", "B"),
            ],
            CancellationToken.None);

        // A2 is refused on its own and A3 must not overtake it, so A3 is not sent; key B does not care.
        await Assert.That(results.Select(result => result is Success<Unit, Error>).ToArray()).IsEquivalentTo([true, false, false, true, true], CollectionOrdering.Matching);
        await Assert.That(((Failure<Unit, Error>)results[1]).Error.Code).IsEqualTo(code);
        await Assert.That(((Failure<Unit, Error>)results[2]).Error.Code).IsEqualTo("ORDER_BLOCKED");
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("A1,B1,B2");
    }

    [Test]
    public async Task Not_send_the_next_batch_of_an_ordering_key_after_one_failed()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        rig.Bus.MaxBatchBytes = 1200;
        var refused = 1;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "send-batch" && Interlocked.Exchange(ref refused, 0) == 1)
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        OutboundMessage Sized(string id) => Messages.Outbound("q", id, "A") with { Body = new byte[300] };

        var results = await rig.Transport.SendBatchAsync([Sized("a"), Sized("b"), Sized("c"), Sized("d")], CancellationToken.None);

        // Two fit in a batch: the first batch (a, b) is refused, and c and d, newer messages of the same key, must not be sent past them.
        await Assert.That(string.Join(",", results.Select(result => ((Failure<Unit, Error>)result).Error.Code))).IsEqualTo("SERVER_BUSY,SERVER_BUSY,ORDER_BLOCKED,ORDER_BLOCKED");
        await Assert.That(queue.LiveCount).IsEqualTo(0);
    }

    [Test]
    public async Task Fail_a_destination_the_connection_does_not_reach_as_a_result_and_never_throw_for_it()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        rig.Bus.EntityPath = "q";

        var single = await rig.Transport.SendAsync(Messages.Outbound("other", "m-1"), CancellationToken.None);
        var results = await rig.Transport.SendBatchAsync(
            [Messages.Outbound("q", "m-2"), Messages.Outbound("other", "m-3"), Messages.Outbound("other", "m-4")], CancellationToken.None);

        await Assert.That(((Failure<Unit, Error>)single).Error.Code).IsEqualTo("INVALID_REQUEST");
        await Assert.That(results.Select(result => result is Success<Unit, Error>).ToArray()).IsEquivalentTo([true, false, false], CollectionOrdering.Matching);
        await Assert.That(((Failure<Unit, Error>)results[1]).Error.Code).IsEqualTo("INVALID_REQUEST");
        await Assert.That(((PublishError)((Failure<Unit, Error>)results[2]).Error).Destination).IsEqualTo("other");
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("m-2");
    }

    [Test]
    public async Task Fail_a_message_whose_headers_are_over_the_limit_alone_and_send_the_others_of_its_batch()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue();
        var huge = Messages.Outbound("q", "b") with { Headers = new Dictionary<string, string> { ["big"] = new string('x', 40_000) } };

        var results = await rig.Transport.SendBatchAsync([Messages.Outbound("q", "a"), huge, Messages.Outbound("q", "c")], CancellationToken.None);

        await Assert.That(results.Select(result => result is Success<Unit, Error>).ToArray()).IsEquivalentTo([true, false, true], CollectionOrdering.Matching);
        await Assert.That(((Failure<Unit, Error>)results[1]).Error.Code).IsEqualTo("HEADER_TOO_LARGE");
        await Assert.That(string.Join(",", queue.Live().Select(message => message.Id))).IsEqualTo("a,c");
        await Assert.That(rig.Log.With(432)).IsEmpty();
    }

    [Test]
    public async Task Schedule_the_delayed_messages_of_a_batch_one_by_one_and_report_what_cannot_be_sent_next_to_what_can()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue();

        var results = await rig.Transport.SendBatchAsync(
            [
                Messages.Outbound("q", "now"),
                Messages.Outbound("q", "later") with { DeliverAfter = TimeSpan.FromMinutes(1) },
                Messages.Outbound("q", string.Empty),
                Messages.Outbound("nowhere", "lost"),
            ],
            CancellationToken.None);

        await Assert.That(results.Select(result => result is Success<Unit, Error>).ToArray()).IsEquivalentTo([true, true, false, false], CollectionOrdering.Matching);
        await Assert.That(((Failure<Unit, Error>)results[2]).Error.Code).IsEqualTo("MESSAGE_ID_REQUIRED");
        await Assert.That(((Failure<Unit, Error>)results[3]).Error.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(rig.Bus.Entries()).Contains("send q now");
        await Assert.That(rig.Bus.Entries()).Contains("schedule q later");
        await Assert.That(queue.LiveCount).IsEqualTo(2);
    }

    // A message the transport refuses before it is sent (headers over the limit, no message id, a delay on an ordered message) is the first failure of its key
    // exactly like one the broker refuses: the newer messages of that key, on that destination, are not sent past it. Nothing else is held back.
    [Test]
    [Arguments("HEADER_TOO_LARGE")]
    [Arguments("HEADER_TOTAL_TOO_LARGE")]
    [Arguments("MESSAGE_ID_REQUIRED")]
    [Arguments("DELIVER_AFTER_UNSUPPORTED")]
    public async Task Stop_the_messages_of_an_ordering_key_at_one_that_is_refused_before_it_is_sent_and_go_on_with_everything_else(string code)
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        var other = rig.AddQueue("r", sessions: true);
        var plain = rig.AddQueue("u");

        var results = await rig.Transport.SendBatchAsync(
            [
                Messages.Outbound("q", "A1", "A"),
                Refused("q", "A2", "A", code),
                Messages.Outbound("q", "A3", "A"),
                Messages.Outbound("q", "B1", "B"),
                Messages.Outbound("r", "A4", "A"),
                Messages.Outbound("u", "U1"),
                Messages.Outbound("u", string.Empty),
                Messages.Outbound("u", "U3"),
                Messages.Outbound("q", "B2", "B"),
            ],
            CancellationToken.None);

        // Results keep the input order. A2 keeps its own error, A3 (same key, same queue) is blocked, and key B, key A on the other queue and the messages
        // without a key (one of them refused too, which holds nothing back) all go on.
        await Assert.That(Describe(results)).IsEqualTo($"ok,{code},ORDER_BLOCKED,ok,ok,ok,MESSAGE_ID_REQUIRED,ok,ok");
        await Assert.That(((PublishError)((Failure<Unit, Error>)results[1]).Error).Destination).IsEqualTo("q");
        await Assert.That(((PublishError)((Failure<Unit, Error>)results[2]).Error).Destination).IsEqualTo("q");
        await Assert.That(Ids(queue)).IsEqualTo("A1,B1,B2");
        await Assert.That(Ids(other)).IsEqualTo("A4");
        await Assert.That(Ids(plain)).IsEqualTo("U1,U3");
    }

    [Test]
    public async Task Send_nothing_of_an_ordering_key_whose_first_message_is_refused_before_it_is_sent_and_block_every_later_one_even_if_it_is_refused_too()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);

        var results = await rig.Transport.SendBatchAsync(
            [
                Refused("q", "A1", "A", "MESSAGE_ID_REQUIRED"),
                Messages.Outbound("q", "A2", "A"),
                Refused("q", "A3", "A", "HEADER_TOO_LARGE"),
                Messages.Outbound("q", "B1", "B"),
            ],
            CancellationToken.None);

        // The first failure of a key is reported as it is and everything after it is blocked, so a retry starts again at the oldest message.
        await Assert.That(Describe(results)).IsEqualTo("MESSAGE_ID_REQUIRED,ORDER_BLOCKED,ORDER_BLOCKED,ok");
        await Assert.That(Ids(queue)).IsEqualTo("B1");
    }

    [Test]
    public async Task Keep_the_messages_of_a_key_that_went_out_before_one_that_is_refused_before_it_is_sent_and_block_those_after_it()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        rig.Bus.MaxBatchBytes = 1200;

        OutboundMessage Sized(string id) => Messages.Outbound("q", id, "A") with { Body = new byte[300] };

        var results = await rig.Transport.SendBatchAsync(
            [Sized("a"), Sized("b"), Sized("c"), Sized("d"), Refused("q", "e", "A", "HEADER_TOO_LARGE"), Sized("f")],
            CancellationToken.None);

        // Two messages fit in a batch, so the valid prefix goes out in two batches; the refused one and everything after it does not.
        await Assert.That(Describe(results)).IsEqualTo("ok,ok,ok,ok,HEADER_TOO_LARGE,ORDER_BLOCKED");
        await Assert.That(Ids(queue)).IsEqualTo("a,b,c,d");
    }

    [Test]
    public async Task Report_a_message_that_is_refused_before_it_is_sent_with_its_own_reason_when_the_destination_of_its_key_cannot_be_reached()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        rig.Bus.EntityPath = "q";

        var results = await rig.Transport.SendBatchAsync(
            [
                Messages.Outbound("other", "A1", "A"),
                Refused("other", "A2", "A", "MESSAGE_ID_REQUIRED"),
                Messages.Outbound("other", "A3", "A"),
                Messages.Outbound("q", "B1", "B"),
            ],
            CancellationToken.None);

        // Nothing is sent to the unreachable queue; the refused message says why it is refused, and the others say why the queue failed.
        await Assert.That(Describe(results)).IsEqualTo("INVALID_REQUEST,MESSAGE_ID_REQUIRED,INVALID_REQUEST,ok");
        await Assert.That(Ids(queue)).IsEqualTo("B1");
    }

    private static string Describe(IReadOnlyList<Result<Unit, Error>> results) =>
        string.Join(",", results.Select(result => result is Failure<Unit, Error>(var error) ? error.Code : "ok"));

    private static string Ids(FakeQueue queue) => string.Join(",", queue.Live().Select(message => message.Id));

    // A message the transport itself refuses, for the given code.
    private static OutboundMessage Refused(string queue, string id, string key, string code) => code switch
    {
        "HEADER_TOO_LARGE" => Messages.Outbound(queue, id, key) with { Headers = new Dictionary<string, string> { ["big"] = new string('x', 40_000) } },
        "HEADER_TOTAL_TOO_LARGE" => Messages.Outbound(queue, id, key) with { Headers = Enumerable.Range(1, 3).ToDictionary(i => $"h-{i}", _ => new string('x', 30_000)) },
        "MESSAGE_ID_REQUIRED" => Messages.Outbound(queue, string.Empty, key),
        "DELIVER_AFTER_UNSUPPORTED" => Messages.Outbound(queue, id, key) with { DeliverAfter = TimeSpan.FromMinutes(1) },
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Not a refusal the transport makes before sending."),
    };

    // The service refuses a message with this header, as it refuses one with an invalid property, and a batch that holds it with it.
    private static OutboundMessage Poison(string id, string? key = null) =>
        Messages.Outbound("q", id, key) with { Headers = new Dictionary<string, string> { ["poison"] = "yes" } };

    private static Func<ServiceBusMessage, Exception?> Poisoned(string refusal) =>
        message => message.ApplicationProperties.ContainsKey("poison") ? Refusals.Create(refusal, "the service did not accept the message") : null;
}
