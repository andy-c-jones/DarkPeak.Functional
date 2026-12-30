using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsConsumerControlShould
{
    private static IReadOnlyList<ReceiveMessageRequest> Receives(Rig rig) => rig.Broker.Requests<ReceiveMessageRequest>("ReceiveMessage");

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

    [Test]
    public async Task Not_start_a_consumer_once_the_transport_is_disposed()
    {
        await using var rig = Rig.Create(fakeClock: true);
        await rig.Transport.DisposeAsync();

        var started = await rig.Transport.StartConsumingAsync(Rig.Endpoint("orders"), new Recorder().Processor, CancellationToken.None);

        await Assert.That(started is Failure<IConsumerHandle, Error>(var error) && error is MessagingConfigurationError { Code: "TRANSPORT_DISPOSED" }).IsTrue();
        await Poll.SettleAsync();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
        await Assert.That(rig.Broker.Count("ReceiveMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Not_leave_a_consumer_running_when_the_transport_is_disposed_while_the_consumer_starts()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var gate = rig.Broker.Hold("GetQueueAttributes");
        var starting = rig.Transport.StartConsumingAsync(Rig.Endpoint("orders"), new Recorder().Processor, CancellationToken.None);
        await Poll.UntilAsync(() => gate.Entered == 1, "the preparation of the queues to be in flight");

        await rig.Transport.DisposeAsync();
        gate.Release();
        var started = await starting;

        await Assert.That(started is Failure<IConsumerHandle, Error>(var error) && error.Code == "TRANSPORT_DISPOSED").IsTrue();
        await Poll.SettleAsync();
        await Assert.That(rig.Broker.Count("ReceiveMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Receive_with_long_polling_all_attributes_and_the_visibility_timeout_of_the_options()
    {
        await using var rig = Rig.Create(options => options.VisibilityTimeout = TimeSpan.FromSeconds(45));
        var queue = rig.Queue();
        await rig.StartAsync(Rig.Endpoint(queue), new Recorder().Processor);
        await rig.PollingAsync();

        var request = Receives(rig).First();

        await Assert.That(request.QueueUrl).IsEqualTo(rig.Broker.Url(queue));
        await Assert.That(request.WaitTimeSeconds).IsEqualTo(1);
        await Assert.That(request.VisibilityTimeout).IsEqualTo(45);
        await Assert.That(request.MessageSystemAttributeNames).Contains("All");
        await Assert.That(request.MessageAttributeNames).Contains("All");
        await Assert.That(request.ReceiveRequestAttemptId).IsNull();
    }

    [Test]
    public async Task Never_hold_more_deliveries_than_its_concurrency_and_take_the_next_one_when_a_slot_is_free()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        for (var i = 1; i <= 7; i++)
            await rig.SendAsync(queue, $"m-{i}");

        var script = rig.Scripted();
        await rig.StartAsync(Rig.Endpoint(queue, concurrency: 3), script.Processor);

        await script.Recorder.SeenAsync(3);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Seen.Count).IsEqualTo(3);
        await Assert.That(rig.Broker.Messages(queue).Count(static message => message.InFlight)).IsEqualTo(3);
        await Assert.That(Receives(rig).First().MaxNumberOfMessages).IsEqualTo(3);

        script.Answer(script.Recorder.Ids[0]);
        await script.Recorder.SeenAsync(4);
        await Poll.SettleAsync();
        await Assert.That(script.Recorder.Seen.Count).IsEqualTo(4);
        await Assert.That(rig.Broker.Messages(queue).Count(static message => message.InFlight)).IsEqualTo(3);
    }

    [Test]
    [Arguments(1, "1")]
    [Arguments(10, "10")]
    [Arguments(11, "1,10")]
    [Arguments(25, "5,10,10")]
    public async Task Ask_for_at_most_ten_messages_per_receive_and_use_one_receive_loop_for_every_ten_slots(int concurrency, string expected)
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        await rig.StartAsync(Rig.Endpoint(queue, concurrency: concurrency), new Recorder().Processor);
        var loops = expected.Split(',').Length;

        await Poll.UntilAsync(() => Receives(rig).Count >= loops, "every receive loop to have a receive in flight");
        await Poll.SettleAsync();

        var sizes = Receives(rig).Take(loops).Select(static request => request.MaxNumberOfMessages ?? 0).Order();
        await Assert.That(string.Join(',', sizes)).IsEqualTo(expected);
        await Assert.That(Receives(rig).Count).IsEqualTo(loops);
    }

    [Test]
    public async Task Receive_ahead_of_its_slots_when_ordered_with_one_loop_so_that_the_messages_of_a_key_arrive_together()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue(fifo: true);
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), new Recorder().Processor);

        await rig.PollingAsync();
        await Poll.SettleAsync();

        await Assert.That(Receives(rig).Count).IsEqualTo(1);
        await Assert.That(Receives(rig).Single().MaxNumberOfMessages).IsEqualTo(10);
        await Assert.That(Receives(rig).Single().ReceiveRequestAttemptId).IsNotNull();
    }

    [Test]
    public async Task Repeat_the_attempt_id_of_a_FIFO_receive_that_failed_and_use_a_new_one_after_a_response()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue(fifo: true);
        rig.Broker.Fail("ReceiveMessage", () => Rig.ServiceError("InternalError"), times: 2);
        await rig.StartAsync(Rig.Endpoint(queue, ordered: true), new Recorder().Processor);

        await rig.Clock!.AdvanceUntilAsync(() => Receives(rig).Count >= 4, "four receives");

        var ids = Receives(rig).Take(4).Select(static request => request.ReceiveRequestAttemptId).ToList();
        await Assert.That(ids[0]).IsNotNull();
        await Assert.That(ids[1]).IsEqualTo(ids[0]);
        await Assert.That(ids[2]).IsEqualTo(ids[0]);
        await Assert.That(ids[3]).IsNotNull();
        await Assert.That(ids[3]).IsNotEqualTo(ids[0]);
    }

    [Test]
    public async Task Report_a_receive_that_keeps_failing_as_recovering_without_the_text_of_the_SDK_and_recover_when_it_works_again()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        rig.Broker.Fail("ReceiveMessage", () => Rig.ServiceError("InternalError"));
        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await Poll.UntilAsync(() => consumer.Status.State == ConsumerState.Recovering, "the consumer to report that it is recovering");
        var since = consumer.Status.Since;
        await rig.Clock!.AdvanceUntilAsync(() => rig.Logged(703).Count >= 3, "three failed receives");

        var error = consumer.Status.LastError;
        await Assert.That(error).IsTypeOf<ExternalServiceError>();
        await Assert.That(error!.Code).IsEqualTo("InternalError");
        await Assert.That(error.Message).DoesNotContain("secret-queue");
        await Assert.That(consumer.Status.Since).IsEqualTo(since);
        await Assert.That(rig.Logged(703).First().Message).Contains("InternalError");
        await Assert.That(rig.Logged(703).All(static entry => !entry.Message.Contains("123456789012", StringComparison.Ordinal))).IsTrue();
        await Assert.That(rig.Logged(704)).IsEmpty();

        rig.Broker.Heal("ReceiveMessage");
        await rig.SendAsync(queue, "m-1");
        await rig.Clock!.AdvanceUntilAsync(() => consumer.Status.State == ConsumerState.Running, "the consumer to recover");

        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(consumer.Status.LastError).IsNull();
        await Poll.UntilAsync(() => rig.Logged(724).Count == 1, "the recovery to be logged");
    }

    [Test]
    public async Task Back_off_between_failed_receives_with_a_delay_that_grows_and_stops_at_thirty_seconds()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        rig.Broker.Fail("ReceiveMessage", () => Rig.ServiceError("InternalError"));
        await rig.StartAsync(Rig.Endpoint(queue), new Recorder().Processor);

        await rig.Clock!.AdvanceUntilAsync(() => rig.Logged(703).Count >= 9, "nine failed receives", TimeSpan.FromSeconds(2));

        var delays = rig.Logged(703).Select(static entry => double.Parse(entry.Message.Split("trying again in ")[1].Split('s')[0], System.Globalization.CultureInfo.InvariantCulture)).ToList();
        await Assert.That(delays.All(static delay => delay is > 0 and <= 30)).IsTrue();
        await Assert.That(delays[0]).IsLessThanOrEqualTo(1.0);
        await Assert.That(delays[4]).IsGreaterThan(delays[0]);
        await Assert.That(delays.Skip(6).All(static delay => delay >= 15)).IsTrue();
    }

    [Test]
    [Arguments("missing", "QUEUE_NOT_FOUND")]
    [Arguments("denied", "ACCESS_DENIED")]
    public async Task Report_a_missing_queue_or_a_refusal_as_faulted_log_it_once_and_keep_trying(string kind, string code)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        rig.Broker.Fail(
            "ReceiveMessage",
            kind == "missing"
                ? () => new QueueDoesNotExistException("The specified queue does not exist.")
                : () => new AmazonSQSException(
                    "Access to https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue is denied.",
                    ErrorType.Sender,
                    "AccessDenied",
                    "request-1",
                    HttpStatusCode.Forbidden));

        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await Poll.UntilAsync(() => consumer.Status.State == ConsumerState.Faulted, "the consumer to report that it is faulted");
        await rig.Clock!.AdvanceUntilAsync(() => Receives(rig).Count >= 4, "three more attempts", TimeSpan.FromSeconds(10));

        await Assert.That(consumer.Status.LastError!.Code).IsEqualTo(code);
        await Assert.That(consumer.Status.LastError!.Message).DoesNotContain("123456789012");
        await Assert.That(rig.Logged(704).Count).IsEqualTo(1);
        await Assert.That(rig.Logged(704).Single().Message).Contains(code);
        await Assert.That(rig.Logged(703)).IsEmpty();

        rig.Broker.Heal("ReceiveMessage");
        await rig.SendAsync(queue, "m-1");
        await rig.Clock!.AdvanceUntilAsync(() => consumer.Status.State == ConsumerState.Running, "the consumer to recover", TimeSpan.FromSeconds(10));
        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(rig.Logged(724).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("ThrottlingException")]
    [Arguments("RequestThrottled")]
    public async Task Treat_throttling_that_SQS_answers_with_403_as_a_receive_to_try_again_and_not_as_a_refusal(string code)
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        rig.Broker.Fail("ReceiveMessage", () => Rig.ServiceError(code, HttpStatusCode.Forbidden), times: 3);
        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await Poll.UntilAsync(() => consumer.Status.State == ConsumerState.Recovering, "the consumer to report that it is recovering");
        await rig.Clock!.AdvanceUntilAsync(() => rig.Logged(703).Count >= 3, "three failed receives");

        await Assert.That(consumer.Status.LastError!.Code).IsEqualTo("THROTTLED");
        await Assert.That(consumer.Status.LastError).IsTypeOf<ExternalServiceError>();
        await Assert.That(rig.Logged(703).All(static entry => entry.Message.Contains("THROTTLED", StringComparison.Ordinal))).IsTrue();
        await Assert.That(rig.Logged(704)).IsEmpty();

        await rig.SendAsync(queue, "m-1");
        await rig.Clock!.AdvanceUntilAsync(() => consumer.Status.State == ConsumerState.Running, "the consumer to recover");
        await Assert.That((await recorder.NextAsync()).MessageId).IsEqualTo("m-1");
    }

    [Test]
    public async Task Hold_a_message_that_was_received_while_paused_and_keep_it_alive_until_it_resumes()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var gate = rig.Broker.Hold("ReceiveMessage");
        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await Poll.UntilAsync(() => gate.Entered == 1, "the first receive to be in flight");
        await rig.SendAsync(queue, "m-1");

        await consumer.PauseAsync(CancellationToken.None);
        gate.Release();

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Single().InFlight, "the message to be received");
        await Poll.SettleAsync();
        await Assert.That(recorder.Seen.Count).IsEqualTo(0);
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Paused);

        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(1));
        await Poll.UntilAsync(() => rig.Broker.Count("ChangeMessageVisibilityBatch") == 1, "the held message to be extended");
        await Assert.That(recorder.Seen.Count).IsEqualTo(0);

        await consumer.ResumeAsync(CancellationToken.None);

        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(1);
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Not_receive_anything_while_paused_and_receive_again_when_it_resumes()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await rig.PollingAsync();

        await consumer.PauseAsync(CancellationToken.None);
        await Poll.SettleAsync(1400);
        var receivesWhenPaused = Receives(rig).Count;
        await rig.SendAsync(queue, "m-1");
        await Poll.SettleAsync(400);

        await Assert.That(recorder.Seen.Count).IsEqualTo(0);
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsFalse();
        await Assert.That(Receives(rig).Count).IsEqualTo(receivesWhenPaused);

        await consumer.ResumeAsync(CancellationToken.None);
        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
    }

    [Test]
    public async Task Let_a_delivery_that_is_being_processed_finish_when_it_is_paused_and_settle_it()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var script = rig.Scripted();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        await consumer.PauseAsync(CancellationToken.None);
        script.Answer("m-1");

        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the message to be deleted while the consumer is paused");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Paused);
    }

    [Test]
    public async Task Stop_an_idle_consumer_without_waiting_for_the_long_poll_and_say_so()
    {
        await using var rig = Rig.Create(options => options.ReceiveWait = TimeSpan.FromSeconds(20));
        var queue = rig.Queue();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), new Recorder().Processor);
        await rig.PollingAsync();

        var watch = Stopwatch.StartNew();
        await consumer.StopAsync(CancellationToken.None);

        await Assert.That(watch.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(rig.Logged(702).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Wait_for_what_is_being_processed_when_it_stops_and_settle_it_before_it_is_stopped()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var script = rig.Scripted();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        var stopping = consumer.StopAsync(CancellationToken.None);
        await Poll.SettleAsync();
        await Assert.That(stopping.IsCompleted).IsFalse();

        script.Answer("m-1");
        await stopping;

        await Assert.That(rig.Broker.Messages(queue).Count).IsEqualTo(0);
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
    }

    [Test]
    public async Task Tell_the_processors_to_abandon_what_they_hold_when_the_caller_stops_waiting_and_hand_the_messages_back()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var script = rig.Scripted();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        using var cancel = new CancellationTokenSource();
        var stopping = consumer.StopAsync(cancel.Token);
        await cancel.CancelAsync();

        await Assert.That(await CancelledAsync(stopping)).IsTrue();
        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Single().Visible, "the abandoned message to be handed back");
        await Assert.That(rig.Logged(726)).IsEmpty();
        await Assert.That(rig.Logged(712)).IsEmpty();
    }

    [Test]
    public async Task Log_how_many_messages_it_could_not_get_back_from_processors_that_ignore_the_cancellation()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.Queue();
        var script = rig.Scripted(honourCancellation: false);
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), script.Processor);
        await rig.SendAsync(queue, "m-1");
        await script.Recorder.NextAsync();

        using var cancel = new CancellationTokenSource();
        var stopping = consumer.StopAsync(cancel.Token);
        await cancel.CancelAsync();
        await Poll.UntilAsync(() => script.Abandoned.IsCompleted, "the processor to be told to abandon the message");
        await rig.Clock!.AdvanceAsync(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(1));

        await Assert.That(await CancelledAsync(stopping)).IsTrue();
        var logged = rig.Logged(726).Single();
        await Assert.That(logged.Message).Contains("1 messages");
        await Assert.That(logged.Message).Contains(queue);
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
    }

    [Test]
    public async Task Stop_twice_and_dispose_without_failing_and_ignore_pause_and_resume_once_it_is_stopped()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), new Recorder().Processor);
        await rig.PollingAsync();

        await consumer.StopAsync(CancellationToken.None);
        await consumer.StopAsync(CancellationToken.None);
        await consumer.PauseAsync(CancellationToken.None);
        await consumer.ResumeAsync(CancellationToken.None);
        await consumer.DisposeAsync();

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(rig.Logged(702).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Deliver_a_message_another_producer_sent_with_its_text_as_the_body_and_its_attributes_as_headers()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Inject(
            queue,
            "plain text",
            new Dictionary<string, MessageAttributeValue>
            {
                ["x-trace"] = new() { DataType = "String", StringValue = "abc" },
                ["x-count"] = new() { DataType = "Number", StringValue = "7" },
                ["x-blob"] = new() { DataType = "Binary", BinaryValue = new MemoryStream([1, 2, 3]) },
            });

        var recorder = new Recorder();
        await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        var delivery = await recorder.NextAsync();

        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("plain text");
        await Assert.That(delivery.Type).IsNull();
        await Assert.That(delivery.Source).IsEqualTo(queue);
        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(1);
        await Assert.That(delivery.MessageId).IsNotEmpty();
        await Assert.That(delivery.Headers["x-trace"]).IsEqualTo("abc");
        await Assert.That(delivery.Headers["x-count"]).IsEqualTo("7");
        await Assert.That(delivery.Headers.ContainsKey("x-blob")).IsFalse();
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "the message to be acknowledged");
        await Assert.That(rig.Logged(713)).IsEmpty();
    }

    [Test]
    public async Task Go_on_receiving_after_a_message_whose_envelope_holds_a_lone_surrogate()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Inject(
            queue,
            "hostile",
            new Dictionary<string, MessageAttributeValue>
            {
                [SqsEnvelope.HeadersAttribute] = new() { DataType = "String", StringValue = """{"messageId":"x\ud800"}""" },
            });

        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        var hostile = await recorder.NextAsync();
        await rig.SendAsync(queue, "m-2");
        var next = await recorder.NextAsync();

        await Assert.That(Encoding.UTF8.GetString(hostile.Body.Span)).IsEqualTo("hostile");
        await Assert.That(next.MessageId).IsEqualTo("m-2");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 0, "both messages to be acknowledged");
        await Assert.That(rig.Logged(713).Count).IsEqualTo(1);
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Leave_a_message_it_cannot_turn_into_a_delivery_with_the_broker_log_it_and_go_on_receiving()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        // A broker that reports a sent time no clock can show: nothing else is wrong with the message, and the rest must not suffer for it.
        rig.Broker.OnReceived = message =>
        {
            if (message.Body == "bad")
                message.Attributes["SentTimestamp"] = long.MaxValue.ToString(CultureInfo.InvariantCulture);
        };

        rig.Broker.Inject(queue, "bad");
        var recorder = new Recorder();
        var consumer = await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        await Poll.UntilAsync(() => rig.Logged(727).Count == 1, "the skipped message to be logged");
        await rig.SendAsync(queue, "m-2");

        var next = await recorder.NextAsync();

        await Assert.That(next.MessageId).IsEqualTo("m-2");
        await Poll.UntilAsync(() => rig.Broker.Messages(queue).Count == 1, "only the message that was skipped to remain");
        await Assert.That(rig.Broker.Messages(queue).Single().Body).IsEqualTo("bad");
        await Assert.That(rig.Broker.Messages(queue).Single().InFlight).IsTrue();
        await Assert.That(rig.Logged(727).Single().Message).Contains("ArgumentOutOfRangeException");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Deliver_a_message_whose_envelope_cannot_be_read_as_a_plain_message_and_log_that_without_its_content()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Inject(
            queue,
            "{\"card\":\"4111-1111-1111-1111\"}",
            new Dictionary<string, MessageAttributeValue>
            {
                [SqsEnvelope.HeadersAttribute] = new() { DataType = "String", StringValue = "{ \"secret\": nope" },
            });

        var recorder = new Recorder();
        await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);
        var delivery = await recorder.NextAsync();

        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("{\"card\":\"4111-1111-1111-1111\"}");
        await Assert.That(delivery.Type).IsNull();
        await Poll.UntilAsync(() => rig.Logged(713).Count == 1, "the unreadable envelope to be logged");
        var text = rig.Logged(713).Single().Message;
        await Assert.That(text).DoesNotContain("4111-1111-1111-1111");
        await Assert.That(text).DoesNotContain("secret");
        await Assert.That(text).Contains(queue);
    }
}
