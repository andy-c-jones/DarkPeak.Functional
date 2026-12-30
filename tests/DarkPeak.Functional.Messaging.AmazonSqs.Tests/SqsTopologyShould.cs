using System.Text.Json;
using Amazon.SQS.Model;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsTopologyShould
{
    private static ConsumeEndpoint Endpoint(string queue, bool ordered = false, int window = 1, int attempts = 5, int concurrency = 1) => new()
    {
        Queue = queue,
        Name = queue,
        Ordered = ordered,
        MaxInFlightPerKey = window,
        MaxDeliveryAttempts = attempts,
        MaxConcurrency = concurrency,
    };

    private static Task<Result<IConsumerHandle, Error>> TryStartAsync(Rig rig, ConsumeEndpoint endpoint) =>
        rig.Transport.StartConsumingAsync(endpoint, new Recorder().Processor, CancellationToken.None);

    private static async Task<Error> RefusedAsync(Rig rig, ConsumeEndpoint endpoint)
    {
        var started = await TryStartAsync(rig, endpoint);
        return started is Failure<IConsumerHandle, Error>(var error) ? error : throw new InvalidOperationException("The consumer started.");
    }

    private static string RedrivePolicy(string arn, int maxReceiveCount = 5) =>
        $$"""{"deadLetterTargetArn":"{{arn}}","maxReceiveCount":{{maxReceiveCount}}}""";

    private static IReadOnlyList<string> Created(Rig rig) =>
        [.. rig.Broker.Requests<CreateQueueRequest>("CreateQueue").Select(static request => request.QueueName)];

    [Test]
    public async Task Create_the_dead_letter_queue_before_the_queue_that_redrives_into_it()
    {
        await using var rig = Rig.Create();

        var started = await TryStartAsync(rig, Endpoint("orders"));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(Created(rig)).IsEquivalentTo(["orders-dead-letter", "orders"], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Exists("orders")).IsTrue();
        await Assert.That(rig.Broker.Exists("orders-dead-letter")).IsTrue();
    }

    [Test]
    public async Task Point_the_redrive_policy_of_a_created_queue_at_its_dead_letter_queue()
    {
        await using var rig = Rig.Create();

        await TryStartAsync(rig, Endpoint("orders", attempts: 3));

        using var policy = JsonDocument.Parse(rig.Broker.Attributes("orders")["RedrivePolicy"]);
        await Assert.That(policy.RootElement.GetProperty("deadLetterTargetArn").GetString()).IsEqualTo(rig.Broker.Arn("orders-dead-letter"));
        await Assert.That(rig.Broker.Attributes("orders-dead-letter").ContainsKey("RedrivePolicy")).IsFalse();
    }

    [Test]
    [Arguments(0, 10)]
    [Arguments(1, 10)]
    [Arguments(3, 30)]
    [Arguments(100, 1000)]
    [Arguments(5000, 1000)]
    public async Task Let_SQS_redrive_only_after_far_more_receives_than_the_delivery_attempts_because_hand_backs_count(int attempts, int expected)
    {
        await using var rig = Rig.Create();

        await TryStartAsync(rig, Endpoint("orders", attempts: attempts));

        using var policy = JsonDocument.Parse(rig.Broker.Attributes("orders")["RedrivePolicy"]);
        await Assert.That(policy.RootElement.GetProperty("maxReceiveCount").GetInt32()).IsEqualTo(expected);
    }

    [Test]
    public async Task Use_the_configured_multiplier_for_the_redrive_limit()
    {
        await using var rig = Rig.Create(options => options.RedriveReceiveCountMultiplier = 4);

        await TryStartAsync(rig, Endpoint("orders", attempts: 5));

        using var policy = JsonDocument.Parse(rig.Broker.Attributes("orders")["RedrivePolicy"]);
        await Assert.That(policy.RootElement.GetProperty("maxReceiveCount").GetInt32()).IsEqualTo(20);
    }

    [Test]
    public async Task Create_FIFO_queues_that_deduplicate_by_message_id_only_and_a_FIFO_dead_letter_queue()
    {
        await using var rig = Rig.Create();

        var started = await TryStartAsync(rig, Endpoint("orders.fifo", ordered: true, window: 3));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(Created(rig)).IsEquivalentTo(["orders-dead-letter.fifo", "orders.fifo"], CollectionOrdering.Matching);
        foreach (var name in new[] { "orders.fifo", "orders-dead-letter.fifo" })
        {
            var attributes = rig.Broker.Attributes(name);
            await Assert.That(attributes["FifoQueue"]).IsEqualTo("true");
            await Assert.That(attributes["ContentBasedDeduplication"]).IsEqualTo("false");
        }
    }

    [Test]
    public async Task Create_queues_with_the_configured_visibility_timeout_and_keep_dead_letters_for_the_configured_retention()
    {
        await using var rig = Rig.Create(options =>
        {
            options.VisibilityTimeout = TimeSpan.FromSeconds(45);
            options.DeadLetterRetention = TimeSpan.FromDays(7);
        });

        await TryStartAsync(rig, Endpoint("orders"));

        await Assert.That(rig.Broker.Attributes("orders")["VisibilityTimeout"]).IsEqualTo("45");
        await Assert.That(rig.Broker.Attributes("orders-dead-letter")["VisibilityTimeout"]).IsEqualTo("45");
        await Assert.That(rig.Broker.Attributes("orders-dead-letter")["MessageRetentionPeriod"]).IsEqualTo("604800");
    }

    [Test]
    public async Task Name_the_dead_letter_queue_with_the_configured_suffix()
    {
        await using var rig = Rig.Create(options => options.DeadLetterQueueSuffix = "-dlq");

        await TryStartAsync(rig, Endpoint("orders"));
        await TryStartAsync(rig, Endpoint("audit.fifo", ordered: true));

        await Assert.That(rig.Broker.Exists("orders-dlq")).IsTrue();
        await Assert.That(rig.Broker.Exists("audit-dlq.fifo")).IsTrue();
    }

    [Test]
    public async Task Create_nothing_that_it_does_not_need_when_both_queues_exist()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("orders-dead-letter");
        rig.Broker.CreateQueue("orders", new Dictionary<string, string> { ["RedrivePolicy"] = RedrivePolicy(rig.Broker.Arn("orders-dead-letter")) });

        var started = await TryStartAsync(rig, Endpoint("orders"));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Never_change_delete_or_tag_a_queue_that_exists()
    {
        await using var rig = Rig.Create();
        var attributes = new Dictionary<string, string> { ["VisibilityTimeout"] = "77", ["MessageRetentionPeriod"] = "1000", ["DelaySeconds"] = "5" };
        rig.Broker.CreateQueue("orders", attributes);
        var before = rig.Broker.Attributes("orders");

        await using var consumer = await rig.StartAsync(Rig.Endpoint("orders"), new Recorder().Processor);
        await consumer.StopAsync(CancellationToken.None);

        await Assert.That(rig.Broker.Attributes("orders")).IsEquivalentTo(before);
        var methods = rig.Broker.Calls.Select(static call => call.Method).ToHashSet();
        await Assert.That(methods.Overlaps(["SetQueueAttributes", "DeleteQueue", "TagQueue", "UntagQueue", "PurgeQueue"])).IsFalse();
    }

    [Test]
    public async Task Take_the_dead_letter_queue_from_the_redrive_policy_of_an_existing_queue()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("parking-lot");
        rig.Broker.CreateQueue("orders", new Dictionary<string, string> { ["RedrivePolicy"] = RedrivePolicy(rig.Broker.Arn("parking-lot")) });
        var recorder = new Recorder((_, _, _) => Task.FromResult<Disposition>(new DeadLetter("Permanent", new ValidationError { Message = "no" })));
        await using var consumer = await rig.StartAsync(Rig.Endpoint("orders"), recorder.Processor);

        await rig.SendAsync("orders", "m-1");

        await Poll.UntilAsync(() => rig.Broker.Messages("parking-lot").Count == 1, "the dead letter in the queue the redrive policy names");
        await Assert.That(rig.Broker.Exists("orders-dead-letter")).IsFalse();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Take_the_dead_letter_queue_of_an_existing_queue_with_no_redrive_policy_from_its_conventional_name()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("orders");
        rig.Broker.CreateQueue("orders-dead-letter");
        var recorder = new Recorder((_, _, _) => Task.FromResult<Disposition>(new DeadLetter("Permanent", new ValidationError { Message = "no" })));
        await using var consumer = await rig.StartAsync(Rig.Endpoint("orders"), recorder.Processor);

        await rig.SendAsync("orders", "m-1");

        await Poll.UntilAsync(() => rig.Broker.Messages("orders-dead-letter").Count == 1, "the dead letter in the conventional queue");
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Create_the_missing_dead_letter_queue_of_an_existing_queue_and_leave_that_queue_as_it_is()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("orders");
        var before = rig.Broker.Attributes("orders");

        var started = await TryStartAsync(rig, Endpoint("orders"));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(Created(rig)).IsEquivalentTo(["orders-dead-letter"], CollectionOrdering.Matching);
        await Assert.That(rig.Broker.Attributes("orders")).IsEquivalentTo(before);
    }

    [Test]
    public async Task Refuse_a_queue_that_does_not_exist_when_creating_queues_is_turned_off()
    {
        await using var rig = Rig.Create(options => options.CreateTopology = false);

        var error = await RefusedAsync(rig, Endpoint("orders"));

        await Assert.That(error is NotFoundError { Code: "QUEUE_NOT_FOUND", ResourceId: "orders" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
        await Assert.That(rig.Broker.QueueNames.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Refuse_a_queue_with_no_dead_letter_queue_when_creating_queues_is_turned_off()
    {
        await using var rig = Rig.Create(options => options.CreateTopology = false);
        rig.Broker.CreateQueue("orders");

        var error = await RefusedAsync(rig, Endpoint("orders"));

        await Assert.That(error is MessagingConfigurationError { Code: "DEAD_LETTER_QUEUE_MISSING" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Start_on_queues_that_exist_when_creating_queues_is_turned_off()
    {
        await using var rig = Rig.Create(options => options.CreateTopology = false);
        rig.Broker.CreateQueue("orders-dead-letter");
        rig.Broker.CreateQueue("orders");

        var started = await TryStartAsync(rig, Endpoint("orders"));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Refuse_a_redrive_policy_whose_dead_letter_queue_is_gone()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("parking-lot");
        rig.Broker.CreateQueue("orders", new Dictionary<string, string> { ["RedrivePolicy"] = RedrivePolicy(rig.Broker.Arn("parking-lot")) });
        await rig.Broker.Client.DeleteQueueAsync(new DeleteQueueRequest { QueueUrl = rig.Broker.Url("parking-lot") });

        var error = await RefusedAsync(rig, Endpoint("orders"));

        await Assert.That(error is MessagingConfigurationError { Code: "DEAD_LETTER_QUEUE_MISSING" }).IsTrue();
        await Assert.That(error.Message).Contains("parking-lot");
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Refuse_to_consume_a_standard_queue_in_order_and_create_nothing()
    {
        await using var rig = Rig.Create();

        var error = await RefusedAsync(rig, Endpoint("orders", ordered: true, window: 2));

        await Assert.That(error is MessagingConfigurationError { Code: "ORDERING_NEEDS_FIFO" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    [Arguments(11)]
    [Arguments(50)]
    public async Task Refuse_a_window_larger_than_SQS_hands_out_for_one_message_group(int window)
    {
        await using var rig = Rig.Create();

        var error = await RefusedAsync(rig, Endpoint("orders.fifo", ordered: true, window: window));

        await Assert.That(error is MessagingConfigurationError { Code: "WINDOW_TOO_LARGE" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Accept_a_window_of_ten()
    {
        await using var rig = Rig.Create();

        var started = await TryStartAsync(rig, Endpoint("orders.fifo", ordered: true, window: 10));

        await Assert.That(started.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Ignore_the_window_of_an_endpoint_that_is_not_ordered()
    {
        await using var rig = Rig.Create();

        var started = await TryStartAsync(rig, Endpoint("orders", ordered: false, window: 50));

        await Assert.That(started.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Refuse_a_queue_whose_dead_letter_queue_name_would_be_too_long()
    {
        await using var rig = Rig.Create();

        var error = await RefusedAsync(rig, Endpoint(new string('a', 69)));

        await Assert.That(error is MessagingConfigurationError { Code: "QUEUE_NAME_TOO_LONG" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Accept_a_queue_whose_dead_letter_queue_name_is_exactly_as_long_as_SQS_allows()
    {
        await using var rig = Rig.Create();

        var started = await TryStartAsync(rig, Endpoint(new string('a', 68)));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Exists(new string('a', 68) + "-dead-letter")).IsTrue();
    }

    [Test]
    public async Task Start_a_queue_with_a_long_name_when_its_redrive_policy_already_names_a_dead_letter_queue()
    {
        await using var rig = Rig.Create();
        var name = new string('a', 75);
        rig.Broker.CreateQueue("parking-lot");
        rig.Broker.CreateQueue(name, new Dictionary<string, string> { ["RedrivePolicy"] = RedrivePolicy(rig.Broker.Arn("parking-lot")) });

        var started = await TryStartAsync(rig, Endpoint(name));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Refuse_a_queue_with_a_long_name_that_has_no_dead_letter_queue_and_create_nothing_for_it()
    {
        await using var rig = Rig.Create();
        var name = new string('a', 75);
        rig.Broker.CreateQueue(name);

        var error = await RefusedAsync(rig, Endpoint(name));

        await Assert.That(error is MessagingConfigurationError { Code: "QUEUE_NAME_TOO_LONG" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
        await Assert.That(rig.Broker.Requests<GetQueueUrlRequest>("GetQueueUrl").Any(request => request.QueueName.Length > 80)).IsFalse();
    }

    [Test]
    public async Task Say_that_a_queue_with_a_long_name_has_no_dead_letter_queue_when_creating_queues_is_turned_off()
    {
        await using var rig = Rig.Create(options => options.CreateTopology = false);
        var name = new string('a', 75);
        rig.Broker.CreateQueue(name);

        var error = await RefusedAsync(rig, Endpoint(name));

        await Assert.That(error is MessagingConfigurationError { Code: "DEAD_LETTER_QUEUE_MISSING" }).IsTrue();
        await Assert.That(rig.Broker.Requests<GetQueueUrlRequest>("GetQueueUrl").Any(request => request.QueueName.Length > 80)).IsFalse();
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(-1, 1)]
    [Arguments(1, 0)]
    public async Task Refuse_an_endpoint_with_no_concurrency_or_no_window(int concurrency, int window)
    {
        await using var rig = Rig.Create();

        var error = await RefusedAsync(rig, Endpoint("orders", window: window, concurrency: concurrency));

        await Assert.That(error is MessagingConfigurationError { Code: "INVALID_ENDPOINT" }).IsTrue();
        await Assert.That(rig.Broker.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Consume_a_queue_by_its_url()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("orders-dead-letter");
        var url = rig.Broker.CreateQueue("orders");
        var recorder = new Recorder();
        await using var consumer = await rig.StartAsync(Rig.Endpoint(url), recorder.Processor);

        await rig.SendAsync("orders", "m-1");

        var delivery = await recorder.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(delivery.Source).IsEqualTo("orders");
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Never_create_a_queue_it_is_given_by_url()
    {
        await using var rig = Rig.Create();

        var error = await RefusedAsync(rig, Endpoint("http://sqs.fake.local/000000000000/ghost"));

        await Assert.That(error is NotFoundError { Code: "QUEUE_NOT_FOUND" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Keep_the_queue_that_won_when_another_process_creates_it_between_the_lookup_and_the_create()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("orders-dead-letter", new Dictionary<string, string> { ["VisibilityTimeout"] = "30", ["MessageRetentionPeriod"] = "1209600" });
        rig.Broker.CreateQueue("orders", new Dictionary<string, string> { ["VisibilityTimeout"] = "60" });
        rig.Broker.Fail(
            "GetQueueUrl",
            () => new QueueDoesNotExistException("not yet"),
            times: 1,
            when: request => request is GetQueueUrlRequest { QueueName: "orders" });

        var started = await TryStartAsync(rig, Endpoint("orders"));

        await Assert.That(started.IsSuccess).IsTrue();
        await Assert.That(rig.Broker.Attributes("orders")["VisibilityTimeout"]).IsEqualTo("60");
        await Assert.That(rig.Broker.Attributes("orders").ContainsKey("RedrivePolicy")).IsFalse();
    }

    [Test]
    public async Task Report_a_refused_lookup_as_forbidden_without_what_the_SDK_said()
    {
        await using var rig = Rig.Create();
        rig.Broker.Fail(
            "GetQueueUrl",
            () => new Amazon.SQS.AmazonSQSException(
                "User arn:aws:iam::123456789012:user/ci is not authorized on https://sqs.eu-west-1.amazonaws.com/123456789012/orders",
                Amazon.Runtime.ErrorType.Sender,
                "AccessDenied",
                "request-1",
                System.Net.HttpStatusCode.Forbidden));

        var error = await RefusedAsync(rig, Endpoint("orders"));

        await Assert.That(error is ForbiddenError { Code: "ACCESS_DENIED" }).IsTrue();
        await Assert.That(error.Message).DoesNotContain("123456789012");
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Report_a_failed_create_as_an_external_service_error_and_start_nothing()
    {
        await using var rig = Rig.Create();
        rig.Broker.Fail(
            "CreateQueue",
            () => new Amazon.SQS.AmazonSQSException("boom", Amazon.Runtime.ErrorType.Receiver, "InternalError", "request-1", System.Net.HttpStatusCode.InternalServerError));

        var error = await RefusedAsync(rig, Endpoint("orders"));

        await Assert.That(error is ExternalServiceError { Code: "InternalError", ServiceName: "aws_sqs" }).IsTrue();
        await Assert.That(rig.Broker.Count("ReceiveMessage")).IsEqualTo(0);
    }

    [Test]
    public async Task Resolve_the_same_queue_name_only_once_for_all_consumers()
    {
        await using var rig = Rig.Create();
        rig.Broker.CreateQueue("orders-dead-letter");
        rig.Broker.CreateQueue("orders");

        await using var first = await rig.StartAsync(Rig.Endpoint("orders"), new Recorder().Processor);
        var lookups = rig.Broker.Count("GetQueueUrl");
        await using var second = await rig.StartAsync(Rig.Endpoint("orders"), new Recorder().Processor);

        await Assert.That(rig.Broker.Count("GetQueueUrl")).IsEqualTo(lookups);
    }
}
