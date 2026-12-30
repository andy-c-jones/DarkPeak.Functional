using System.Globalization;
using Amazon.SQS.Model;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsOrderedConsumerShould
{
    private static async Task SendAllAsync(Rig rig, string queue, string key, params string[] ids)
    {
        foreach (var id in ids)
            await rig.SendAsync(queue, id, key);
    }

    private static string ReceiptOf(Rig rig, string queue, string id) =>
        rig.Broker.Messages(queue).Single(message => message.Body.Contains($"\"{id}\"", StringComparison.Ordinal)).Receipt!;

    private static async Task TakeBackAsync(Rig rig, string queue, string id) =>
        await rig.Broker.Client.ChangeMessageVisibilityAsync(
            new ChangeMessageVisibilityRequest { QueueUrl = rig.Broker.Url(queue), ReceiptHandle = ReceiptOf(rig, queue, id), VisibilityTimeout = 0 });

    private static int Waiting(Rig rig, string queue) => rig.Broker.Messages(queue).Count(static message => !message.InFlight);

    private static IReadOnlyList<string> Deleted(Rig rig) =>
        [.. rig.Broker.Requests<DeleteMessageBatchRequest>("DeleteMessageBatch").SelectMany(static request => request.Entries).Select(static entry => entry.ReceiptHandle)];

    [Test]
    public async Task Hand_the_messages_of_a_key_to_the_processor_one_at_a_time_in_publish_order()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), script.Processor);

        await script.Recorder.SeenAsync(1);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);

        script.Answer("a-1");
        await script.Recorder.SeenAsync(2);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2"], CollectionOrdering.Matching);

        script.Answer("a-2");
        await script.Recorder.SeenAsync(3);
        script.Answer("a-3");

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be deleted");
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Count("ChangeMessageVisibilityBatch")).IsEqualTo(0);
    }

    [Test]
    public async Task Run_the_messages_of_different_keys_side_by_side_and_each_key_in_its_own_order()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2");
        await SendAllAsync(rig, queue, "b", "b-1", "b-2");
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, concurrency: 2, ordered: true), script.Processor);

        await script.Recorder.SeenAsync(2);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids.Order()).IsEquivalentTo(["a-1", "b-1"], CollectionOrdering.Matching);

        script.Answer("b-1");
        await script.Recorder.SeenAsync(3);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids.Last()).IsEqualTo("b-2");
        await Assert.That(script.Recorder.Ids.Count).IsEqualTo(3);

        script.AnswerAll();
        await script.Recorder.SeenAsync(4);
        await Assert.That(script.Recorder.Ids.Last()).IsEqualTo("a-2");
    }

    [Test]
    public async Task Let_the_messages_of_a_key_run_together_up_to_its_window_in_publish_order()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, concurrency: 3, ordered: true, window: 2), script.Processor);

        await script.Recorder.SeenAsync(2);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2"], CollectionOrdering.Matching);

        script.Answer("a-2");
        await script.Recorder.SeenAsync(3);
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2", "a-3"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Keep_the_window_of_a_key_full_until_the_message_is_settled_and_not_only_until_the_processor_answered()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2");
        var delete = rig.Broker.Hold("DeleteMessageBatch");
        var recorder = new Recorder();
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);

        await recorder.SeenAsync(1);
        await Poll.UntilAsync(() => delete.Entered == 1, "the delete of a-1 to be in flight");
        await Poll.SettleAsync();

        await Assert.That(recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);

        delete.Release();
        await recorder.SeenAsync(2);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "both messages to be deleted");
    }

    [Test]
    public async Task Go_on_with_the_next_message_of_a_key_once_a_message_is_dead_lettered_and_deleted()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var recorder = new Recorder((delivery, _, _) => Task.FromResult<Disposition>(delivery.MessageId == "a-1" ? Rig.Poison() : new Acknowledge()));
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be settled");

        await Assert.That(recorder.Ids).IsEquivalentTo(["a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 1, 1], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Messages(Rig.DeadLettersOf(queue)).Count).IsEqualTo(1);
        await Assert.That(rig.Broker.Count("ChangeMessageVisibilityBatch")).IsEqualTo(0);
    }

    [Test]
    public async Task Hand_the_waiting_messages_of_a_key_back_with_the_one_that_is_redelivered_so_that_all_of_them_come_back_in_order()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var recorder = new Recorder((delivery, _, _) =>
            Task.FromResult<Disposition>(delivery.MessageId == "a-1" && delivery.DeliveryAttempt == 1 ? new Redeliver(null) : new Acknowledge()));

        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);

        await recorder.SeenAsync(4);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the four deliveries to be settled");

        await Assert.That(recorder.Ids).IsEquivalentTo(["a-1", "a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2, 2, 2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Hand_the_waiting_messages_back_when_it_stops_and_wait_only_for_the_one_that_is_processed()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var script = rig.Scripted();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue, ordered: true), script.Processor);
        await script.Recorder.SeenAsync(1);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).All(static message => message.InFlight), "all three messages to be received");

        var stopping = consumer.StopAsync(CancellationToken.None);
        await Poll.UntilAsync(() => Waiting(rig, queue) == 2, "the two waiting messages to be handed back");
        await Poll.SettleAsync();
        await Assert.That(stopping.IsCompleted).IsFalse();

        script.Answer("a-1");
        await stopping;

        var left = rig.Broker.Messages(queue);
        await Assert.That(left.Count).IsEqualTo(2);
        await Assert.That(left.All(static message => message.Visible && message.ReceiveCount == 1)).IsTrue();
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Not_let_the_next_message_of_a_key_overtake_a_message_whose_dead_letter_copy_was_not_confirmed()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        var deadLetterUrl = rig.Broker.Url(Rig.DeadLettersOf(queue));
        rig.Broker.Fail(
            "SendMessage",
            () => Rig.ServiceError("InternalError"),
            times: 3,
            when: request => request is SendMessageRequest { QueueUrl: var url } && url == deadLetterUrl);

        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var recorder = new Recorder((delivery, _, _) => Task.FromResult<Disposition>(delivery.MessageId == "a-1" ? Rig.Poison() : new Acknowledge()));
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);

        await Poll.UntilAsync(() => rig.Logged(707).Count == 1, "the failed copy to be logged");
        await Poll.UntilAsync(() => Waiting(rig, queue) == 2, "the waiting messages to be handed back");
        await Poll.SettleAsync();

        await Assert.That(recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Messages(queue).Count(static message => message.InFlight)).IsEqualTo(1);

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(1));
        await recorder.SeenAsync(4);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be settled");

        await Assert.That(recorder.Ids).IsEquivalentTo(["a-1", "a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Messages(Rig.DeadLettersOf(queue)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Not_let_the_next_message_of_a_key_overtake_a_message_whose_delete_was_not_confirmed()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        rig.Broker.Fail("DeleteMessageBatch", () => Rig.ServiceError("InternalError"), times: 2);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var recorder = new Recorder();
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);

        await Poll.UntilAsync(() => rig.Broker.Count("DeleteMessageBatch") == 2, "both delete attempts");
        await Poll.UntilAsync(() => Waiting(rig, queue) == 2, "the waiting messages to be handed back");
        await Poll.SettleAsync();

        await Assert.That(recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(1));
        await recorder.SeenAsync(4);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be settled");

        await Assert.That(recorder.Ids).IsEquivalentTo(["a-1", "a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2, 2, 2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Not_let_the_next_message_of_a_key_overtake_a_message_whose_receipt_expired_while_a_processor_that_ignores_cancellation_still_has_it()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var script = rig.Scripted(honourCancellation: false);
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), script.Processor);
        await script.Recorder.SeenAsync(1);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).All(static message => message.InFlight), "all three messages to be received");

        await TakeBackAsync(rig, queue, "a-1");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon a-1");
        await Poll.UntilAsync(
            () => rig.Broker.Messages(queue).All(static message => message.ReceiveCount == 2 && message.InFlight),
            "the three messages to be received again, with a-1 first");

        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);

        script.AnswerAll("a-1", "a-2", "a-3");
        await script.Recorder.SeenAsync(4);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be deleted");

        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(script.Recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2, 2, 2], CollectionOrdering.Matching);
        await Assert.That(rig.Logged(711).Single().Message).Contains("receipt expired");
    }

    [Test]
    public async Task Hand_the_messages_behind_a_waiting_message_back_when_that_message_is_lost_so_that_it_is_processed_first()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), script.Processor);
        await script.Recorder.SeenAsync(1);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).All(static message => message.InFlight), "all three messages to be received");

        await TakeBackAsync(rig, queue, "a-2");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => rig.Logged(711).Count == 1, "the loss of a-2 to be logged");
        await Poll.UntilAsync(() => Waiting(rig, queue) == 2, "a-2 and a-3 to be visible");
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);

        script.Answer("a-1");
        await script.Recorder.SeenAsync(2);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2"], CollectionOrdering.Matching);

        script.AnswerAll("a-2", "a-3");
        await script.Recorder.SeenAsync(3);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be deleted");

        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(script.Recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2, 2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Keep_the_waiting_messages_that_were_received_before_a_lost_one_where_they_are()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3", "a-4");
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), script.Processor);
        await script.Recorder.SeenAsync(1);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).All(static message => message.InFlight), "all four messages to be received");

        await TakeBackAsync(rig, queue, "a-3");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => rig.Logged(711).Count == 1, "the loss of a-3 to be logged");
        await Poll.UntilAsync(() => Waiting(rig, queue) == 2, "a-3 and a-4 to be visible");

        script.Answer("a-1");
        await script.Recorder.SeenAsync(2);
        await Poll.SettleAsync();

        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2"], CollectionOrdering.Matching);
        await Assert.That(script.Recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 1], CollectionOrdering.Matching);

        script.AnswerAll("a-2", "a-3", "a-4");
        await script.Recorder.SeenAsync(4);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the four messages to be deleted");
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-2", "a-3", "a-4"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Keep_a_key_blocked_behind_a_message_that_cannot_be_dead_lettered_instead_of_letting_later_messages_overtake_it()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        var deadLetterUrl = rig.Broker.Url(Rig.DeadLettersOf(queue));
        rig.Broker.Fail(
            "SendMessage",
            () => Rig.ServiceError("InternalError"),
            when: request => request is SendMessageRequest { QueueUrl: var url } && url == deadLetterUrl);

        await SendAllAsync(rig, queue, "a", "a-1", "a-2");
        var recorder = new Recorder((delivery, _, _) => Task.FromResult<Disposition>(delivery.MessageId == "a-1" ? Rig.Poison() : new Acknowledge()));
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);

        await Poll.UntilAsync(() => rig.Logged(707).Count == 1, "the failed copy to be logged");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => recorder.Seen.Count >= 3, "a-1 to come back twice");
        await Assert.That(recorder.Ids.Distinct().Single()).IsEqualTo("a-1");
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Not_let_the_next_message_of_a_key_overtake_a_message_whose_extensions_failed_until_its_visibility_ran_out()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");

        // Only the extensions fail; handing a message back (a visibility of zero) is not an extension.
        rig.Broker.Fail(
            "ChangeMessageVisibilityBatch",
            () => new RequestThrottledException("slow down"),
            when: request => request is ChangeMessageVisibilityBatchRequest batch && batch.Entries.All(static entry => entry.VisibilityTimeout > 0));

        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), script.Processor);
        await script.Recorder.SeenAsync(1);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).All(static message => message.InFlight), "all three messages to be received");
        var stale = rig.Broker.Messages(queue).Select(static message => message.Receipt!).ToList();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(28), TimeSpan.FromSeconds(1));

        await Assert.That(script.Abandoned.IsCompleted).IsFalse();
        await Assert.That(rig.Logged(711)).IsEmpty();
        await Assert.That(rig.Broker.Requests<ChangeMessageVisibilityBatchRequest>("ChangeMessageVisibilityBatch").Count).IsEqualTo(2);

        // The consumer gives a-1 up a second before the broker would hand it to someone else, and the broker does so a second later.
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon a-1");
        await Assert.That(rig.Broker.Messages(queue).All(static message => message.ReceiveCount == 1)).IsTrue();
        rig.Broker.Heal("ChangeMessageVisibilityBatch");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(
            () => rig.Broker.Messages(queue).All(static message => message.ReceiveCount == 2 && message.InFlight),
            "the three messages to be received again, with a-1 first");

        // The messages that waited behind a-1 do not run before it comes back, and nothing is settled with the receipts that ran out.
        await script.Recorder.SeenAsync(2);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-1"], CollectionOrdering.Matching);

        script.AnswerAll("a-1", "a-2", "a-3");
        await script.Recorder.SeenAsync(4);
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be deleted");

        await Assert.That(script.Recorder.Ids).IsEquivalentTo(["a-1", "a-1", "a-2", "a-3"], CollectionOrdering.Matching);
        await Assert.That(script.Recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2, 2, 2], CollectionOrdering.Matching);
        await Assert.That(Deleted(rig).Count).IsEqualTo(3);
        await Assert.That(Deleted(rig).Intersect(stale).Any()).IsFalse();
        await Assert.That(rig.Logged(711).Any(static entry => entry.Message.Contains("extension overdue", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Keep_the_deliveries_that_replaced_a_given_up_message_when_its_old_processor_finally_hands_it_back()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        await SendAllAsync(rig, queue, "a", "a-1", "a-2", "a-3");
        rig.Broker.Fail(
            "ChangeMessageVisibilityBatch",
            () => new RequestThrottledException("slow down"),
            when: request => request is ChangeMessageVisibilityBatchRequest batch && batch.Entries.All(static entry => entry.VisibilityTimeout > 0));

        // The first delivery of a-1 is held by a processor that does not look at its cancellation, and hands the message back when it is let go.
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, call, _) =>
        {
            if (call != 1)
                return new Acknowledge();

            await letGo.Task;
            return new Redeliver(null);
        });

        try
        {
            await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);
            await recorder.SeenAsync(1);
            await Poll.UntilAsync(() => rig.Broker.Messages(queue).All(static message => message.InFlight), "all three messages to be received");

            await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(1));
            await Poll.UntilAsync(() => rig.Logged(711).Count >= 1, "a-1 to be given up");
            rig.Broker.Heal("ChangeMessageVisibilityBatch");
            await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            await Poll.UntilAsync(
                () => rig.Broker.Messages(queue).All(static message => message.ReceiveCount == 2 && message.InFlight),
                "the three messages to be received again while the old processor still holds a-1");
            await Poll.SettleAsync();
            await Assert.That(recorder.Ids).IsEquivalentTo(["a-1"], CollectionOrdering.Matching);

            letGo.SetResult();
            await recorder.SeenAsync(4);
            await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the three messages to be deleted");

            // What replaced a-1 was not handed back with it: nothing was received a third time.
            await Assert.That(recorder.Ids).IsEquivalentTo(["a-1", "a-1", "a-2", "a-3"], CollectionOrdering.Matching);
            await Assert.That(recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2, 2, 2], CollectionOrdering.Matching);
        }
        finally
        {
            letGo.TrySetResult();
        }
    }

    [Test]
    public async Task Leave_the_rest_of_a_key_with_the_broker_when_a_message_of_it_cannot_be_turned_into_a_delivery()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);

        // A broker that reports a sent time no clock can show for a-1: delivering a-2 before it would turn the order of the key around.
        rig.Broker.OnReceived = message =>
        {
            if (message.Body.Contains("\"a-1\"", StringComparison.Ordinal))
                message.Attributes["SentTimestamp"] = long.MaxValue.ToString(CultureInfo.InvariantCulture);
        };

        await SendAllAsync(rig, queue, "a", "a-1", "a-2");
        await SendAllAsync(rig, queue, "b", "b-1");
        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue, concurrency: 2, ordered: true), recorder.Processor);

        await recorder.SeenAsync(1);
        await Poll.UntilAsync(() => rig.Logged(727).Count == 1, "the skipped message to be logged");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 2, "b-1 to be deleted");
        await Poll.SettleAsync();

        await Assert.That(recorder.Ids).IsEquivalentTo(["b-1"], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Messages(queue).All(static message => message.InFlight && message.ReceiveCount == 1)).IsTrue();
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }
}
