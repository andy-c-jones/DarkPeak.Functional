using System.Net;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsSendShould
{
    private static OutboundMessage Message(string queue, string id, string? key = null) => ContractSupport.Message(queue, id, key);

    private static Task<Result<Unit, Error>> SendAsync(Rig rig, OutboundMessage message) =>
        rig.Transport.SendAsync(message, CancellationToken.None);

    private static AmazonSQSException ServiceError(string code, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        new("The service said something about https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue", ErrorType.Sender, code, "request-1", status);

    [Test]
    public async Task Send_the_envelope_and_nothing_else_to_a_standard_queue()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        await rig.SendAsync(queue, "m-1");

        var request = rig.Broker.Requests<SendMessageRequest>("SendMessage").Single();
        await Assert.That(request.QueueUrl).IsEqualTo(rig.Broker.Url(queue));
        await Assert.That(request.MessageBody).IsEqualTo("""{"id":"m-1"}""");
        await Assert.That(request.MessageAttributes.Keys.Single()).IsEqualTo(SqsEnvelope.HeadersAttribute);
        await Assert.That(request.DelaySeconds).IsNull();
        await Assert.That(request.MessageGroupId).IsNull();
        await Assert.That(request.MessageDeduplicationId).IsNull();
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Send_to_a_queue_url_without_looking_the_queue_up()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var lookups = rig.Broker.Count("GetQueueUrl");

        var sent = await SendAsync(rig, Message(rig.Broker.Url(queue), "m-1"));

        await Assert.That(sent.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Count("GetQueueUrl")).IsEqualTo(lookups);
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Look_a_queue_up_once_and_remember_it()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var lookups = rig.Broker.Count("GetQueueUrl");

        await rig.SendAsync(queue, "m-1");
        await rig.SendAsync(queue, "m-2");
        await rig.SendAsync(queue, "m-3");

        await Assert.That(rig.Broker.Count("GetQueueUrl") - lookups).IsEqualTo(1);
    }

    [Test]
    public async Task Look_a_queue_up_again_after_the_remembered_url_is_too_old()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        await rig.SendAsync(queue, "m-1");
        var lookups = rig.Broker.Count("GetQueueUrl");

        rig.Clock!.Advance(TimeSpan.FromMinutes(6));
        await rig.SendAsync(queue, "m-2");

        await Assert.That(rig.Broker.Count("GetQueueUrl") - lookups).IsEqualTo(1);
    }

    [Test]
    public async Task Fail_a_send_to_a_queue_that_does_not_exist_and_create_nothing()
    {
        await using var rig = Rig.Create();
        var before = rig.Broker.QueueNames;

        var sent = await SendAsync(rig, Message("nowhere", "m-1"));

        await Assert.That(sent is Failure<Unit, Error>(PublishError { Code: "QUEUE_NOT_FOUND", Destination: "nowhere" })).IsTrue();
        await Assert.That(rig.Broker.QueueNames).IsEquivalentTo(before);
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Recover_when_a_queue_that_was_deleted_is_created_again()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        await rig.SendAsync(queue, "m-1");

        await rig.Broker.Client.DeleteQueueAsync(new DeleteQueueRequest { QueueUrl = rig.Broker.Url(queue) });
        var whileGone = await SendAsync(rig, Message(queue, "m-2"));
        rig.Broker.CreateQueue(queue);
        var afterwards = await SendAsync(rig, Message(queue, "m-3"));

        await Assert.That(whileGone is Failure<Unit, Error>(PublishError { Code: "QUEUE_NOT_FOUND" })).IsTrue();
        await Assert.That(afterwards.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Send_to_the_message_group_of_the_ordering_key_on_a_FIFO_queue()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);

        await rig.SendAsync(queue, "m-1", orderingKey: "customer-7");

        var request = rig.Broker.Requests<SendMessageRequest>("SendMessage").Single();
        await Assert.That(request.MessageGroupId).IsEqualTo("customer-7");
        await Assert.That(request.MessageDeduplicationId).IsEqualTo("m-1");
        await Assert.That(request.DelaySeconds).IsNull();
    }

    [Test]
    public async Task Refuse_a_send_to_a_FIFO_queue_without_an_ordering_key_before_calling_SQS()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);

        var sent = await SendAsync(rig, Message(queue, "m-1"));

        await Assert.That(sent is Failure<Unit, Error>(PublishError { Code: "ORDERING_KEY_REQUIRED" })).IsTrue();
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Hash_an_ordering_key_that_cannot_be_a_message_group_id_and_keep_the_key_in_the_envelope()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        var key = "customer 7 \u00fc " + new string('k', 200);

        await rig.SendAsync(queue, "m-1", orderingKey: key);

        var request = rig.Broker.Requests<SendMessageRequest>("SendMessage").Single();
        await Assert.That(request.MessageGroupId).IsEqualTo(SqsEnvelope.BrokerId(key));
        await Assert.That(request.MessageGroupId).StartsWith("h-");
        await Assert.That(request.MessageAttributes[SqsEnvelope.HeadersAttribute].StringValue!).Contains("customer 7");
    }

    [Test]
    public async Task Deduplicate_a_message_sent_twice_and_not_drop_a_replay_of_it()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        var replay = Message(queue, "m-1", "k") with
        {
            Headers = new Dictionary<string, string> { [MessagingHeaders.ReplayCount] = "1" },
        };

        await rig.SendAsync(queue, "m-1", "k");
        await rig.SendAsync(queue, "m-1", "k");
        var afterDuplicate = rig.Broker.Messages(queue).Count;
        await SendAsync(rig, replay);

        await Assert.That(afterDuplicate).IsEqualTo(1);
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Refuse_a_delivery_delay_on_a_FIFO_queue_explicitly()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);

        var sent = await SendAsync(rig, Message(queue, "m-1", "k") with { DeliverAfter = TimeSpan.FromSeconds(5) });

        await Assert.That(sent is Failure<Unit, Error>(PublishError { Code: PublishError.DeliverAfterUnsupportedCode })).IsTrue();
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Refuse_a_delivery_delay_beyond_what_SQS_can_hold_a_message_back()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        var sent = await SendAsync(rig, Message(queue, "m-1") with { DeliverAfter = TimeSpan.FromSeconds(901) });

        await Assert.That(sent is Failure<Unit, Error>(PublishError { Code: PublishError.DeliverAfterUnsupportedCode })).IsTrue();
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(0);
    }

    [Test]
    [Arguments(1.2, 2)]
    [Arguments(2.0, 2)]
    [Arguments(0.001, 1)]
    [Arguments(900.0, 900)]
    public async Task Hold_a_message_back_for_the_delay_rounded_up_to_whole_seconds(double seconds, int expected)
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        await SendAsync(rig, Message(queue, "m-1") with { DeliverAfter = TimeSpan.FromSeconds(seconds) });

        await Assert.That(rig.Broker.Requests<SendMessageRequest>("SendMessage").Single().DelaySeconds).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-5.0)]
    public async Task Not_delay_a_message_whose_delay_is_not_positive(double seconds)
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        var sent = await SendAsync(rig, Message(queue, "m-1") with { DeliverAfter = TimeSpan.FromSeconds(seconds) });

        await Assert.That(sent.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Requests<SendMessageRequest>("SendMessage").Single().DelaySeconds).IsNull();
    }

    [Test]
    public async Task Refuse_a_message_larger_than_the_limit_instead_of_truncating_it()
    {
        await using var rig = Rig.Create(options => options.MaxMessageBytes = 2048);
        var queue = rig.Queue();

        var sent = await SendAsync(rig, Message(queue, "m-1") with { Body = new byte[4000] });

        await Assert.That(sent is Failure<Unit, Error>(PublishError { Code: "MESSAGE_TOO_LARGE" })).IsTrue();
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Count_the_attributes_in_the_size_limit()
    {
        await using var rig = Rig.Create(options => options.MaxMessageBytes = 1100);
        var queue = rig.Queue();
        var headers = new Dictionary<string, string> { ["x-big"] = new string('h', 1500) };

        var sent = await SendAsync(rig, Message(queue, "m-1") with { Headers = headers });

        await Assert.That(sent is Failure<Unit, Error>(PublishError { Code: "MESSAGE_TOO_LARGE" })).IsTrue();
    }

    [Test]
    public async Task Send_a_header_with_an_unpaired_surrogate_the_way_any_UTF8_encoding_does_with_a_replacement_character()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var headers = new Dictionary<string, string> { ["x-broken"] = "\ud800 a lone surrogate" };

        var sent = await SendAsync(rig, Message(queue, "m-1") with { Headers = headers });

        await Assert.That(sent.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Requests<SendMessageRequest>("SendMessage").Single().MessageAttributes[SqsEnvelope.HeadersAttribute].StringValue!)
            .Contains("\\uFFFD a lone surrogate");
    }

    [Test]
    public async Task Report_throttling_access_denial_and_service_errors_as_failures_with_a_code_and_without_what_the_SDK_said()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var codes = new List<string>();
        var messages = new List<string>();

        foreach (var fault in new Func<Exception>[]
        {
            () => new RequestThrottledException("slow down on https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue"),
            () => ServiceError("AccessDenied", HttpStatusCode.Forbidden),
            () => ServiceError("InternalError", HttpStatusCode.InternalServerError),
            () => new AmazonClientException("network is down for https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue"),
            () => ServiceError("ThrottlingException", HttpStatusCode.Forbidden),
        })
        {
            rig.Broker.Fail("SendMessage", fault, times: 1);
            var sent = await SendAsync(rig, Message(queue, "m-1"));
            var error = ((Failure<Unit, Error>)sent).Error;
            codes.Add(error.Code!);
            messages.Add(error.Message);
        }

        await Assert.That(codes).IsEquivalentTo(["THROTTLED", "ACCESS_DENIED", "InternalError", "SQS_CLIENT_ERROR", "THROTTLED"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(messages.Any(static message => message.Contains("123456789012") || message.Contains("secret-queue"))).IsFalse();
    }

    [Test]
    public async Task Let_a_cancelled_send_throw_rather_than_report_a_failure()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        Func<Task> send = () => rig.Transport.SendAsync(Message(queue, "m-1"), cancelled.Token);

        await Assert.That(send).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task Send_a_batch_in_calls_of_ten_and_report_each_message()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var messages = Enumerable.Range(1, 25).Select(i => Message(queue, $"b-{i:00}")).ToList();

        var results = await rig.Transport.SendBatchAsync(messages, CancellationToken.None);

        var batches = rig.Broker.Requests<SendMessageBatchRequest>("SendMessageBatch");
        await Assert.That(results.Count).IsEqualTo(25);
        await Assert.That(results.All(static result => result.IsSuccess)).IsTrue();
        await Assert.That(batches.Select(static batch => batch.Entries.Count)).IsEquivalentTo([10, 10, 5], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(25);
    }

    [Test]
    public async Task Send_a_lone_message_of_a_batch_as_a_single_send()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        var results = await rig.Transport.SendBatchAsync([Message(queue, "b-1")], CancellationToken.None);

        await Assert.That(results.Single().IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(1);
        await Assert.That(rig.Broker.Count("SendMessageBatch")).IsEqualTo(0);
    }

    [Test]
    public async Task Group_a_batch_by_destination_and_keep_the_results_in_the_order_of_the_messages()
    {
        await using var rig = Rig.Create();
        var first = rig.Queue();
        var second = rig.Queue();

        var results = await rig.Transport.SendBatchAsync(
            [Message(first, "a-1"), Message(second, "b-1"), Message("nowhere", "c-1"), Message(first, "a-2"), Message(second, "b-2")],
            CancellationToken.None);

        await Assert.That(results.Select(static result => result.IsSuccess)).IsEquivalentTo([true, true, false, true, true], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(results[2] is Failure<Unit, Error>(PublishError { Code: "QUEUE_NOT_FOUND" })).IsTrue();
        await Assert.That(rig.Broker.Messages(first).Count).IsEqualTo(2);
        await Assert.That(rig.Broker.Messages(second).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Report_the_message_SQS_refused_and_the_ones_it_accepted_in_the_same_batch()
    {
        await using var rig = Rig.Create();
        var queue = "small-queue";
        rig.Broker.CreateQueue(queue, new Dictionary<string, string> { ["MaximumMessageSize"] = "1024" });

        var results = await rig.Transport.SendBatchAsync(
            [Message(queue, "ok-1"), Message(queue, "big") with { Body = new byte[2000] }, Message(queue, "ok-2")],
            CancellationToken.None);

        await Assert.That(results[0].IsSuccess).IsTrue();
        await Assert.That(results[1] is Failure<Unit, Error>(PublishError { Code: "InvalidParameterValue" })).IsTrue();
        await Assert.That(results[2].IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Stop_a_FIFO_key_at_a_message_that_is_refused_before_it_is_sent_and_send_everything_else()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);

        var results = await rig.Transport.SendBatchAsync(
            [
                Message(queue, "a-1", "k"),
                Message(queue, "no-key"),
                Message(queue, "a-2", "k") with { DeliverAfter = TimeSpan.FromSeconds(3) },
                Message(queue, "a-3", "k"),
                Message(queue, "b-1", "j"),
                Message(queue, "b-2", "j"),
            ],
            CancellationToken.None);

        await Assert.That(Describe(results)).IsEqualTo("ok, ORDERING_KEY_REQUIRED, DELIVER_AFTER_UNSUPPORTED, ORDER_BLOCKED, ok, ok");
        await Assert.That(Sent(rig, queue)).IsEquivalentTo(["a-1", "b-1", "b-2"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        await Assert.That(Sent(rig, queue).Where(static id => id.StartsWith("a-", StringComparison.Ordinal))).IsEquivalentTo(["a-1"]);
    }

    [Test]
    public async Task Send_nothing_of_a_FIFO_key_whose_first_message_is_refused_and_block_a_later_one_that_is_refused_too()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        var delayed = TimeSpan.FromSeconds(3);

        var results = await rig.Transport.SendBatchAsync(
            [
                Message(queue, "a-1", "k") with { DeliverAfter = delayed },
                Message(queue, "a-2", "k"),
                Message(queue, "a-3", "k") with { DeliverAfter = delayed },
                Message(queue, "b-1", "j"),
            ],
            CancellationToken.None);

        await Assert.That(Describe(results)).IsEqualTo("DELIVER_AFTER_UNSUPPORTED, ORDER_BLOCKED, ORDER_BLOCKED, ok");
        await Assert.That(Sent(rig, queue)).IsEquivalentTo(["b-1"]);
        await Assert.That(results[1] is Failure<Unit, Error>(PublishError { Destination: var destination } blocked) && destination == queue && blocked.Code == "ORDER_BLOCKED").IsTrue();
    }

    [Test]
    public async Task Send_the_same_key_to_another_queue_and_to_a_standard_queue_while_a_FIFO_key_is_stopped()
    {
        await using var rig = Rig.Create();
        var stopped = rig.Queue(fifo: true);
        var other = rig.Queue(fifo: true);
        var standard = rig.Queue();
        var delayed = TimeSpan.FromSeconds(3);

        var results = await rig.Transport.SendBatchAsync(
            [
                Message(stopped, "a-1", "k") with { DeliverAfter = delayed },
                Message(other, "c-1", "k"),
                Message(stopped, "a-2", "k"),
                Message(other, "c-2", "k"),
                Message(standard, "s-1", "k"),
                Message(standard, "s-2", "k") with { DeliverAfter = TimeSpan.FromSeconds(2000) },
                Message(standard, "s-3", "k"),
            ],
            CancellationToken.None);

        await Assert.That(Describe(results)).IsEqualTo(
            "DELIVER_AFTER_UNSUPPORTED, ok, ORDER_BLOCKED, ok, ok, DELIVER_AFTER_UNSUPPORTED, ok");

        await Assert.That(Sent(rig, stopped).Count).IsEqualTo(0);
        await Assert.That(Sent(rig, other)).IsEquivalentTo(["c-1", "c-2"]);
        await Assert.That(Sent(rig, standard)).IsEquivalentTo(["s-1", "s-3"]);
    }

    [Test]
    public async Task Send_the_messages_of_one_FIFO_key_one_call_at_a_time_in_order()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);

        var results = await rig.Transport.SendBatchAsync(
            [Message(queue, "a-1", "k"), Message(queue, "a-2", "k"), Message(queue, "a-3", "k")],
            CancellationToken.None);

        var sent = rig.Broker.Requests<SendMessageRequest>("SendMessage");
        await Assert.That(results.All(static result => result.IsSuccess)).IsTrue();
        await Assert.That(rig.Broker.Count("SendMessageBatch")).IsEqualTo(0);
        await Assert.That(sent.Select(static request => request.MessageDeduplicationId)).IsEquivalentTo(["a-1", "a-2", "a-3"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(sent.Select(static request => request.MessageGroupId).Distinct().Single()).IsEqualTo("k");
    }

    [Test]
    public async Task Send_the_oldest_message_of_up_to_ten_groups_in_a_call_and_move_every_group_on_together()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        var messages = Enumerable.Range(1, 2).SelectMany(round => Enumerable.Range(1, 12).Select(key => Message(queue, $"k{key:00}-{round}", $"k{key:00}"))).ToList();

        var results = await rig.Transport.SendBatchAsync(messages, CancellationToken.None);

        var calls = rig.Broker.Requests<SendMessageBatchRequest>("SendMessageBatch");
        await Assert.That(results.All(static result => result.IsSuccess)).IsTrue();
        await Assert.That(calls.Select(static call => call.Entries.Count)).IsEquivalentTo([10, 2, 10, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(calls.All(static call => call.Entries.Select(static entry => entry.MessageGroupId).Distinct().Count() == call.Entries.Count)).IsTrue();
        await Assert.That(calls.Take(2).SelectMany(static call => call.Entries).All(static entry => entry.MessageDeduplicationId!.EndsWith("-1", StringComparison.Ordinal))).IsTrue();
        await Assert.That(calls.Skip(2).SelectMany(static call => call.Entries).All(static entry => entry.MessageDeduplicationId!.EndsWith("-2", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Stop_a_FIFO_key_at_an_entry_SQS_refused_and_let_the_other_keys_go_on()
    {
        await using var rig = Rig.Create();
        var queue = "small-queue.fifo";
        rig.Broker.CreateQueue(queue, new Dictionary<string, string> { ["FifoQueue"] = "true", ["MaximumMessageSize"] = "1024" });

        var results = await rig.Transport.SendBatchAsync(
            [
                Message(queue, "a-1", "a"),
                Message(queue, "b-1", "b") with { Body = new byte[2000] },
                Message(queue, "c-1", "c"),
                Message(queue, "a-2", "a"),
                Message(queue, "b-2", "b"),
                Message(queue, "c-2", "c"),
            ],
            CancellationToken.None);

        var calls = rig.Broker.Requests<SendMessageBatchRequest>("SendMessageBatch");
        await Assert.That(Describe(results)).IsEqualTo("ok, InvalidParameterValue, ok, ok, ORDER_BLOCKED, ok");
        await Assert.That(calls.Select(static call => call.Entries.Count)).IsEquivalentTo([3, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(calls.SelectMany(static call => call.Entries).Any(static entry => entry.MessageDeduplicationId == "b-2")).IsFalse();
        await Assert.That(Sent(rig, queue)).IsEquivalentTo(["a-1", "c-1", "a-2", "c-2"], TUnit.Assertions.Enums.CollectionOrdering.Any);
    }

    [Test]
    public async Task Hold_back_the_rest_of_a_FIFO_key_after_an_entry_the_response_does_not_confirm_and_send_it_when_the_caller_tries_again()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        var lose = true;
        rig.Broker.OnBatchSent = (request, response) =>
        {
            if (lose)
                response.Successful.RemoveAll(entry => request.Entries.Single(sent => sent.Id == entry.Id).MessageDeduplicationId == "b-1");
        };

        var first = await rig.Transport.SendBatchAsync(
            [Message(queue, "a-1", "a"), Message(queue, "b-1", "b"), Message(queue, "b-2", "b")],
            CancellationToken.None);

        await Assert.That(Describe(first)).IsEqualTo("ok, SEND_FAILED, ORDER_BLOCKED");
        await Assert.That(Sent(rig, queue)).IsEquivalentTo(["a-1", "b-1"], TUnit.Assertions.Enums.CollectionOrdering.Any);

        // The caller sends again from the first failure. b-1 reached the queue, and its deduplication id lets the queue absorb the repeat.
        lose = false;
        var again = await rig.Transport.SendBatchAsync([Message(queue, "b-1", "b"), Message(queue, "b-2", "b")], CancellationToken.None);

        await Assert.That(Describe(again)).IsEqualTo("ok, ok");
        await Assert.That(Sent(rig, queue)).IsEquivalentTo(["a-1", "b-1", "b-2"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        await Assert.That(Sent(rig, queue).Where(static id => id.StartsWith("b-", StringComparison.Ordinal))).IsEquivalentTo(["b-1", "b-2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Hold_back_the_keys_of_a_FIFO_call_that_failed_and_still_send_the_keys_of_the_next_call()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        rig.Broker.Fail("SendMessageBatch", () => new RequestThrottledException("slow"), times: 1);
        var messages = Enumerable.Range(1, 12).SelectMany(key => new[] { Message(queue, $"k{key:00}-1", $"k{key:00}"), Message(queue, $"k{key:00}-2", $"k{key:00}") }).ToList();

        var results = await rig.Transport.SendBatchAsync(messages, CancellationToken.None);

        // The first call carried the first ten keys and failed: each reports it for its oldest message and holds back the second. The other two went through.
        await Assert.That(Describe(results.Take(20))).IsEqualTo(string.Join(", ", Enumerable.Repeat("THROTTLED, ORDER_BLOCKED", 10)));
        await Assert.That(Describe(results.Skip(20))).IsEqualTo("ok, ok, ok, ok");
        await Assert.That(Sent(rig, queue)).IsEquivalentTo(["k11-1", "k11-2", "k12-1", "k12-2"], TUnit.Assertions.Enums.CollectionOrdering.Any);
    }

    [Test]
    public async Task Fail_every_valid_message_to_a_FIFO_queue_that_does_not_exist_and_let_a_refused_one_keep_its_reason()
    {
        await using var rig = Rig.Create();
        var queue = "nowhere.fifo";

        var results = await rig.Transport.SendBatchAsync(
            [Message(queue, "x-1", "k"), Message(queue, "x-2", "k") with { DeliverAfter = TimeSpan.FromSeconds(3) }, Message(queue, "x-3", "k")],
            CancellationToken.None);

        await Assert.That(Describe(results)).IsEqualTo("QUEUE_NOT_FOUND, DELIVER_AFTER_UNSUPPORTED, QUEUE_NOT_FOUND");
    }

    [Test]
    public async Task Not_hold_a_standard_queue_back_for_a_message_it_refused()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        var results = await rig.Transport.SendBatchAsync(
            [Message(queue, "m-1", "k"), Message(queue, "m-2", "k") with { DeliverAfter = TimeSpan.FromSeconds(2000) }, Message(queue, "m-3", "k")],
            CancellationToken.None);

        await Assert.That(Describe(results)).IsEqualTo("ok, DELIVER_AFTER_UNSUPPORTED, ok");
        await Assert.That(Sent(rig, queue)).IsEquivalentTo(["m-1", "m-3"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private static string Describe(IEnumerable<Result<Unit, Error>> results) =>
        string.Join(", ", results.Select(static result => result is Failure<Unit, Error>(var error) ? error.Code ?? "?" : "ok"));

    // The logical ids of the messages on a fake queue, in the order they were sent.
    private static IReadOnlyList<string> Sent(Rig rig, string queue) =>
        [.. rig.Broker.Messages(queue).Select(static message => System.Text.Json.JsonDocument.Parse(message.Body).RootElement.GetProperty("id").GetString()!)];

    [Test]
    public async Task Split_a_batch_that_is_too_large_for_one_call_by_size()
    {
        await using var rig = Rig.Create(options => options.MaxMessageBytes = 4096);
        var queue = rig.Queue();
        var messages = Enumerable.Range(1, 6).Select(i => Message(queue, $"b-{i}") with { Body = new byte[1400].Select(static _ => (byte)'x').ToArray() }).ToList();

        var results = await rig.Transport.SendBatchAsync(messages, CancellationToken.None);

        var batches = rig.Broker.Requests<SendMessageBatchRequest>("SendMessageBatch");
        await Assert.That(results.All(static result => result.IsSuccess)).IsTrue();
        await Assert.That(batches.Count).IsGreaterThan(1);
        await Assert.That(batches.All(batch => batch.Entries.Sum(entry => SqsEnvelope.SizeOf(entry.MessageBody, entry.MessageAttributes)) <= 4096)).IsTrue();
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(6);
    }

    [Test]
    public async Task Send_the_messages_one_by_one_when_SQS_says_the_batch_is_too_long()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Fail("SendMessageBatch", () => new BatchRequestTooLongException("too long"), times: 1);

        var results = await rig.Transport.SendBatchAsync(
            [Message(queue, "b-1"), Message(queue, "b-2"), Message(queue, "b-3")],
            CancellationToken.None);

        await Assert.That(results.All(static result => result.IsSuccess)).IsTrue();
        await Assert.That(rig.Broker.Count("SendMessage")).IsEqualTo(3);
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(3);
    }

    [Test]
    public async Task Fail_only_the_messages_of_the_call_that_failed_and_still_send_the_next_call()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Fail("SendMessageBatch", () => new RequestThrottledException("slow"), times: 1);
        var messages = Enumerable.Range(1, 15).Select(i => Message(queue, $"b-{i:00}")).ToList();

        var results = await rig.Transport.SendBatchAsync(messages, CancellationToken.None);

        await Assert.That(results.Take(10).All(static result => result is Failure<Unit, Error>(PublishError { Code: "THROTTLED" }))).IsTrue();
        await Assert.That(results.Skip(10).All(static result => result.IsSuccess)).IsTrue();
        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(5);
    }

    [Test]
    public async Task Report_a_batch_to_a_missing_queue_as_a_failure_for_every_message()
    {
        await using var rig = Rig.Create();

        var results = await rig.Transport.SendBatchAsync([Message("nowhere", "a"), Message("nowhere", "b")], CancellationToken.None);

        await Assert.That(results.All(static result => result is Failure<Unit, Error>(PublishError { Code: "QUEUE_NOT_FOUND" }))).IsTrue();
    }

    [Test]
    public async Task Let_a_cancelled_batch_throw_rather_than_report_failures()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        Func<Task> send = () => rig.Transport.SendBatchAsync([Message(queue, "a"), Message(queue, "b")], cancelled.Token);

        await Assert.That(send).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task Send_an_empty_batch_without_calling_SQS()
    {
        await using var rig = Rig.Create();

        var results = await rig.Transport.SendBatchAsync([], CancellationToken.None);

        await Assert.That(results.Count).IsEqualTo(0);
        await Assert.That(rig.Broker.Calls.Count).IsEqualTo(0);
    }
}
