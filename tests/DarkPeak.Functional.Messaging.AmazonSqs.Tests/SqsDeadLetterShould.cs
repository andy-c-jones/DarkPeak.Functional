using System.Net;
using System.Text;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsDeadLetterShould
{
    private static readonly DateTimeOffset Noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // A lease of 60 seconds is extended every 20.
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(20);

    private static Rig Leasing(TimeSpan maxLease) => Rig.Create(
        options =>
        {
            options.DeadLetterLease = TimeSpan.FromSeconds(60);
            options.MaxDeadLetterLease = maxLease;
        },
        fakeClock: true);

    private static T Value<T>(Result<T, Error> result) =>
        result is Success<T, Error>(var value)
            ? value
            : throw new InvalidOperationException($"The call failed: {((Failure<T, Error>)result).Error}");

    private static Error ErrorOf<T>(Result<T, Error> result) =>
        result is Failure<T, Error>(var error) ? error : throw new InvalidOperationException("The call succeeded.");

    // A call that long-polls for its last time waits on the fake clock, which the test moves.
    private static async Task<T> Finish<T>(Rig rig, Task<T> call)
    {
        if (rig.Clock is { } clock)
            await clock.AdvanceUntilAsync(() => call.IsCompleted, "the call to finish", TimeSpan.FromMilliseconds(500));

        return await call;
    }

    private static async Task<IReadOnlyList<DeadLetteredMessage>> PeekAsync(Rig rig, string queue, int max) =>
        Value(await Finish(rig, rig.Transport.PeekDeadLettersAsync(queue, max, CancellationToken.None)));

    private static async Task<IReadOnlyList<IDeadLetterLease>> TakeAsync(Rig rig, string queue, int max) =>
        Value(await Finish(rig, rig.Transport.ReceiveDeadLettersAsync(queue, max, CancellationToken.None)));

    private static async Task<bool> CancelledAsync(Task task)
    {
        try
        {
            await task;
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    private static Dictionary<string, MessageAttributeValue> Marker(string text) => new()
    {
        [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(text),
    };

    private static Dictionary<string, MessageAttributeValue> Marked(string queue, int attempt = 1, DateTimeOffset? at = null) =>
        Marker(SqsEnvelope.WriteDeadLetter("Test", "InternalError", "it broke", queue, attempt, at ?? Noon));

    // Puts plain dead letters m-1 to m-N on the dead-letter queue of a queue, as the broker's redrive or another tool would, and returns its name.
    private static string Fill(Rig rig, string queue, int count, bool fifo = false)
    {
        var deadLetters = Rig.DeadLettersOf(queue);
        for (var i = 1; i <= count; i++)
            rig.Broker.Inject(deadLetters, $"m-{i}", Marked(queue), fifo ? "k" : null);

        return deadLetters;
    }

    // Dead-letters messages the way a processor does, so that the transport writes the copy.
    private static async Task DeadLetterAsync(Rig rig, string queue, params string[] ids)
    {
        var poison = new Recorder((_, _, _) => Task.FromResult<Disposition>(Rig.Poison()));
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), poison.Processor);
        foreach (var id in ids)
            await rig.SendAsync(queue, id);

        await Poll.UntilAsync(() => rig.Broker.Messages(Rig.DeadLettersOf(queue)).Count == ids.Length, "the messages to be dead-lettered");
        await consumer.StopAsync(CancellationToken.None);
    }

    private static IReadOnlyList<ReceiveMessageRequest> ReceivesOn(Rig rig, string queue) =>
        [.. rig.Broker.Requests<ReceiveMessageRequest>("ReceiveMessage").Where(request => request.QueueUrl == rig.Broker.Url(queue))];

    private static IReadOnlyList<ChangeMessageVisibilityBatchRequest> VisibilityOn(Rig rig, string queue) =>
        [.. rig.Broker.Requests<ChangeMessageVisibilityBatchRequest>("ChangeMessageVisibilityBatch").Where(request => request.QueueUrl == rig.Broker.Url(queue))];

    private static IReadOnlyList<ChangeMessageVisibilityBatchRequest> ExtensionsOn(Rig rig, string queue) =>
        [.. VisibilityOn(rig, queue).Where(static request => request.Entries.All(static entry => entry.VisibilityTimeout > 0))];

    private static async Task TickAsync(Rig rig, string queue, int extensions)
    {
        rig.Clock!.Advance(Period);
        await Poll.UntilAsync(() => ExtensionsOn(rig, queue).Count >= extensions, $"extension {extensions} of the leases");
    }

    private static bool Extends(object request) =>
        ((ChangeMessageVisibilityBatchRequest)request).Entries.All(static entry => entry.VisibilityTimeout > 0);

    // A call that something other than its caller cut short, as an HttpClient does when its own timeout elapses.
    private static TaskCanceledException Unrequested() => new("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");

    [Test]
    public async Task Peek_what_a_consumer_dead_lettered_with_the_reason_the_error_the_attempt_and_the_time()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        await DeadLetterAsync(rig, queue, "m-1");
        var at = rig.Clock!.GetUtcNow();

        var dead = (await PeekAsync(rig, queue, 1)).Single();

        await Assert.That(dead.Reason).IsEqualTo("Permanent: ValidationError");
        await Assert.That(dead.ErrorType).IsEqualTo("ValidationError");
        await Assert.That(dead.ErrorMessage).IsEqualTo("title is empty");
        await Assert.That(dead.OriginalQueue).IsEqualTo(queue);
        await Assert.That(dead.DeadLetteredAt).IsEqualTo(at);
        await Assert.That(dead.Delivery.DeliveryAttempt).IsEqualTo(1);
        await Assert.That(dead.Delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(dead.Delivery.Source).IsEqualTo(queue);
    }

    [Test]
    public async Task Peek_the_oldest_dead_letter_first_whatever_order_the_broker_returns_them_in()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var deadLetters = Rig.DeadLettersOf(queue);
        foreach (var (body, minutes) in new[] { ("newest", 30), ("oldest", 10), ("middle", 20) })
            rig.Broker.Inject(deadLetters, body, Marked(queue, at: Noon.AddMinutes(minutes)));

        var dead = await PeekAsync(rig, queue, 3);

        await Assert.That(dead.Select(static message => Encoding.UTF8.GetString(message.Delivery.Body.Span)))
            .IsEquivalentTo(["oldest", "middle", "newest"], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(7, 7)]
    [Arguments(0, 1)]
    public async Task Report_the_attempt_at_which_a_message_was_dead_lettered_and_not_how_often_it_was_peeked(int recorded, int expected)
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Inject(Rig.DeadLettersOf(queue), "payload", Marked(queue, attempt: recorded));

        var first = (await PeekAsync(rig, queue, 1)).Single();
        var second = (await PeekAsync(rig, queue, 1)).Single();

        await Assert.That(first.Delivery.DeliveryAttempt).IsEqualTo(expected);
        await Assert.That(second.Delivery.DeliveryAttempt).IsEqualTo(recorded > 0 ? expected : 2);
    }

    [Test]
    public async Task Hide_the_messages_it_peeks_for_a_moment_and_give_them_back_at_once()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 2);

        await PeekAsync(rig, queue, 2);

        var receive = ReceivesOn(rig, deadLetters).Single();
        await Assert.That(receive.VisibilityTimeout).IsEqualTo(30);
        await Assert.That(receive.WaitTimeSeconds).IsEqualTo(1);
        await Assert.That(receive.MaxNumberOfMessages).IsEqualTo(2);
        await Assert.That(receive.MessageSystemAttributeNames).Contains("All");
        await Assert.That(receive.MessageAttributeNames).Contains("All");
        await Assert.That(receive.ReceiveRequestAttemptId).IsNull();
        var back = VisibilityOn(rig, deadLetters).Single();
        await Assert.That(back.Entries.Count).IsEqualTo(2);
        await Assert.That(back.Entries.All(static entry => entry.VisibilityTimeout == 0)).IsTrue();
        await Assert.That(rig.Broker.Messages(deadLetters).All(static message => message.Visible && !message.InFlight)).IsTrue();
    }

    [Test]
    public async Task Peek_no_more_than_it_is_asked_for_and_leave_the_rest_untouched()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 5);

        var dead = await PeekAsync(rig, queue, 3);

        await Assert.That(dead.Count).IsEqualTo(3);
        await Assert.That(ReceivesOn(rig, deadLetters).Single().MaxNumberOfMessages).IsEqualTo(3);
        await Assert.That(rig.Broker.Messages(deadLetters).Count(static message => message.ReceiveCount > 0)).IsEqualTo(3);
    }

    [Test]
    public async Task Peek_more_than_ten_with_receives_of_at_most_ten_and_give_them_back_in_the_same_chunks()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 25);

        var dead = await PeekAsync(rig, queue, 25);

        await Assert.That(dead.Select(static message => message.Delivery.MessageId).Distinct().Count()).IsEqualTo(25);
        await Assert.That(string.Join(',', ReceivesOn(rig, deadLetters).Select(static request => request.MaxNumberOfMessages))).IsEqualTo("10,10,5");
        await Assert.That(string.Join(',', VisibilityOn(rig, deadLetters).Select(static request => request.Entries.Count))).IsEqualTo("10,10,5");
    }

    [Test]
    [Arguments(0)]
    [Arguments(-3)]
    public async Task Peek_or_take_nothing_without_calling_SQS_when_asked_for_fewer_than_one(int max)
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var before = rig.Broker.Calls.Count;

        var peeked = Value(await rig.Transport.PeekDeadLettersAsync(queue, max, CancellationToken.None));
        var taken = Value(await rig.Transport.ReceiveDeadLettersAsync(queue, max, CancellationToken.None));

        await Assert.That(peeked).IsEmpty();
        await Assert.That(taken).IsEmpty();
        await Assert.That(rig.Broker.Calls.Count).IsEqualTo(before);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Wait_a_second_for_dead_letters_and_return_nothing_when_there_are_none(bool peek)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Rig.DeadLettersOf(queue);

        var found = peek ? (await PeekAsync(rig, queue, 10)).Count : (await TakeAsync(rig, queue, 10)).Count;

        await Assert.That(found).IsEqualTo(0);
        await Assert.That(ReceivesOn(rig, deadLetters).Single().WaitTimeSeconds).IsEqualTo(1);
        await Assert.That(VisibilityOn(rig, deadLetters)).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Say_that_a_queue_has_no_dead_letter_queue(bool sourceExists)
    {
        await using var rig = Rig.Create();
        if (sourceExists)
            rig.Broker.CreateQueue("lonely");

        var peeked = await rig.Transport.PeekDeadLettersAsync("lonely", 5, CancellationToken.None);
        var taken = await rig.Transport.ReceiveDeadLettersAsync("lonely", 5, CancellationToken.None);

        foreach (var error in new[] { ErrorOf(peeked), ErrorOf(taken) })
        {
            await Assert.That(error).IsTypeOf<NotFoundError>();
            await Assert.That(error.Code).IsEqualTo("DEAD_LETTER_QUEUE_NOT_FOUND");
            await Assert.That(((NotFoundError)error).ResourceId).IsEqualTo("lonely");
        }
    }

    [Test]
    public async Task Not_ask_for_a_conventional_dead_letter_queue_whose_name_SQS_could_not_hold()
    {
        await using var rig = Rig.Create();
        var name = new string('a', 75);
        rig.Broker.CreateQueue(name);

        var peeked = await rig.Transport.PeekDeadLettersAsync(name, 5, CancellationToken.None);
        var taken = await rig.Transport.ReceiveDeadLettersAsync(name, 5, CancellationToken.None);

        await Assert.That(ErrorOf(peeked).Code).IsEqualTo("DEAD_LETTER_QUEUE_NOT_FOUND");
        await Assert.That(ErrorOf(taken).Code).IsEqualTo("DEAD_LETTER_QUEUE_NOT_FOUND");
        await Assert.That(rig.Broker.Requests<GetQueueUrlRequest>("GetQueueUrl").Any(request => request.QueueName.Length > 80)).IsFalse();
    }

    [Test]
    public async Task Read_the_dead_letter_queue_the_redrive_policy_names_whatever_it_is_called()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("orders-failed");
        rig.Broker.CreateQueue(
            "orders",
            new Dictionary<string, string>
            {
                ["RedrivePolicy"] = """{"deadLetterTargetArn":"arn:aws:sqs:us-east-1:000000000000:orders-failed","maxReceiveCount":3}""",
            });
        rig.Broker.Inject("orders-failed", "payload", Marked("orders"));

        var dead = (await PeekAsync(rig, "orders", 1)).Single();

        await Assert.That(Encoding.UTF8.GetString(dead.Delivery.Body.Span)).IsEqualTo("payload");
        await Assert.That(dead.OriginalQueue).IsEqualTo("orders");
    }

    [Test]
    public async Task List_a_message_the_broker_moved_by_its_redrive_policy_with_the_redrive_reason_and_its_source_queue()
    {
        await using var rig = Rig.Create(options => options.RedriveReceiveCountMultiplier = 1);
        var queue = rig.Queue(attempts: 1);
        await rig.SendAsync(queue, "m-1");
        var url = rig.Broker.Url(queue);

        // The first receive counts against the limit of one and gives the message straight back, so the next receive moves it.
        var first = await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = url, MaxNumberOfMessages = 1, VisibilityTimeout = 0 }, CancellationToken.None);
        var second = await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = url, MaxNumberOfMessages = 1 }, CancellationToken.None);
        var dead = (await PeekAsync(rig, queue, 1)).Single();

        await Assert.That(first.Messages.Count).IsEqualTo(1);
        await Assert.That(second.Messages.Count).IsEqualTo(0);
        await Assert.That(dead.Reason).IsEqualTo("RedriveMaxReceiveCountExceeded");
        await Assert.That(dead.OriginalQueue).IsEqualTo(queue);
        await Assert.That(dead.ErrorType).IsNull();
        await Assert.That(dead.ErrorMessage).IsNull();
        await Assert.That(dead.DeadLetteredAt).IsNull();
        await Assert.That(dead.Delivery.MessageId).IsEqualTo("m-1");
    }

    [Test]
    [Arguments("[]")]
    [Arguments("5")]
    [Arguments("\"text\"")]
    [Arguments("null")]
    [Arguments("{not json")]
    [Arguments("""{"reason":5,"errorType":[],"errorMessage":{},"originalQueue":false,"attempt":"x","deadLetteredAt":7}""")]
    [Arguments("""{"reason":"x\ud800","errorType":"y\udc00"}""")]
    public async Task List_a_dead_letter_whose_marker_is_of_the_wrong_kind_with_an_unknown_reason(string marker)
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Inject(Rig.DeadLettersOf(queue), "payload", Marker(marker));

        var dead = (await PeekAsync(rig, queue, 1)).Single();

        await Assert.That(dead.Reason).IsEqualTo("Unknown");
        await Assert.That(dead.ErrorType).IsNull();
        await Assert.That(dead.ErrorMessage).IsNull();
        await Assert.That(dead.DeadLetteredAt).IsNull();
        await Assert.That(dead.OriginalQueue).IsEqualTo(queue);
        await Assert.That(dead.Delivery.DeliveryAttempt).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(dead.Delivery.Body.Span)).IsEqualTo("payload");
    }

    [Test]
    public async Task List_a_dead_letter_whose_envelope_holds_a_lone_surrogate_as_a_plain_message_instead_of_failing_the_call()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var attributes = Marked(queue);
        attributes[SqsEnvelope.HeadersAttribute] = SqsEnvelope.StringAttribute("""{"messageId":"x\ud800"}""");
        rig.Broker.Inject(Rig.DeadLettersOf(queue), "payload", attributes);

        var dead = (await PeekAsync(rig, queue, 1)).Single();

        await Assert.That(dead.Reason).IsEqualTo("Test");
        await Assert.That(Encoding.UTF8.GetString(dead.Delivery.Body.Span)).IsEqualTo("payload");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Fail_with_a_typed_error_and_give_back_what_it_had_received_when_a_later_receive_fails(bool peek)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 15);
        rig.Broker.Fail("ReceiveMessage", () => Rig.ServiceError("InternalError"), when: static request => request is ReceiveMessageRequest { MaxNumberOfMessages: 5 });

        var error = peek
            ? ErrorOf(await Finish(rig, rig.Transport.PeekDeadLettersAsync(queue, 15, CancellationToken.None)))
            : ErrorOf(await Finish(rig, rig.Transport.ReceiveDeadLettersAsync(queue, 15, CancellationToken.None)));

        await Assert.That(error).IsTypeOf<ExternalServiceError>();
        await Assert.That(error.Code).IsEqualTo("InternalError");
        await Assert.That(error.Message).DoesNotContain("secret-queue");
        await Assert.That(VisibilityOn(rig, deadLetters).Single().Entries.Count).IsEqualTo(10);
        await Assert.That(rig.Broker.Messages(deadLetters).All(static message => message.Visible && !message.InFlight)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Fail_with_a_timeout_when_something_other_than_the_caller_cuts_a_receive_short(bool peek)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        Fill(rig, queue, 1);
        rig.Broker.Fail("ReceiveMessage", Unrequested, times: 1);

        var error = peek
            ? ErrorOf(await Finish(rig, rig.Transport.PeekDeadLettersAsync(queue, 1, CancellationToken.None)))
            : ErrorOf(await Finish(rig, rig.Transport.ReceiveDeadLettersAsync(queue, 1, CancellationToken.None)));

        await Assert.That(error).IsTypeOf<ExternalServiceError>();
        await Assert.That(error.Code).IsEqualTo("TIMEOUT");
    }

    [Test]
    public async Task Still_return_what_it_peeked_when_giving_the_messages_back_fails_and_log_it()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 2);
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"));

        var dead = await PeekAsync(rig, queue, 2);

        await Assert.That(dead.Count).IsEqualTo(2);
        await Assert.That(rig.Logged(723).Count).IsEqualTo(1);
        await Assert.That(rig.Logged(723).Single().Message).Contains("InternalError");
        await Assert.That(rig.Logged(723).Single().Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Broker.Messages(deadLetters).All(static message => message.InFlight)).IsTrue();

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(1));
        await Assert.That(rig.Broker.Messages(deadLetters).All(static message => message.Visible)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Stop_when_the_caller_cancels_and_give_back_nothing_it_never_received(bool peek)
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 3);
        var gate = rig.Broker.Hold("ReceiveMessage", request => request is ReceiveMessageRequest receive && receive.QueueUrl == rig.Broker.Url(deadLetters));
        using var cancel = new CancellationTokenSource();

        Task call = peek
            ? rig.Transport.PeekDeadLettersAsync(queue, 3, cancel.Token)
            : rig.Transport.ReceiveDeadLettersAsync(queue, 3, cancel.Token);
        await Poll.UntilAsync(() => gate.Entered == 1, "the receive to be in flight");
        await cancel.CancelAsync();

        await Assert.That(await CancelledAsync(call)).IsTrue();
        await Assert.That(VisibilityOn(rig, deadLetters)).IsEmpty();
        await Assert.That(rig.Broker.Messages(deadLetters).All(static message => message.ReceiveCount == 0)).IsTrue();
    }

    [Test]
    public async Task Lease_the_messages_for_the_lease_time_and_describe_them_as_a_peek_does()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        await DeadLetterAsync(rig, queue, "m-1", "m-2");
        var deadLetters = Rig.DeadLettersOf(queue);

        var leases = await TakeAsync(rig, queue, 2);

        await Assert.That(leases.Count).IsEqualTo(2);
        await Assert.That(ReceivesOn(rig, deadLetters).Single().VisibilityTimeout).IsEqualTo(300);
        await Assert.That(rig.Broker.Messages(deadLetters).All(static message => message.InFlight)).IsTrue();
        await Assert.That(leases.Select(static lease => lease.Message.Delivery.MessageId).Order())
            .IsEquivalentTo(["m-1", "m-2"], CollectionOrdering.Matching);
        await Assert.That(leases.All(static lease => lease.Message.Reason == "Permanent: ValidationError" && lease.Message.ErrorType == "ValidationError")).IsTrue();
        await Assert.That(leases.All(lease => lease.Message.OriginalQueue == queue)).IsTrue();
    }

    [Test]
    public async Task Take_only_what_it_is_asked_for_and_lease_nothing_else()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 5);

        var leases = await TakeAsync(rig, queue, 2);

        await Assert.That(leases.Count).IsEqualTo(2);
        await Assert.That(rig.Broker.Messages(deadLetters).Count(static message => message.InFlight)).IsEqualTo(2);
        await Assert.That(rig.Broker.Messages(deadLetters).Count(static message => message.ReceiveCount == 0)).IsEqualTo(3);
    }

    [Test]
    public async Task Settle_a_lease_once_and_refuse_every_later_attempt()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 2);
        var leases = await TakeAsync(rig, queue, 2);
        var removed = leases.Single(static lease => lease.Message.Delivery.MessageId == "m-1" || lease.Message.Delivery.Body.Span.SequenceEqual("m-1"u8));
        var released = leases.Single(lease => lease != removed);

        await Assert.That((await removed.RemoveAsync(CancellationToken.None)).IsSuccess).IsTrue();
        await Assert.That((await released.ReleaseAsync(CancellationToken.None)).IsSuccess).IsTrue();

        foreach (var error in new[]
        {
            ErrorOf(await removed.RemoveAsync(CancellationToken.None)),
            ErrorOf(await removed.ReleaseAsync(CancellationToken.None)),
            ErrorOf(await released.RemoveAsync(CancellationToken.None)),
            ErrorOf(await released.ReleaseAsync(CancellationToken.None)),
        })
        {
            await Assert.That(error).IsTypeOf<ConflictError>();
            await Assert.That(error.Code).IsEqualTo("LEASE_SETTLED");
        }

        await Assert.That(rig.Broker.Count("DeleteMessage")).IsEqualTo(1);
        await Assert.That(rig.Broker.Count("ChangeMessageVisibility")).IsEqualTo(1);
        var left = rig.Broker.Messages(deadLetters).Single();
        await Assert.That(left.Visible).IsTrue();
        await Assert.That(left.Body).IsNotEqualTo(Encoding.UTF8.GetString(removed.Message.Delivery.Body.Span));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Keep_a_lease_open_when_the_broker_fails_and_let_a_retry_settle_it(bool remove)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        rig.Broker.Fail(remove ? "DeleteMessage" : "ChangeMessageVisibility", () => Rig.ServiceError("InternalError"), times: 1);

        var failed = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        var error = ErrorOf(failed);
        await Assert.That(error).IsTypeOf<ExternalServiceError>();
        await Assert.That(error.Code).IsEqualTo("InternalError");
        await Assert.That(error.Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Broker.Messages(deadLetters).Count).IsEqualTo(1);

        var retried = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        await Assert.That(retried.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Messages(deadLetters).Count).IsEqualTo(remove ? 0 : 1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Keep_a_lease_open_when_something_other_than_the_caller_cuts_the_settling_short(bool remove)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        rig.Broker.Fail(remove ? "DeleteMessage" : "ChangeMessageVisibility", Unrequested, times: 1);

        var failed = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        await Assert.That(ErrorOf(failed).Code).IsEqualTo("TIMEOUT");
        await Assert.That(rig.Broker.Messages(deadLetters).Count).IsEqualTo(1);

        var retried = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        await Assert.That(retried.IsSuccess).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Let_the_cancellation_of_the_caller_end_the_settling_of_a_lease_and_leave_it_open(bool remove)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        Task call = remove ? lease.RemoveAsync(cancel.Token) : lease.ReleaseAsync(cancel.Token);

        await Assert.That(await CancelledAsync(call)).IsTrue();
        await Assert.That(rig.Broker.Messages(deadLetters).Count).IsEqualTo(1);
        var retried = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);
        await Assert.That(retried.IsSuccess).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Say_that_a_lease_expired_when_the_broker_no_longer_knows_its_receipt(bool remove)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        rig.Broker.Fail(
            remove ? "DeleteMessage" : "ChangeMessageVisibility", () => new ReceiptHandleIsInvalidException("The input receipt handle is invalid."));

        var result = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        var error = ErrorOf(result);
        await Assert.That(error).IsTypeOf<ConflictError>();
        await Assert.That(error.Code).IsEqualTo("LEASE_EXPIRED");
    }

    [Test]
    public async Task Never_remove_a_message_another_receiver_holds_when_its_lease_ran_out()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        var url = rig.Broker.Url(deadLetters);

        // The lease ran out unnoticed and somebody else received the message, which gave it a new receipt.
        await rig.Broker.Client.ChangeMessageVisibilityAsync(
            new ChangeMessageVisibilityRequest { QueueUrl = url, ReceiptHandle = rig.Broker.Messages(deadLetters).Single().Receipt, VisibilityTimeout = 0 },
            CancellationToken.None);
        var other = await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = url, MaxNumberOfMessages = 1, VisibilityTimeout = 60 }, CancellationToken.None);

        var removed = await lease.RemoveAsync(CancellationToken.None);

        await Assert.That(other.Messages.Count).IsEqualTo(1);
        var error = ErrorOf(removed);
        await Assert.That(error).IsTypeOf<ConflictError>();
        await Assert.That(error.Code).IsEqualTo("LEASE_EXPIRED");
        await Assert.That(rig.Broker.Messages(deadLetters).Single().InFlight).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Refuse_to_settle_a_lease_whose_hold_ran_out_without_asking_SQS_to_settle_it(bool remove)
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        await Poll.SettleAsync();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"));

        // No extension got through, so the broker hid the message for 60 seconds and no longer.
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(70), Period);
        var result = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        var error = ErrorOf(result);
        await Assert.That(error).IsTypeOf<ConflictError>();
        await Assert.That(error.Code).IsEqualTo("LEASE_EXPIRED");
        await Assert.That(rig.Broker.Count(remove ? "DeleteMessage" : "ChangeMessageVisibility")).IsEqualTo(0);
    }

    [Test]
    public async Task Never_report_a_removal_that_a_standard_queue_ignored_because_the_lease_had_run_out()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        rig.Broker.AcceptStaleReceipts = true;
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        await Poll.SettleAsync();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"));
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(70), Period);

        // Somebody else received the message when its hiding ran out. The service answers the old handle with success and keeps the message.
        var other = await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = rig.Broker.Url(deadLetters), MaxNumberOfMessages = 1, VisibilityTimeout = 600 }, CancellationToken.None);
        var removed = await lease.RemoveAsync(CancellationToken.None);

        await Assert.That(other.Messages.Count).IsEqualTo(1);
        await Assert.That(ErrorOf(removed).Code).IsEqualTo("LEASE_EXPIRED");
        await Assert.That(rig.Broker.Messages(deadLetters).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Settle_a_lease_whose_first_extension_failed_when_a_later_one_renewed_the_hold()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        await Poll.SettleAsync();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"), times: 1);

        // The receive hid the message for 60 seconds: only the extensions after the failed one carry the hold past that.
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(100), Period);
        var removed = await lease.RemoveAsync(CancellationToken.None);

        await Assert.That(removed.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Messages(deadLetters)).IsEmpty();
    }

    [Test]
    public async Task Count_the_renewal_of_a_lease_from_the_moment_the_request_was_sent()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        await Poll.SettleAsync();
        var gate = rig.Broker.Hold("ChangeMessageVisibilityBatch", Extends);
        rig.Clock!.Advance(Period);
        await Poll.UntilAsync(() => gate.Entered == 1, "the first extension to be sent");
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"), when: Extends);

        // The answer comes 30 seconds after the request went out, which says nothing about when the broker took it.
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        gate.Release();
        await Poll.SettleAsync();
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15));
        var removed = await lease.RemoveAsync(CancellationToken.None);

        await Assert.That(ErrorOf(removed).Code).IsEqualTo("LEASE_EXPIRED");
        await Assert.That(rig.Broker.Count("DeleteMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Stop_extending_a_lease_whose_hold_ran_out_and_say_so_once()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        await TakeAsync(rig, queue, 1);
        await Poll.SettleAsync();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"));

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(100), Period);

        // The extensions at 20, 40 and 60 seconds failed: the hold ended at 59 seconds and nothing more was asked for a handle that is stale.
        await Assert.That(rig.Broker.Requests<ChangeMessageVisibilityBatchRequest>("ChangeMessageVisibilityBatch").Count(static request => request.Entries.Count > 0))
            .IsLessThanOrEqualTo(3);
        await Assert.That(rig.Logged(723).Count(static entry => entry.Message.Contains("LEASE_EXPIRED"))).IsEqualTo(1);
        await Assert.That(rig.Logged(723).Single(static entry => entry.Message.Contains("LEASE_EXPIRED")).Message).Contains(deadLetters);
    }

    [Test]
    public async Task Give_back_only_the_leases_whose_hold_has_not_run_out_when_the_transport_is_disposed()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 2);
        await TakeAsync(rig, queue, 1);
        await Poll.SettleAsync();

        // The keeper is stuck in an extension that is never answered, so nothing renews a hold.
        var stuck = rig.Broker.Hold("ChangeMessageVisibilityBatch", Extends);
        rig.Clock!.Advance(Period);
        await Poll.UntilAsync(() => stuck.Entered == 1, "the extension to be sent");
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        await TakeAsync(rig, queue, 1);
        rig.Clock.Advance(TimeSpan.FromSeconds(15));
        var held = rig.Broker.Messages(deadLetters).Single(static message => message.InFlight);

        await rig.Transport.DisposeAsync();

        var back = VisibilityOn(rig, deadLetters).Single(static request => request.Entries.All(static entry => entry.VisibilityTimeout == 0));
        await Assert.That(back.Entries.Select(static entry => entry.ReceiptHandle)).IsEquivalentTo([held.Receipt!]);
    }

    [Test]
    public async Task Give_back_only_what_a_slow_peek_still_knows_to_hide_and_leave_the_rest_to_run_out()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 15);

        // The first receive is answered 29.5 seconds after it was sent, and a peek hides what it receives for 30.
        var slow = rig.Broker.Hold("ReceiveMessage", static request => ((ReceiveMessageRequest)request).MaxNumberOfMessages == 10);
        var peek = rig.Transport.PeekDeadLettersAsync(queue, 15, CancellationToken.None);
        await Poll.UntilAsync(() => slow.Entered == 1, "the first receive to be sent");
        rig.Clock!.Advance(TimeSpan.FromMilliseconds(29_500));
        slow.Release();
        var peeked = Value(await Finish(rig, peek));

        await Assert.That(peeked.Count).IsEqualTo(15);
        var back = VisibilityOn(rig, deadLetters).Single();
        await Assert.That(back.Entries.Count).IsEqualTo(5);
        await Assert.That(rig.Broker.Messages(deadLetters).Count(static message => message.InFlight)).IsEqualTo(10);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Say_that_a_lease_expired_when_the_service_answers_that_the_receipt_handle_has_expired(bool remove)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        rig.Broker.Fail(
            remove ? "DeleteMessage" : "ChangeMessageVisibility",
            () => new AmazonSQSException(
                "Value AQEBwJnKyrHigUMZj6rYigCgxlaS3SLy0a for parameter ReceiptHandle is invalid. Reason: The receipt handle has expired.",
                ErrorType.Sender,
                "InvalidParameterValue",
                "request-1",
                HttpStatusCode.BadRequest));

        var result = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        var error = ErrorOf(result);
        await Assert.That(error).IsTypeOf<ConflictError>();
        await Assert.That(error.Code).IsEqualTo("LEASE_EXPIRED");
        await Assert.That(error.Message).DoesNotContain("AQEB");
    }

    [Test]
    public async Task Extend_the_open_leases_every_third_of_the_lease_and_stop_once_they_are_all_settled()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 2);
        var leases = await TakeAsync(rig, queue, 2);
        await Poll.SettleAsync();

        await TickAsync(rig, deadLetters, 1);

        var first = ExtensionsOn(rig, deadLetters).Single();
        await Assert.That(first.Entries.Count).IsEqualTo(2);
        await Assert.That(first.Entries.All(static entry => entry.VisibilityTimeout == 60)).IsTrue();
        await Assert.That(first.Entries.Select(static entry => entry.ReceiptHandle))
            .IsEquivalentTo(rig.Broker.Messages(deadLetters).Select(static message => message.Receipt!));

        await TickAsync(rig, deadLetters, 2);
        foreach (var lease in leases)
            await lease.RemoveAsync(CancellationToken.None);

        rig.Clock!.Advance(Period);
        await Poll.SettleAsync();
        await Assert.That(ExtensionsOn(rig, deadLetters).Count).IsEqualTo(2);

        // The next lease starts the keeper again.
        rig.Broker.Inject(deadLetters, "m-3", Marked(queue));
        await TakeAsync(rig, queue, 1);
        await Poll.SettleAsync();
        await TickAsync(rig, deadLetters, 3);

        await Assert.That(ExtensionsOn(rig, deadLetters).Last().Entries.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Stop_extending_a_lease_at_the_maximum_and_say_so()
    {
        await using var rig = Leasing(TimeSpan.FromSeconds(100));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        await TakeAsync(rig, queue, 1);
        await Poll.SettleAsync();

        for (var tick = 1; tick <= 4; tick++)
            await TickAsync(rig, deadLetters, tick);

        await Assert.That(rig.Logged(723)).IsEmpty();
        rig.Clock!.Advance(Period);
        await Poll.UntilAsync(() => rig.Logged(723).Count == 1, "the lease to be dropped at its maximum");

        await Assert.That(rig.Logged(723).Single().Message).Contains("LEASE_TOO_LONG");
        await Assert.That(rig.Logged(723).Single().Message).Contains(deadLetters);
        rig.Clock.Advance(Period);
        await Poll.SettleAsync();
        await Assert.That(ExtensionsOn(rig, deadLetters).Count).IsEqualTo(4);

        // The last extension, at 80 seconds, hid the message until 140 seconds.
        await Assert.That(rig.Broker.Messages(deadLetters).Single().InFlight).IsTrue();
        rig.Clock.Advance(TimeSpan.FromSeconds(41));
        await Assert.That(rig.Broker.Messages(deadLetters).Single().Visible).IsTrue();
    }

    [Test]
    public async Task Forget_a_lease_whose_receipt_the_broker_rejects_and_say_so_once()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        await TakeAsync(rig, queue, 1);
        await Poll.SettleAsync();
        var url = rig.Broker.Url(deadLetters);
        await rig.Broker.Client.ChangeMessageVisibilityAsync(
            new ChangeMessageVisibilityRequest { QueueUrl = url, ReceiptHandle = rig.Broker.Messages(deadLetters).Single().Receipt, VisibilityTimeout = 0 },
            CancellationToken.None);
        await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = url, MaxNumberOfMessages = 1, VisibilityTimeout = 600 }, CancellationToken.None);

        await TickAsync(rig, deadLetters, 1);
        await Poll.UntilAsync(() => rig.Logged(723).Count == 1, "the lost lease to be logged");
        rig.Clock!.Advance(Period);
        await Poll.SettleAsync();
        rig.Clock.Advance(Period);
        await Poll.SettleAsync();

        await Assert.That(rig.Logged(723).Single().Message).Contains("ReceiptHandleIsInvalid");
        await Assert.That(rig.Logged(723).Count).IsEqualTo(1);
        await Assert.That(ExtensionsOn(rig, deadLetters).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Keep_a_lease_when_an_extension_fails_for_a_reason_that_may_pass_and_extend_it_at_the_next_chance()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var received = rig.Clock!.GetUtcNow();
        await TakeAsync(rig, queue, 1);
        await Poll.SettleAsync();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"), times: 1);

        await TickAsync(rig, deadLetters, 1);
        await Poll.UntilAsync(() => rig.Logged(723).Count == 1, "the failed extension to be logged");
        await Assert.That(rig.Logged(723).Single().Message).Contains("InternalError");
        await Assert.That(rig.Logged(723).Single().Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Broker.Messages(deadLetters).Single().VisibleAt).IsEqualTo(received.AddSeconds(60));

        await TickAsync(rig, deadLetters, 2);

        await Poll.UntilAsync(() => rig.Broker.Messages(deadLetters).Single().VisibleAt == received.AddSeconds(100), "the second extension to reach the broker");
        await Assert.That(rig.Logged(723).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Keep_extending_the_leases_after_a_call_was_cut_short_by_something_other_than_the_caller()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var received = rig.Clock!.GetUtcNow();
        await TakeAsync(rig, queue, 1);
        await Poll.SettleAsync();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", Unrequested, times: 1);

        await TickAsync(rig, deadLetters, 1);
        await Poll.UntilAsync(() => rig.Logged(723).Count == 1, "the cut short extension to be logged");
        await Assert.That(rig.Logged(723).Single().Message).Contains("TIMEOUT");

        await TickAsync(rig, deadLetters, 2);

        await Poll.UntilAsync(() => rig.Broker.Messages(deadLetters).Single().VisibleAt == received.AddSeconds(100), "the second extension to reach the broker");
    }

    [Test]
    public async Task Give_the_open_leases_back_at_once_when_the_transport_is_disposed()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 3);
        var leases = await TakeAsync(rig, queue, 3);
        await Poll.SettleAsync();

        await rig.Transport.DisposeAsync();

        await Assert.That(leases.Count).IsEqualTo(3);
        await Assert.That(rig.Broker.Messages(deadLetters).All(static message => message.Visible && !message.InFlight)).IsTrue();
        var back = VisibilityOn(rig, deadLetters).Single();
        await Assert.That(back.Entries.Count).IsEqualTo(3);
        await Assert.That(back.Entries.All(static entry => entry.VisibilityTimeout == 0)).IsTrue();

        var calls = rig.Broker.Count("ChangeMessageVisibilityBatch");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(60), Period);
        await Assert.That(rig.Broker.Count("ChangeMessageVisibilityBatch")).IsEqualTo(calls);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Refuse_to_settle_a_lease_the_transport_gave_back_when_it_was_disposed(bool remove)
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        rig.Broker.AcceptStaleReceipts = true;
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        await Poll.SettleAsync();

        await rig.Transport.DisposeAsync();

        // The message is visible again and somebody else received it. The old handle is stale, and a standard queue answers it with success.
        var other = await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = rig.Broker.Url(deadLetters), MaxNumberOfMessages = 1, VisibilityTimeout = 600 }, CancellationToken.None);
        var result = remove ? await lease.RemoveAsync(CancellationToken.None) : await lease.ReleaseAsync(CancellationToken.None);

        await Assert.That(other.Messages.Count).IsEqualTo(1);
        await Assert.That(ErrorOf(result).Code).IsEqualTo("LEASE_EXPIRED");
        await Assert.That(rig.Broker.Count(remove ? "DeleteMessage" : "ChangeMessageVisibility")).IsEqualTo(0);
        await Assert.That(rig.Broker.Messages(deadLetters).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Give_back_what_a_take_received_and_refuse_it_when_the_transport_is_disposed_while_the_take_is_receiving()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var url = rig.Broker.Url(deadLetters);

        // The take received the message and is polling for more when the transport goes away.
        var receives = 0;
        var polling = rig.Broker.Hold("ReceiveMessage", request => ((ReceiveMessageRequest)request).QueueUrl == url && Interlocked.Increment(ref receives) == 2);
        var take = rig.Transport.ReceiveDeadLettersAsync(queue, 5, CancellationToken.None);
        await Poll.UntilAsync(() => polling.Entered == 1, "the take to poll for more");
        await rig.Transport.DisposeAsync();
        polling.Release();
        var result = await Finish(rig, take);

        var error = ErrorOf(result);
        await Assert.That(error).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(error.Code).IsEqualTo(SqsErrors.Disposed);
        await Assert.That(rig.Broker.Messages(deadLetters).Single().InFlight).IsFalse();
    }

    [Test]
    public async Task Refuse_to_lease_dead_letters_once_the_transport_is_disposed()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        await rig.Transport.DisposeAsync();

        var result = await rig.Transport.ReceiveDeadLettersAsync(queue, 1, CancellationToken.None);

        await Assert.That(ErrorOf(result).Code).IsEqualTo(SqsErrors.Disposed);
        await Assert.That(ReceivesOn(rig, deadLetters)).IsEmpty();
        await Assert.That(rig.Broker.Messages(deadLetters).Single().InFlight).IsFalse();
    }

    [Test]
    public async Task Never_report_a_removal_that_was_answered_after_the_hold_ran_out()
    {
        await using var rig = Leasing(TimeSpan.FromMinutes(10));
        rig.Broker.AcceptStaleReceipts = true;
        var queue = rig.Queue();
        var deadLetters = Fill(rig, queue, 1);
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        await Poll.SettleAsync();
        rig.Broker.Fail("ChangeMessageVisibilityBatch", () => Rig.ServiceError("InternalError"));

        // The removal goes out a second before the hold ends: nothing renewed it, so the broker hid the message for 60 seconds.
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(40), Period);
        rig.Clock!.Advance(TimeSpan.FromSeconds(18));
        var onItsWay = rig.Broker.Hold("DeleteMessage");
        var removal = lease.RemoveAsync(CancellationToken.None);
        await Poll.UntilAsync(() => onItsWay.Entered == 1, "the removal to be sent");

        // The hold runs out while the call is on its way and somebody else receives the message, so the service takes the call with a stale handle.
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        var other = await rig.Broker.Client.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = rig.Broker.Url(deadLetters), MaxNumberOfMessages = 1, VisibilityTimeout = 600 }, CancellationToken.None);
        onItsWay.Release();
        var removed = await removal;

        await Assert.That(other.Messages.Count).IsEqualTo(1);
        await Assert.That(ErrorOf(removed).Code).IsEqualTo("LEASE_EXPIRED");
        await Assert.That(rig.Broker.Messages(deadLetters).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Take_at_most_ten_messages_of_a_group_per_pass_from_a_FIFO_dead_letter_queue()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        var deadLetters = Fill(rig, queue, 15, fifo: true);

        var first = await TakeAsync(rig, queue, 15);

        await Assert.That(first.Select(static lease => Encoding.UTF8.GetString(lease.Message.Delivery.Body.Span)).Order())
            .IsEquivalentTo(Enumerable.Range(1, 10).Select(static i => $"m-{i}").Order(), CollectionOrdering.Matching);
        await Assert.That(ReceivesOn(rig, deadLetters).All(static request => request.ReceiveRequestAttemptId is { Length: > 0 })).IsTrue();
        foreach (var lease in first)
            await lease.RemoveAsync(CancellationToken.None);

        var second = await TakeAsync(rig, queue, 15);

        await Assert.That(second.Select(static lease => Encoding.UTF8.GetString(lease.Message.Delivery.Body.Span)).Order())
            .IsEquivalentTo(Enumerable.Range(11, 5).Select(static i => $"m-{i}").Order(), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Replay_a_dead_letter_of_a_FIFO_queue_inside_the_deduplication_window_and_deliver_it_again()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        var deadLetters = Rig.DeadLettersOf(queue);
        var poison = new Recorder((_, _, _) => Task.FromResult<Disposition>(Rig.Poison()));
        var consumer = await rig.StartAsync(Rig.Endpoint(queue, ordered: true), poison.Processor);
        await rig.SendAsync(queue, "m-1", "k");
        await Poll.UntilAsync(
            () => rig.Broker.Messages(deadLetters).Count == 1 && rig.Broker.Messages(queue).Count == 0, "the message to be dead-lettered and gone from its queue");
        await consumer.StopAsync(CancellationToken.None);

        // What the operations API does: send the message to the queue it came from with one more replay, then remove the lease.
        var lease = (await TakeAsync(rig, queue, 1)).Single();
        var dead = lease.Message;
        var replay = new OutboundMessage
        {
            Destination = dead.OriginalQueue,
            MessageId = dead.Delivery.MessageId,
            Type = dead.Delivery.Type,
            CorrelationId = dead.Delivery.CorrelationId,
            ContentType = dead.Delivery.ContentType ?? "application/json",
            Body = dead.Delivery.Body,
            Headers = new Dictionary<string, string>(dead.Delivery.Headers) { [MessagingHeaders.ReplayCount] = "1" },
            OrderingKey = dead.Delivery.OrderingKey,
        };
        await Assert.That((await rig.Transport.SendAsync(replay, CancellationToken.None)).IsSuccess).IsTrue();
        await Assert.That((await lease.RemoveAsync(CancellationToken.None)).IsSuccess).IsTrue();

        await Assert.That(rig.Broker.Messages(deadLetters)).IsEmpty();
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(1);
        var again = new Recorder();
        await using var second = await rig.StartAsync(Rig.Endpoint(queue, ordered: true), again.Processor);
        var delivery = await again.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(delivery.OrderingKey).IsEqualTo("k");
        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(1);
        await Assert.That(delivery.Headers[MessagingHeaders.ReplayCount]).IsEqualTo("1");
    }
}
