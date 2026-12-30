using System.Globalization;
using System.Net;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using DarkPeak.Functional.Messaging.Contracts;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsSettlementShould
{
    private const int SizeLimit = 4096;

    private static Recorder Answering(params Disposition[] answers) =>
        new((_, call, _) => Task.FromResult(answers[Math.Min(call, answers.Length) - 1]));

    private static int MarkerSize(string marker) =>
        SqsEnvelope.SizeOf(string.Empty, new Dictionary<string, MessageAttributeValue> { [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(marker) });

    private static DeadLetter Poison(string message = "title is empty") =>
        new("Permanent: ValidationError", new ValidationError { Message = message });

    private static string DeadLettersOf(string queue) =>
        queue.EndsWith(".fifo", StringComparison.Ordinal) ? queue[..^".fifo".Length] + "-dead-letter.fifo" : queue + "-dead-letter";

    private static AmazonSQSException ServiceError(string code, HttpStatusCode status = HttpStatusCode.InternalServerError) =>
        new("The service said something about https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue", ErrorType.Receiver, code, "request-1", status);

    private static IReadOnlyList<LogEntry> Logged(Rig rig, int eventId) => [.. rig.Logs.Entries.Where(entry => entry.EventId.Id == eventId)];

    private static IReadOnlyList<int> VisibilityChanges(Rig rig) =>
    [
        .. rig.Broker.Requests<ChangeMessageVisibilityBatchRequest>("ChangeMessageVisibilityBatch")
            .SelectMany(static request => request.Entries)
            .Select(static entry => entry.VisibilityTimeout ?? -1),
    ];

    [Test]
    public async Task Delete_an_acknowledged_message_with_one_batch_call()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = Answering(new Acknowledge());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the message to be deleted");
        var delete = rig.Broker.Requests<DeleteMessageBatchRequest>("DeleteMessageBatch").Single();
        await Assert.That(delete.QueueUrl).IsEqualTo(rig.Broker.Url(queue));
        await Assert.That(delete.Entries.Count).IsEqualTo(1);
        await Assert.That(rig.Broker.Count("DeleteMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Leave_a_message_on_the_queue_until_it_is_settled()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);

        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();
        await Poll.SettleAsync();

        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
        await Assert.That(rig.Broker.Count("DeleteMessageBatch")).IsEqualTo(0);

        script.Answer("m-1");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the delete after the answer");
    }

    [Test]
    public async Task Hand_a_redelivered_message_back_with_a_visibility_change_and_never_publish_it_again()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = Answering(new Redeliver(null), new Redeliver(TimeSpan.Zero), new Acknowledge());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await recorder.SeenAsync(3);

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the third delivery to be deleted");
        await Assert.That(recorder.Seen.Select(static delivery => delivery.DeliveryAttempt)).IsEquivalentTo([1, 2, 3], CollectionOrdering.Matching);
        await Assert.That(recorder.Ids.Distinct().Single()).IsEqualTo("m-1");
        await Assert.That(VisibilityChanges(rig)).IsEquivalentTo([0, 0], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(1);
        await Assert.That(rig.Broker.Count("SendMessageBatch")).IsEqualTo(0);
    }

    [Test]
    public async Task Honour_the_delay_of_a_redelivery_in_whole_seconds_rounded_up()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var recorder = Answering(new Redeliver(TimeSpan.FromMilliseconds(2500)), new Acknowledge());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();
        await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") == 1, "the visibility change");

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(250));
        var tooEarly = await recorder.ArrivesAsync();
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(250));
        var second = await recorder.NextAsync();

        await Assert.That(VisibilityChanges(rig).First()).IsEqualTo(3);
        await Assert.That(tooEarly).IsFalse();
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
    }

    [Test]
    public async Task Never_ask_for_more_than_the_twelve_hour_limit_allows()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var recorder = Answering(new Redeliver(TimeSpan.FromHours(13)));
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();

        await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") == 1, "the visibility change");
        await Assert.That(VisibilityChanges(rig).Single()).IsEqualTo(43199);
    }

    [Test]
    public async Task Take_the_time_a_message_has_been_held_off_the_twelve_hours_it_may_still_wait()
    {
        await using var rig = Rig.Create(options => options.VisibilityTimeout = TimeSpan.FromHours(1), fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();
        for (var tick = 1; tick <= 3; tick++)
        {
            await rig.Clock!.AdvanceAsync(TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(20));
            await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") == tick, $"heartbeat {tick} of the first hour");
        }

        script.Answer("m-1", new Redeliver(TimeSpan.FromHours(12)));

        await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") == 4, "the visibility change that hands the message back");
        await Assert.That(VisibilityChanges(rig).Last()).IsEqualTo(39599);
    }

    [Test]
    public async Task Hand_a_message_back_after_a_second_when_the_processor_throws_and_log_what_kind_of_exception_it_was()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var recorder = new Recorder((_, call, _) =>
            call == 1
                ? throw new InvalidOperationException("card 4111-1111-1111-1111 was declined")
                : Task.FromResult<Disposition>(new Acknowledge()));

        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();
        await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") == 1, "the visibility change");

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(250));
        var second = await recorder.NextAsync();

        await Assert.That(VisibilityChanges(rig).Single()).IsEqualTo(1);
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        var failure = Logged(rig, 712).Single();
        await Assert.That(failure.Message).Contains("InvalidOperationException");
        await Assert.That(failure.Message).Contains("m-1");
        await Assert.That(failure.Message).DoesNotContain("4111-1111-1111-1111");
        await Assert.That(failure.Exception).IsNull();
    }

    [Test]
    public async Task Handle_a_processor_that_returns_a_faulted_task_like_one_that_throws()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = new Recorder((_, _, _) => Task.FromException<Disposition>(new TimeoutException("slow")));
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();

        await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") >= 1, "the message to be handed back");
        await Assert.That(VisibilityChanges(rig).First()).IsEqualTo(1);
        await Assert.That(Logged(rig, 712).First().Message).Contains("TimeoutException");
        await Assert.That(rig.Broker.Count("DeleteMessageBatch")).IsEqualTo(0);
    }

    [Test]
    public async Task Hand_a_message_back_when_the_processor_answers_nothing()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = new Recorder((_, _, _) => Task.FromResult<Disposition>(null!));
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();

        await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") >= 1, "the message to be handed back");
        await Assert.That(VisibilityChanges(rig).First()).IsEqualTo(1);
        await Assert.That(Logged(rig, 712).First().Message).Contains("NullDisposition");
        await Assert.That(rig.Broker.Count("DeleteMessageBatch")).IsEqualTo(0);
    }

    [Test]
    public async Task Copy_a_dead_letter_to_the_dead_letter_queue_before_it_deletes_the_original()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = Answering(Poison());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the original to be deleted");
        await Assert.That(rig.Broker.Messages(DeadLettersOf(queue)).Count).IsEqualTo(1);
        var deadLetterUrl = rig.Broker.Url(DeadLettersOf(queue));
        var calls = rig.Broker.Calls;
        var copy = calls.Single(call => call.Method == "SendMessage" && ((SendMessageRequest)call.Request).QueueUrl == deadLetterUrl);
        var delete = calls.Single(call => call.Method == "DeleteMessageBatch");
        await Assert.That(copy.Index).IsLessThan(delete.Index);
    }

    [Test]
    public async Task Keep_the_body_and_headers_of_a_dead_letter_and_say_why_it_is_one()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = Answering(Poison("title is empty"));
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.Transport.SendAsync(
            ContractSupport.Message(queue, "m-1") with { Headers = new Dictionary<string, string> { ["x-tenant"] = "acme" }, CorrelationId = "c-1" },
            CancellationToken.None);

        await Poll.UntilAsync(() => rig.Broker.Messages(DeadLettersOf(queue)).Count == 1, "the dead letter");

        var original = rig.Broker.Requests<SendMessageRequest>("SendMessage").First();
        var copy = rig.Broker.Messages(DeadLettersOf(queue)).Single();
        await Assert.That(copy.Body).IsEqualTo(original.MessageBody);
        await Assert.That(copy.Attributes[SqsEnvelope.HeadersAttribute].StringValue).IsEqualTo(original.MessageAttributes[SqsEnvelope.HeadersAttribute].StringValue);
        var info = SqsEnvelope.ReadDeadLetter(new Message { MessageAttributes = copy.Attributes.ToDictionary(static pair => pair.Key, static pair => pair.Value) });
        await Assert.That(info).IsNotNull();
        await Assert.That(info!.Reason).IsEqualTo("Permanent: ValidationError");
        await Assert.That(info.ErrorType).IsEqualTo("ValidationError");
        await Assert.That(info.ErrorMessage).IsEqualTo("title is empty");
        await Assert.That(info.OriginalQueue).IsEqualTo(queue);
        await Assert.That(info.Attempt).IsEqualTo(1);
    }

    [Test]
    [Arguments("plain", "ExternalServiceError", "the gateway answered 502")]
    [Arguments("permanent", "ValidationError", "title is empty")]
    [Arguments("transient", "ExternalServiceError", "the gateway answered 502")]
    [Arguments("nested", "ExternalServiceError", "the gateway answered 502")]
    public async Task Name_the_failure_underneath_the_transient_and_permanent_wrappers_in_the_dead_letter_marker(string wrapping, string type, string message)
    {
        Error cause = type == nameof(ValidationError) ? new ValidationError { Message = message } : new ExternalServiceError { Message = message };
        Error error = wrapping switch
        {
            "permanent" => cause.AsPermanent(),
            "transient" => cause.AsTransient(TimeSpan.FromSeconds(5)),
            "nested" => cause.AsTransient().AsPermanent(),
            _ => cause,
        };

        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = Answering(new DeadLetter("MaxDeliveryAttempts", error));
        await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.SendAsync(queue, "m-1");
        await Poll.UntilAsync(() => rig.Broker.Messages(Rig.DeadLettersOf(queue)).Count == 1, "the dead letter");

        var info = SqsEnvelope.ReadDeadLetter(new Message { MessageAttributes = rig.Broker.Messages(Rig.DeadLettersOf(queue)).Single().Attributes.ToDictionary() })!;
        await Assert.That(info.ErrorType).IsEqualTo(type);
        await Assert.That(info.ErrorMessage).IsEqualTo(message);
        await Assert.That(info.Reason).IsEqualTo("MaxDeliveryAttempts");
    }

    [Test]
    public async Task Say_nothing_in_the_dead_letter_marker_of_an_unexpected_exception_beyond_that_it_was_one()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var secret = new InternalError
        {
            Message = "NpgsqlException: password authentication failed for user admin at 10.0.0.12",
            Code = "DB_DOWN",
            ExceptionType = "NpgsqlException",
            Metadata = new Dictionary<string, object> { ["StackTrace"] = "at Orders.Save() in C:\\src\\Orders.cs:line 41" },
        };

        var recorder = Answering(new DeadLetter("MaxDeliveryAttempts", secret.AsTransient()));
        await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.SendAsync(queue, "m-1");
        await Poll.UntilAsync(() => rig.Broker.Messages(Rig.DeadLettersOf(queue)).Count == 1, "the dead letter");

        var copy = rig.Broker.Messages(Rig.DeadLettersOf(queue)).Single();
        var marker = copy.Attributes[SqsEnvelope.DeadLetterAttribute].StringValue;
        var info = SqsEnvelope.ReadDeadLetter(new Message { MessageAttributes = copy.Attributes.ToDictionary() })!;
        await Assert.That(info.ErrorType).IsEqualTo("InternalError");
        await Assert.That(info.ErrorMessage).IsEqualTo("The request could not be processed.");
        await Assert.That(marker).DoesNotContain("password");
        await Assert.That(marker).DoesNotContain("10.0.0.12");
        await Assert.That(marker).DoesNotContain("Orders.cs");
    }

    [Test]
    public async Task Leave_the_original_on_the_queue_when_the_copy_cannot_be_confirmed_and_dead_letter_it_when_it_comes_back()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var deadLetterUrl = rig.Broker.Url(DeadLettersOf(queue));
        rig.Broker.Fail("SendMessage", () => ServiceError("InternalError"), times: 3, when: request => request is SendMessageRequest { QueueUrl: var url } && url == deadLetterUrl);
        var recorder = Answering(Poison());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();
        await Poll.UntilAsync(() => Logged(rig, 707).Count == 1, "the failed copy to be logged");

        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(1);
        await Assert.That(rig.Broker.Messages(DeadLettersOf(queue)).Count).IsEqualTo(0);
        await Assert.That(rig.Broker.Count("DeleteMessageBatch")).IsEqualTo(0);
        await Assert.That(Logged(rig, 707).Single().Message).Contains("InternalError");

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(1));
        var second = await recorder.NextAsync();

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the original to be deleted once the copy is confirmed");
        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Assert.That(rig.Broker.Messages(DeadLettersOf(queue)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Try_a_copy_three_times_before_it_gives_up()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var deadLetterUrl = rig.Broker.Url(DeadLettersOf(queue));
        rig.Broker.Fail("SendMessage", () => ServiceError("InternalError"), times: 2, when: request => request is SendMessageRequest { QueueUrl: var url } && url == deadLetterUrl);
        var recorder = Answering(Poison());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the original to be deleted after the third copy");
        await Assert.That(rig.Broker.Requests<SendMessageRequest>("SendMessage").Count(request => request.QueueUrl == deadLetterUrl)).IsEqualTo(3);
        await Assert.That(rig.Broker.Messages(DeadLettersOf(queue)).Count).IsEqualTo(1);
        await Assert.That(Logged(rig, 707)).IsEmpty();
        await Assert.That(recorder.Seen.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Copy_a_dead_letter_of_a_FIFO_queue_into_the_same_message_group_with_a_deduplication_id_of_its_own()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        var recorder = Answering(Poison());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue, ordered: true), recorder.Processor);

        await rig.SendAsync(queue, "m-1", orderingKey: "customer-7");

        await Poll.UntilAsync(() => rig.Broker.Messages(DeadLettersOf(queue)).Count == 1, "the dead letter");
        var deadLetterUrl = rig.Broker.Url(DeadLettersOf(queue));
        var copy = rig.Broker.Requests<SendMessageRequest>("SendMessage").Single(request => request.QueueUrl == deadLetterUrl);
        await Assert.That(copy.MessageGroupId).IsEqualTo("customer-7");
        await Assert.That(copy.MessageDeduplicationId).IsEqualTo("m-1:dead-letter:0");
        await Assert.That(copy.DelaySeconds).IsNull();
    }

    [Test]
    public async Task Dead_letter_a_message_that_has_all_ten_message_attributes_a_foreign_producer_may_send()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var attributes = Enumerable.Range(1, 10).ToDictionary(
            static number => $"attribute-{number}",
            static number => new MessageAttributeValue { DataType = "String", StringValue = $"value-{number}" });

        rig.Broker.Inject(queue, "a foreign message", attributes);
        var recorder = Answering(Poison());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await Poll.UntilAsync(() => rig.Broker.Messages(DeadLettersOf(queue)).Count == 1, "the dead letter");
        var copy = rig.Broker.Messages(DeadLettersOf(queue)).Single();
        await Assert.That(copy.Attributes.Count).IsEqualTo(10);
        await Assert.That(copy.Attributes.ContainsKey(SqsEnvelope.DeadLetterAttribute)).IsTrue();
        await Assert.That(copy.Body).IsEqualTo("a foreign message");
    }

    [Test]
    [Arguments("whole")]
    [Arguments("short")]
    [Arguments("none")]
    public async Task Fit_the_copy_of_a_message_close_to_the_size_limit_by_shortening_the_marker_and_then_leaving_it_out(string expected)
    {
        // A copy that SQS refuses is never confirmed, so the original would only come back and be dead-lettered again and again.
        var reason = new string('r', 200);
        var failure = new ValidationError { Message = new string('m', 150) };
        var wire = failure.Cause().ForTheWire();
        var at = DateTimeOffset.UtcNow;
        var whole = MarkerSize(SqsEnvelope.WriteDeadLetter(reason, wire.GetType().Name, wire.Message, "orders", 1, at));
        var shortened = MarkerSize(SqsEnvelope.WriteShortDeadLetter(reason, "orders", 1, at));
        var room = expected switch
        {
            "whole" => whole,
            "short" => shortened,
            _ => shortened - 1,
        };

        await using var rig = Rig.Create(options => options.MaxMessageBytes = SizeLimit);
        rig.Broker.CreateQueue("orders-dead-letter", new Dictionary<string, string> { ["MaximumMessageSize"] = SizeLimit.ToString(CultureInfo.InvariantCulture) });
        rig.Broker.CreateQueue("orders");
        var body = new string('x', SizeLimit - room);
        rig.Broker.Inject("orders", body);
        var recorder = Answering(new DeadLetter(reason, failure));
        await using var consumer = await rig.StartAsync(Rig.Endpoint("orders"), recorder.Processor);

        await Poll.UntilAsync(() => rig.Broker.Messages("orders").Count == 0, "the original to be deleted once the copy is confirmed");
        var copy = rig.Broker.Messages("orders-dead-letter").Single();
        var info = SqsEnvelope.ReadDeadLetter(new Message { MessageAttributes = copy.Attributes.ToDictionary() });
        await Assert.That(copy.Body).IsEqualTo(body);
        await Assert.That(rig.Broker.Requests<SendMessageRequest>("SendMessage").Count(request => request.QueueUrl == rig.Broker.Url("orders-dead-letter"))).IsEqualTo(1);
        await Assert.That(recorder.Seen.Count).IsEqualTo(1);
        switch (expected)
        {
            case "whole":
                await Assert.That(info!.ErrorType).IsEqualTo(wire.GetType().Name);
                await Assert.That(info.ErrorMessage).IsEqualTo(wire.Message);
                break;
            case "short":
                await Assert.That(info!.Reason).IsEqualTo(new string('r', 64));
                await Assert.That(info.ErrorType).IsNull();
                await Assert.That(info.OriginalQueue).IsEqualTo("orders");
                break;
            default:
                await Assert.That(info).IsNull();
                await Assert.That(copy.Attributes).IsEmpty();
                break;
        }
    }

    [Test]
    public async Task Keep_the_whole_marker_of_a_foreign_message_that_is_larger_than_what_the_transport_itself_sends()
    {
        // The limit is the transport's own, so a message beyond it says nothing about what the broker accepts: the copy is not shortened.
        await using var rig = Rig.Create(options => options.MaxMessageBytes = 1024);
        var queue = rig.Queue();
        rig.Broker.Inject(queue, new string('x', 3000));
        var recorder = Answering(Poison());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await Poll.UntilAsync(() => rig.Broker.Messages(DeadLettersOf(queue)).Count == 1, "the dead letter");

        var copy = rig.Broker.Messages(DeadLettersOf(queue)).Single();
        var info = SqsEnvelope.ReadDeadLetter(new Message { MessageAttributes = copy.Attributes.ToDictionary() })!;
        await Assert.That(info.ErrorMessage).IsEqualTo("title is empty");
        await Assert.That(info.ErrorType).IsEqualTo("ValidationError");
    }

    [Test]
    public async Task Dead_letter_a_message_whose_error_text_would_be_cut_in_the_middle_of_a_character()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var failure = new ValidationError { Message = new string('x', 199) + "\U0001F600" };
        var recorder = Answering(new DeadLetter("Permanent: ValidationError", failure));
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the original to be deleted once the copy is confirmed");
        var copy = rig.Broker.Messages(DeadLettersOf(queue)).Single();
        var info = SqsEnvelope.ReadDeadLetter(new Message { MessageAttributes = copy.Attributes.ToDictionary() })!;
        await Assert.That(info.ErrorMessage).IsEqualTo(new string('x', 199));
        await Assert.That(recorder.Seen.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Retry_a_delete_that_failed_once()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Fail("DeleteMessageBatch", () => ServiceError("InternalError"), times: 1);
        var recorder = Answering(new Acknowledge());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the message to be deleted by the retry");
        await Assert.That(rig.Broker.Count("DeleteMessageBatch")).IsEqualTo(2);
        await Assert.That(recorder.Seen.Count).IsEqualTo(1);
        await Assert.That(Logged(rig, 709).Single().Message).Contains("DeleteMessageBatch");
    }

    [Test]
    public async Task Give_up_on_a_delete_that_fails_twice_log_it_and_keep_consuming_while_the_message_comes_back_later()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        rig.Broker.Fail("DeleteMessageBatch", () => ServiceError("InternalError"), times: 2);
        var recorder = Answering(new Acknowledge());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.SendAsync(queue, "m-1");
        await recorder.NextAsync();
        await Poll.UntilAsync(() => rig.Broker.Count("DeleteMessageBatch") == 2, "both delete attempts");
        await Poll.UntilAsync(() => Logged(rig, 709).Count == 3, "the settlement failure to be logged");

        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(1);
        await Assert.That(Logged(rig, 709).Select(static entry => entry.Message).Last()).Contains("FAILED");

        await rig.SendAsync(queue, "m-2");
        var next = await recorder.NextAsync();
        await Assert.That(next.MessageId).IsEqualTo("m-2");

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(1));
        var again = await recorder.NextAsync();
        await Assert.That(again.MessageId).IsEqualTo("m-1");
        await Assert.That(again.DeliveryAttempt).IsEqualTo(2);
    }

    [Test]
    public async Task Not_retry_a_delete_whose_receipt_handle_is_no_longer_valid_and_leave_the_message_to_whoever_holds_it_now()
    {
        await using var rig = Rig.Create();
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

        script.Answer("m-1");

        await Poll.UntilAsync(() => Logged(rig, 709).Count == 1, "the settlement failure to be logged");
        await Assert.That(taken.Messages.Count).IsEqualTo(1);
        await Assert.That(rig.Broker.Count("DeleteMessageBatch")).IsEqualTo(1);
        await Assert.That(Logged(rig, 709).Single().Message).Contains("RECEIPT_GONE");
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Free_the_slot_of_a_message_even_when_settling_it_fails()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Fail("DeleteMessageBatch", () => ServiceError("InternalError"));
        var recorder = Answering(new Acknowledge());
        await using var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await rig.SendAsync(queue, "m-2");
        await rig.SendAsync(queue, "m-3");

        await recorder.SeenAsync(3);
        await Assert.That(recorder.Ids.Distinct().Count()).IsEqualTo(3);
    }
}
