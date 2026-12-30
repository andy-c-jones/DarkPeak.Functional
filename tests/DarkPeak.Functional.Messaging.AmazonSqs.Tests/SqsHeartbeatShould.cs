using System.Net;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsHeartbeatShould
{
    private static IReadOnlyList<LogEntry> Logged(Rig rig, int eventId) => [.. rig.Logs.Entries.Where(entry => entry.EventId.Id == eventId)];

    private static IReadOnlyList<ChangeMessageVisibilityBatchRequest> Extensions(Rig rig) =>
        rig.Broker.Requests<ChangeMessageVisibilityBatchRequest>("ChangeMessageVisibilityBatch");

    private static IReadOnlyList<string> Deleted(Rig rig) =>
        [.. rig.Broker.Requests<DeleteMessageBatchRequest>("DeleteMessageBatch").SelectMany(static request => request.Entries).Select(static entry => entry.ReceiptHandle)];

    [Test]
    public async Task Extend_a_message_in_process_every_third_of_the_visibility_timeout_so_that_nobody_else_gets_it()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();
        var receipt = rig.Broker.Messages(queue).Single().Receipt!;

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(1));
        await Assert.That(Extensions(rig).Count).IsEqualTo(0);

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => Extensions(rig).Count == 1, "the first extension");

        var entry = Extensions(rig).Single().Entries.Single();
        await Assert.That(Extensions(rig).Single().QueueUrl).IsEqualTo(rig.Broker.Url(queue));
        await Assert.That(entry.ReceiptHandle).IsEqualTo(receipt);
        await Assert.That(entry.VisibilityTimeout).IsEqualTo(30);
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Keep_a_message_invisible_for_many_visibility_timeouts_for_as_long_as_it_is_processed()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));

        await Poll.UntilAsync(() => Extensions(rig).Count >= 20, "twenty extensions in five minutes");
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
        await Assert.That(rig.Broker.Messages(queue).Single().ReceiveCount).IsEqualTo(1);
        await Assert.That(script.Recorder.Seen.Count).IsEqualTo(1);

        script.Answer("m-1");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the delete");
    }

    [Test]
    public async Task Stop_extending_a_message_once_it_is_settled()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var recorder = new Recorder();
        await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the delete");

        await rig.Clock!.AdvanceAsync(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5));

        await Assert.That(Extensions(rig).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Extend_at_most_ten_messages_per_call()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, concurrency: 12), script.Processor);
        for (var i = 1; i <= 12; i++)
            await rig.SendAsync(queue, $"m-{i}");

        await script.Recorder.SeenAsync(12);
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => Extensions(rig).Count == 2, "the two calls of the first heartbeat");
        await Assert.That(Extensions(rig).Select(static request => request.Entries.Count).Order()).IsEquivalentTo([2, 10], CollectionOrdering.Matching);
        var extended = Extensions(rig).SelectMany(static request => request.Entries).Select(static entry => entry.ReceiptHandle).ToHashSet();
        await Assert.That(extended.Count).IsEqualTo(12);
    }

    [Test]
    public async Task Tell_the_processor_to_abandon_a_message_whose_receipt_expired_and_settle_nothing_afterwards()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();
        var stale = rig.Broker.Messages(queue).Single().Receipt!;
        await rig.Broker.Client.ChangeMessageVisibilityAsync(
            new ChangeMessageVisibilityRequest { QueueUrl = rig.Broker.Url(queue), ReceiptHandle = stale, VisibilityTimeout = 0 });

        var taken = await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = rig.Broker.Url(queue), MaxNumberOfMessages = 1, VisibilityTimeout = 600 });

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await Assert.That(taken.Messages.Count).IsEqualTo(1);
        await Assert.That(Logged(rig, 711).Single().Message).Contains("receipt expired");
        await Assert.That(rig.Broker.Count("DeleteMessageBatch")).IsEqualTo(0);
        await Assert.That(Extensions(rig).Count).IsEqualTo(1);
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Ask_for_what_is_left_of_the_twelve_hours_and_then_give_the_message_up()
    {
        await using var rig = Rig.Create(options => options.VisibilityTimeout = TimeSpan.FromHours(9), fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        for (var tick = 1; tick <= 3; tick++)
        {
            await rig.Clock!.AdvanceAsync(TimeSpan.FromHours(3), TimeSpan.FromHours(3));
            await Poll.UntilAsync(() => Extensions(rig).Count == tick, $"extension {tick}");
        }

        await Assert.That(Extensions(rig).Select(static request => request.Entries.Single().VisibilityTimeout ?? -1)).IsEquivalentTo([32399, 21599, 10799], CollectionOrdering.Matching);

        await rig.Clock!.AdvanceAsync(TimeSpan.FromHours(3), TimeSpan.FromHours(3));

        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await Poll.UntilAsync(() => Logged(rig, 711).Count == 1, "the loss to be logged");
        await Assert.That(Extensions(rig).Count).IsEqualTo(3);
        await Assert.That(Logged(rig, 711).Single().Message).Contains("visibility limit");
    }

    [Test]
    public async Task Log_a_failed_extension_and_try_again_at_the_next_heartbeat()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        rig.Broker.Fail(
            "ChangeMessageVisibilityBatch",
            () => new RequestThrottledException("slow down for https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue"),
            times: 1);

        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => Logged(rig, 710).Count == 1, "the failed extension to be logged");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => Extensions(rig).Count == 2, "the second extension");
        await Assert.That(Logged(rig, 710).Single().Message).Contains("THROTTLED");
        await Assert.That(Logged(rig, 710).Single().Message).DoesNotContain("123456789012");
        await Assert.That(script.Recorder.Seen.Count).IsEqualTo(1);
        await Assert.That(Logged(rig, 711)).IsEmpty();
    }

    [Test]
    public async Task Report_an_extension_that_fails_for_another_reason_than_a_lost_receipt_as_a_failure_and_not_as_a_loss()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();
        rig.Broker.Fail(
            "ChangeMessageVisibilityBatch",
            () => new AmazonSQSException("boom", ErrorType.Receiver, "InternalError", "request-1", HttpStatusCode.InternalServerError),
            times: 1);

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => Logged(rig, 710).Count == 1, "the failed extension to be logged");
        await Assert.That(Logged(rig, 711)).IsEmpty();
        await Assert.That(Logged(rig, 710).Single().Message).Contains("InternalError");
    }

    [Test]
    public async Task Extend_the_messages_of_a_key_that_wait_for_their_window_as_well()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        for (var i = 1; i <= 3; i++)
            await rig.SendAsync(queue, $"m-{i}", orderingKey: "k");

        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), script.Processor);
        await script.Recorder.NextAsync();
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).All(static message => message.Receipt is not null), "all three messages to be received");

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => Extensions(rig).Count == 1, "the extension");
        await Assert.That(Extensions(rig).Single().Entries.Count).IsEqualTo(3);
        await Assert.That(script.Recorder.Seen.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Give_a_message_up_when_no_extension_was_confirmed_before_its_visibility_ran_out_and_settle_nothing_for_that_delivery()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted(honourCancellation: false);
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => new RequestThrottledException("slow down"));
        await rig.StartAsync(Rig.Endpoint(queue, concurrency: 2), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();
        var stale = rig.Broker.Messages(queue).Single().Receipt!;

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(28), TimeSpan.FromSeconds(1));

        await Assert.That(Extensions(rig).Count).IsEqualTo(2);
        await Assert.That(Logged(rig, 710).Count).IsEqualTo(2);
        await Assert.That(script.Abandoned.IsCompleted).IsFalse();
        await Assert.That(Logged(rig, 711)).IsEmpty();

        // The consumer gives the message up a second before the broker would hand it to someone else, and the broker does so a second later.
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await Assert.That(Logged(rig, 711).Single().Message).Contains("extension overdue");
        await Assert.That(Extensions(rig).Count).IsEqualTo(2);
        await Assert.That(rig.Broker.Messages(queue).Single().ReceiveCount).IsEqualTo(1);
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        await script.Recorder.SeenAsync(2);
        await Assert.That(rig.Broker.Messages(queue).Single().ReceiveCount).IsEqualTo(2);

        // The old delivery answers late, together with the new one: only the one that holds the message settles it.
        script.Answer("m-1");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the delete of the new delivery");

        await Assert.That(Deleted(rig).Count).IsEqualTo(1);
        await Assert.That(Deleted(rig)).DoesNotContain(stale);
        await Assert.That(script.Recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Keep_a_message_whose_extension_failed_once_when_the_next_one_is_confirmed_before_its_visibility_runs_out()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => new RequestThrottledException("slow down"), times: 1);
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => Extensions(rig).Count == 4, "the extensions at 10, 20, 30 and 40 seconds");
        await Assert.That(Logged(rig, 710).Count).IsEqualTo(1);
        await Assert.That(Logged(rig, 711)).IsEmpty();
        await Assert.That(script.Abandoned.IsCompleted).IsFalse();
        await Assert.That(rig.Broker.Messages(queue).Single().ReceiveCount).IsEqualTo(1);
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();

        script.Answer("m-1");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the delete");
        await Assert.That(script.Recorder.Seen.Count).IsEqualTo(1);
        await Assert.That(Deleted(rig).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Stop_waiting_for_an_extension_that_does_not_return_and_try_again_in_time_to_keep_the_message()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        var calls = 0;
        var hung = rig.Broker.Hold("ChangeMessageVisibilityBatch", _ => Interlocked.Increment(ref calls) == 1);
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => hung.Entered == 1, "the first extension to be in flight");
        await Assert.That(Logged(rig, 710)).IsEmpty();

        // A call is waited for no longer than a third of the timeout, and the next one follows at once.
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => Extensions(rig).Count == 2, "the second extension");
        await Assert.That(Logged(rig, 710).Single().Message).Contains("TIMEOUT");

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(1));

        await Assert.That(script.Abandoned.IsCompleted).IsFalse();
        await Assert.That(Logged(rig, 711)).IsEmpty();
        await Assert.That(rig.Broker.Messages(queue).Single().ReceiveCount).IsEqualTo(1);
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Give_a_message_up_at_its_visibility_deadline_when_every_extension_hangs()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        rig.Broker.Hold("ChangeMessageVisibilityBatch");
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(28), TimeSpan.FromSeconds(1));
        await Assert.That(script.Abandoned.IsCompleted).IsFalse();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await Assert.That(Logged(rig, 711).Single().Message).Contains("extension overdue");
        await Assert.That(Extensions(rig).Count).IsEqualTo(2);
        await Assert.That(Logged(rig, 710).Count).IsEqualTo(2);
        await Assert.That(Logged(rig, 710).All(static entry => entry.Message.Contains("TIMEOUT", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Not_dead_letter_a_message_for_a_delivery_that_was_given_up_before_its_processor_answered()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted(honourCancellation: false);
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => new RequestThrottledException("slow down"));
        await rig.StartAsync(Rig.Endpoint(queue, concurrency: 2), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await script.Recorder.SeenAsync(2);

        script.Answer("m-1", Rig.Poison());
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the delete after the dead letter");

        var deadLetterUrl = rig.Broker.Url(Rig.DeadLettersOf(queue));
        await Assert.That(rig.Broker.Requests<SendMessageRequest>("SendMessage").Count(request => request.QueueUrl == deadLetterUrl)).IsEqualTo(1);
        await Assert.That(rig.Broker.Messages(Rig.DeadLettersOf(queue)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Refuse_the_answer_for_a_delivery_whose_visibility_ran_out_even_when_the_heartbeat_is_stuck_in_a_call_that_never_returns()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted(honourCancellation: false);
        var stuck = rig.Broker.Hold("ChangeMessageVisibilityBatch", honourCancellation: false);
        try
        {
            await rig.StartAsync(Rig.Endpoint(queue, concurrency: 2), script.Processor);
            await rig.SendAsync(queue, "m-1");
            await script.Recorder.NextAsync();
            var stale = rig.Broker.Messages(queue).Single().Receipt!;

            await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));
            await Poll.UntilAsync(() => stuck.Entered == 1, "the heartbeat to be stuck in its first extension");
            await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(1));
            await script.Recorder.SeenAsync(2);
            await Assert.That(Logged(rig, 711)).IsEmpty();

            // Nothing could give the first delivery up, so its answer is what meets the deadline.
            script.Answer("m-1");
            await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the delete of the second delivery");
            await Poll.UntilAsync(() => Logged(rig, 711).Count == 1, "the answer of the first delivery to be refused");

            await Assert.That(Logged(rig, 711).Single().Message).Contains("extension overdue");
            await Assert.That(Deleted(rig).Count).IsEqualTo(1);
            await Assert.That(Deleted(rig)).DoesNotContain(stale);
        }
        finally
        {
            stuck.Release();
        }
    }

    [Test]
    public async Task Count_a_renewal_from_the_moment_its_request_was_sent_and_not_from_the_moment_the_answer_came_back()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        var calls = 0;
        var slow = rig.Broker.Hold("ChangeMessageVisibilityBatch", _ => Interlocked.Increment(ref calls) == 1);
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => new RequestThrottledException("slow down"), when: _ => Volatile.Read(ref calls) > 1);
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => slow.Entered == 1, "the first extension to be in flight");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(1));
        slow.Release();

        // Sent at 10 seconds and answered at 15: the broker hides the message until 40, and the consumer gives it up a second before that.
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(23), TimeSpan.FromSeconds(1));
        await Assert.That(script.Abandoned.IsCompleted).IsFalse();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(1));

        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await Assert.That(Logged(rig, 711).Single().Message).Contains("extension overdue");
    }
}
