using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsReplyShould
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(10);

    // A heartbeat every 10 seconds, a queue stale after a minute and a sweep every 30 seconds, so that a test moves the clock only a little.
    private static void Tight(SqsOptions options)
    {
        options.ReplyQueueHeartbeat = Period;
        options.ReplyQueueStaleAfter = TimeSpan.FromMinutes(1);
        options.ReplyQueueSweepInterval = TimeSpan.FromSeconds(30);
    }

    // The same, without the sweep of the background loop, for the tests that call the sweep themselves.
    private static void Manual(SqsOptions options)
    {
        Tight(options);
        options.SweepReplyQueues = false;
    }

    private static string Stamp(DateTimeOffset moment) => moment.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static string Ago(Rig rig, TimeSpan age) => Stamp(rig.Clock!.GetUtcNow() - age);

    private static async Task<IReplyChannel> OpenAsync(Rig rig) => await OpenAsync(rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None));

    private static async Task<IReplyChannel> OpenAsync(SqsReplyQueues replies) => await OpenAsync(replies.OpenAsync(new Recorder().Processor, CancellationToken.None));

    private static async Task<IReplyChannel> OpenAsync(Task<Result<IReplyChannel, Error>> opening)
    {
        var opened = await opening;
        return opened is Success<IReplyChannel, Error>(var channel)
            ? channel
            : throw new InvalidOperationException($"The reply channel did not open: {((Failure<IReplyChannel, Error>)opened).Error}");
    }

    private static async Task<Error> RefusedAsync(Rig rig)
    {
        var opened = await rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);
        return opened is Failure<IReplyChannel, Error>(var error) ? error : throw new InvalidOperationException("The reply channel opened.");
    }

    // Puts a queue on the broker as another instance of the application, or infrastructure code, would have left it.
    private static string Orphan(Rig rig, string name, string? role = "reply-queue", string? heartbeat = null)
    {
        var full = rig.Options.ReplyQueuePrefix + name;
        rig.Broker.CreateQueue(full);
        if (role is not null)
            rig.Broker.SetTag(full, "darkpeak-role", role);

        if (heartbeat is not null)
            rig.Broker.SetTag(full, "darkpeak-heartbeat", heartbeat);

        return full;
    }

    private static Task SweepAsync(SqsReplyQueues replies) => replies.SweepAsync(CancellationToken.None);

    // Moves the clock one period, which is when the heartbeat is due, and lets the loop answer it.
    private static Task BeatAsync(Rig rig) => rig.Clock!.AdvanceAsync(Period, Period);

    private static Task HeartbeatAsync(Rig rig, string queue, DateTimeOffset moment) =>
        Poll.UntilAsync(() => rig.Broker.Tags(queue)["darkpeak-heartbeat"] == Stamp(moment), $"the heartbeat of {queue} to read {moment:O}");

    // A call that something other than its caller cut short, as an HttpClient does when its own timeout elapses.
    private static TaskCanceledException Unrequested() => new("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");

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
    public async Task Open_a_private_tagged_queue_for_every_channel_and_address_replies_to_it()
    {
        await using var rig = Rig.Create(
            options =>
            {
                Manual(options);
                options.ReplyQueuePrefix = "replies-";
                options.ReplyMessageRetention = TimeSpan.FromMinutes(20);
                options.VisibilityTimeout = TimeSpan.FromSeconds(45);
            },
            fakeClock: true);

        var first = await OpenAsync(rig);
        var second = await OpenAsync(rig);

        await Assert.That(rig.Broker.QueueNames.Count).IsEqualTo(2);
        await Assert.That(first.Address.Destination).IsNotEqualTo(second.Address.Destination);
        await Assert.That(first.Address.Session).IsNull();
        foreach (var channel in new[] { first, second })
        {
            var name = channel.Address.Destination;
            await Assert.That(Regex.IsMatch(name, "^replies-[0-9a-f]{32}$")).IsTrue();
            await Assert.That(rig.Broker.Attributes(name)["MessageRetentionPeriod"]).IsEqualTo("1200");
            await Assert.That(rig.Broker.Attributes(name)["VisibilityTimeout"]).IsEqualTo("45");
            await Assert.That(rig.Broker.Attributes(name).ContainsKey("RedrivePolicy")).IsFalse();

            var tags = rig.Broker.Tags(name);
            await Assert.That(tags["darkpeak-role"]).IsEqualTo("reply-queue");
            await Assert.That(tags["darkpeak-heartbeat"]).IsEqualTo(Stamp(rig.Clock!.GetUtcNow()));
            await Assert.That(Regex.IsMatch(tags["darkpeak-instance"], "^[0-9a-f]{32}$")).IsTrue();
        }

        await Assert.That(rig.Broker.Tags(first.Address.Destination)["darkpeak-instance"])
            .IsEqualTo(rig.Broker.Tags(second.Address.Destination)["darkpeak-instance"]);

        var other = await OpenAsync(rig.NewReplyQueues());
        await Assert.That(rig.Broker.Tags(other.Address.Destination)["darkpeak-instance"])
            .IsNotEqualTo(rig.Broker.Tags(first.Address.Destination)["darkpeak-instance"]);

        await Assert.That(rig.Logged(715).Count).IsEqualTo(3);
    }

    [Test]
    public async Task Delete_only_the_queue_of_the_channel_that_closes()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var abandoned = Orphan(rig, "abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(5)));
        var first = await OpenAsync(rig);
        var second = await OpenAsync(rig);
        var firstUrl = rig.Broker.Url(first.Address.Destination);

        await first.DisposeAsync();
        await first.DisposeAsync();

        await Assert.That(rig.Broker.Exists(first.Address.Destination)).IsFalse();
        await Assert.That(rig.Broker.Exists(second.Address.Destination)).IsTrue();
        await Assert.That(rig.Broker.Exists(abandoned)).IsTrue();
        var deletes = rig.Broker.Requests<DeleteQueueRequest>("DeleteQueue");
        await Assert.That(deletes.Count).IsEqualTo(1);
        await Assert.That(deletes[0].QueueUrl).IsEqualTo(firstUrl);
        await Assert.That(rig.Logged(716).Single().Message).Contains(first.Address.Destination);
    }

    [Test]
    public async Task Delete_the_queues_of_the_channels_that_are_still_open_when_the_transport_is_disposed()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var another = Orphan(rig, "another-instance", heartbeat: Ago(rig, TimeSpan.FromSeconds(1)));
        await OpenAsync(rig);
        await OpenAsync(rig);

        await rig.Transport.DisposeAsync();

        await Assert.That(rig.Broker.QueueNames.Single()).IsEqualTo(another);
    }

    [Test]
    public async Task Not_fail_when_the_queue_of_a_channel_is_already_gone()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var channel = await OpenAsync(rig);
        rig.Broker.Fail("DeleteQueue", () => new QueueDoesNotExistException("The specified queue does not exist."));

        await channel.DisposeAsync();

        await Assert.That(rig.Logged(716)).IsEmpty();
        await Assert.That(rig.Logged(717)).IsEmpty();
    }

    [Test]
    public async Task Report_a_delete_that_failed_without_failing_the_close_and_without_the_text_of_the_service()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var channel = await OpenAsync(rig);
        rig.Broker.Fail("DeleteQueue", () => Rig.ServiceError("InternalError"));

        await channel.DisposeAsync();

        var logged = rig.Logged(717).Single();
        await Assert.That(logged.Message).Contains(channel.Address.Destination);
        await Assert.That(logged.Message).Contains("InternalError");
        await Assert.That(logged.Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Broker.Count("DeleteQueue")).IsEqualTo(1);
    }

    [Test]
    public async Task Create_the_queue_without_tags_when_the_service_refuses_them_and_never_refresh_it()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        rig.Broker.Fail("CreateQueue", () => Rig.ServiceError("AccessDenied", HttpStatusCode.Forbidden), times: 1);

        var channel = await OpenAsync(rig);

        var requests = rig.Broker.Requests<CreateQueueRequest>("CreateQueue");
        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(requests[0].Tags.Count).IsEqualTo(3);
        await Assert.That(requests[1].Tags is null or { Count: 0 }).IsTrue();
        await Assert.That(requests[1].QueueName).IsEqualTo(requests[0].QueueName);
        await Assert.That(rig.Broker.Tags(channel.Address.Destination)).IsEmpty();

        var logged = rig.Logged(720).Single();
        await Assert.That(logged.Message).Contains("ACCESS_DENIED");
        await Assert.That(logged.Message).Contains(channel.Address.Destination);
        await Assert.That(logged.Message).DoesNotContain("secret-queue");

        await BeatAsync(rig);
        await BeatAsync(rig);
        await Poll.SettleAsync();
        await Assert.That(rig.Broker.Count("TagQueue")).IsEqualTo(0);
    }

    [Test]
    [Arguments("InternalError", HttpStatusCode.InternalServerError)]
    [Arguments("ServiceUnavailable", HttpStatusCode.ServiceUnavailable)]
    [Arguments("Throttling", HttpStatusCode.BadRequest)]
    public async Task Report_a_failure_that_got_no_answer_and_not_create_the_queue_again_without_tags(string code, HttpStatusCode status)
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        rig.Broker.Fail("CreateQueue", () => Rig.ServiceError(code, status), times: 1);

        var error = await RefusedAsync(rig);

        await Assert.That(error).IsTypeOf<ExternalServiceError>();
        await Assert.That(error.Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(1);
        await Assert.That(rig.Broker.QueueNames).IsEmpty();
        await Assert.That(rig.Broker.Count("ReceiveMessage")).IsEqualTo(0);
        await Assert.That(rig.Logged(720)).IsEmpty();
    }

    [Test]
    public async Task Report_a_timeout_when_something_other_than_the_caller_cuts_the_creation_of_the_queue_short()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        rig.Broker.Fail("CreateQueue", Unrequested, times: 1);

        var error = await RefusedAsync(rig);

        await Assert.That(error).IsTypeOf<ExternalServiceError>();
        await Assert.That(error.Code).IsEqualTo("TIMEOUT");
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(1);
        await Assert.That(rig.Broker.QueueNames).IsEmpty();
    }

    [Test]
    public async Task Let_the_cancellation_of_the_caller_end_the_opening_of_a_channel()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        var opening = rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, cancel.Token);

        await Assert.That(await CancelledAsync(opening)).IsTrue();
        await Assert.That(rig.Broker.QueueNames).IsEmpty();
    }

    [Test]
    public async Task Close_the_channel_that_was_still_opening_when_the_transport_was_disposed_and_fail_the_opening()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var replies = rig.NewReplyQueues();
        var gate = rig.Broker.Hold("CreateQueue");
        var opening = replies.OpenAsync(new Recorder().Processor, CancellationToken.None);
        await Poll.UntilAsync(() => gate.Entered == 1, "the creation of the queue to be in flight");

        await replies.DisposeAsync();
        gate.Release();
        var opened = await opening;

        await Assert.That(opened is Failure<IReplyChannel, Error>(var error) && error.Code == "TRANSPORT_DISPOSED").IsTrue();
        await Assert.That(rig.Broker.QueueNames).IsEmpty();
    }

    [Test]
    public async Task Not_open_a_channel_once_the_transport_is_disposed()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var replies = rig.NewReplyQueues();
        await replies.DisposeAsync();

        var opened = await replies.OpenAsync(new Recorder().Processor, CancellationToken.None);

        await Assert.That(opened is Failure<IReplyChannel, Error>(var error) && error is MessagingConfigurationError { Code: "TRANSPORT_DISPOSED" }).IsTrue();
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Report_a_forbidden_error_when_the_service_refuses_the_queue_even_without_tags()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        rig.Broker.Fail("CreateQueue", () => Rig.ServiceError("AccessDenied", HttpStatusCode.Forbidden));

        var error = await RefusedAsync(rig);

        await Assert.That(error).IsTypeOf<ForbiddenError>();
        await Assert.That(error.Code).IsEqualTo("ACCESS_DENIED");
        await Assert.That(rig.Broker.Count("CreateQueue")).IsEqualTo(2);
        await Assert.That(rig.Broker.QueueNames).IsEmpty();
    }

    [Test]
    public async Task Drop_a_reply_that_its_processor_dead_letters_because_a_reply_queue_has_no_dead_letter_queue()
    {
        await using var rig = Rig.Create(Manual);
        var processor = new Recorder((_, _, _) => Task.FromResult<Disposition>(Rig.Poison()));
        var channel = await OpenAsync(rig.NewReplyQueues().OpenAsync(processor.Processor, CancellationToken.None));

        await rig.SendAsync(channel.Address.Destination, "reply-1");
        await processor.SeenAsync(1);
        await Poll.UntilAsync(() => rig.Broker.Messages(channel.Address.Destination).Count == 0, "the reply to be dropped");

        await Assert.That(rig.Logged(725).Count).IsEqualTo(1);
        await Assert.That(rig.Logged(725).Single().Message).Contains(channel.Address.Destination);
        await Assert.That(rig.Broker.QueueNames.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Refresh_the_heartbeat_of_every_open_channel_each_period_and_change_no_other_tag()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var start = rig.Clock!.GetUtcNow();
        var first = await OpenAsync(rig);
        var second = await OpenAsync(rig);

        await BeatAsync(rig);
        await HeartbeatAsync(rig, first.Address.Destination, start + Period);
        await HeartbeatAsync(rig, second.Address.Destination, start + Period);

        await BeatAsync(rig);
        await HeartbeatAsync(rig, first.Address.Destination, start + (2 * Period));
        await HeartbeatAsync(rig, second.Address.Destination, start + (2 * Period));

        var requests = rig.Broker.Requests<TagQueueRequest>("TagQueue");
        await Assert.That(requests.Count).IsEqualTo(4);
        await Assert.That(requests.All(static request => request.Tags.Count == 1 && request.Tags.ContainsKey("darkpeak-heartbeat"))).IsTrue();
        await Assert.That(rig.Broker.Tags(first.Address.Destination)["darkpeak-role"]).IsEqualTo("reply-queue");
        await Assert.That(rig.Broker.Tags(first.Address.Destination).Count).IsEqualTo(3);
    }

    [Test]
    public async Task Go_on_refreshing_after_a_heartbeat_that_failed()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var start = rig.Clock!.GetUtcNow();
        var channel = await OpenAsync(rig);
        rig.Broker.Fail("TagQueue", () => new RequestThrottledException("Slow down at https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue"), times: 1);

        await BeatAsync(rig);
        await Poll.UntilAsync(() => rig.Logged(721).Count == 1, "the failed heartbeat to be logged");

        var logged = rig.Logged(721).Single();
        await Assert.That(logged.Message).Contains("THROTTLED");
        await Assert.That(logged.Message).Contains(channel.Address.Destination);
        await Assert.That(logged.Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Broker.Tags(channel.Address.Destination)["darkpeak-heartbeat"]).IsEqualTo(Stamp(start));

        await BeatAsync(rig);
        await HeartbeatAsync(rig, channel.Address.Destination, start + (2 * Period));
    }

    [Test]
    public async Task Go_on_refreshing_after_a_heartbeat_that_something_other_than_the_caller_cut_short()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var start = rig.Clock!.GetUtcNow();
        var channel = await OpenAsync(rig);
        rig.Broker.Fail("TagQueue", Unrequested, times: 1);

        await BeatAsync(rig);
        await Poll.UntilAsync(() => rig.Logged(721).Count == 1, "the failed heartbeat to be logged");

        await Assert.That(rig.Logged(721).Single().Message).Contains("TIMEOUT");
        await BeatAsync(rig);
        await HeartbeatAsync(rig, channel.Address.Destination, start + (2 * Period));
    }

    [Test]
    public async Task Go_on_refreshing_after_a_sweep_that_something_other_than_the_caller_cut_short()
    {
        await using var rig = Rig.Create(Tight, fakeClock: true);
        var start = rig.Clock!.GetUtcNow();
        rig.Broker.Fail("ListQueues", Unrequested, times: 1);

        var channel = await OpenAsync(rig);
        await Poll.UntilAsync(() => rig.Logged(719).Count == 1, "the failed sweep to be logged");

        await BeatAsync(rig);
        await HeartbeatAsync(rig, channel.Address.Destination, start + Period);
    }

    [Test]
    public async Task Run_one_heartbeat_loop_however_often_channels_come_and_go()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var start = rig.Clock!.GetUtcNow();
        var first = await OpenAsync(rig);
        await first.DisposeAsync();

        // The loop is still waiting for its first tick, so this channel joins it instead of starting a second loop.
        var second = await OpenAsync(rig);
        await BeatAsync(rig);
        await HeartbeatAsync(rig, second.Address.Destination, start + Period);
        await Poll.SettleAsync();
        await Assert.That(rig.Broker.Count("TagQueue")).IsEqualTo(1);

        // Nothing is open at the next tick, so the loop ends, and the channel that opens after it starts a new one.
        await second.DisposeAsync();
        await BeatAsync(rig);
        await Poll.SettleAsync();
        var third = await OpenAsync(rig);
        await BeatAsync(rig);
        await HeartbeatAsync(rig, third.Address.Destination, start + (3 * Period));
        await Poll.SettleAsync();

        await Assert.That(rig.Broker.Count("TagQueue")).IsEqualTo(2);
    }

    [Test]
    [Arguments("reply-queue", 3600, true)]
    [Arguments("reply-queue", 60, true)]
    [Arguments("reply-queue", 59, false)]
    [Arguments("reply-queue", 0, false)]
    [Arguments("reply-queue", -3600, false)]
    [Arguments("another-role", 3600, false)]
    [Arguments(null, 3600, false)]
    public async Task Delete_a_queue_only_when_it_is_tagged_as_a_reply_queue_and_its_heartbeat_is_stale(string? role, int ageSeconds, bool deleted)
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var queue = Orphan(rig, "candidate", role, Ago(rig, TimeSpan.FromSeconds(ageSeconds)));
        var replies = rig.NewReplyQueues();

        await SweepAsync(replies);

        await Assert.That(rig.Broker.Exists(queue)).IsEqualTo(!deleted);
        await Assert.That(rig.Logged(718).Count).IsEqualTo(deleted ? 1 : 0);
        await Assert.That(rig.Logged(719)).IsEmpty();
    }

    [Test]
    public async Task Leave_a_queue_alone_that_has_no_heartbeat_tag_and_go_on_with_the_next_one()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var untouched = Orphan(rig, "a-no-heartbeat");
        var stale = Orphan(rig, "b-stale", heartbeat: Ago(rig, TimeSpan.FromHours(2)));

        await SweepAsync(rig.NewReplyQueues());

        await Assert.That(rig.Broker.Exists(untouched)).IsTrue();
        await Assert.That(rig.Broker.Exists(stale)).IsFalse();
        await Assert.That(rig.Logged(719)).IsEmpty();
    }

    [Test]
    [Arguments("")]
    [Arguments("yesterday")]
    [Arguments("-5")]
    [Arguments("1.5")]
    [Arguments(" 100")]
    [Arguments("99999999999999999999")]
    [Arguments("9223372036854775807")]
    [Arguments("253402300800")]
    public async Task Leave_a_queue_alone_whose_heartbeat_is_not_a_time_and_go_on_with_the_next_one(string heartbeat)
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var odd = Orphan(rig, "a-odd", heartbeat: heartbeat);
        var stale = Orphan(rig, "b-stale", heartbeat: Ago(rig, TimeSpan.FromHours(2)));

        await SweepAsync(rig.NewReplyQueues());

        await Assert.That(rig.Broker.Exists(odd)).IsTrue();
        await Assert.That(rig.Broker.Exists(stale)).IsFalse();
        await Assert.That(rig.Logged(719)).IsEmpty();
    }

    [Test]
    public async Task Never_sweep_a_queue_that_one_of_its_own_channels_has_open_however_old_its_heartbeat_looks()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var replies = rig.NewReplyQueues();
        var channel = await OpenAsync(replies);
        var name = channel.Address.Destination;
        rig.Broker.SetTag(name, "darkpeak-heartbeat", Ago(rig, TimeSpan.FromHours(5)));

        await SweepAsync(replies);

        await Assert.That(rig.Broker.Exists(name)).IsTrue();
        await Assert.That(rig.Broker.Count("DeleteQueue")).IsEqualTo(0);
    }

    [Test]
    public async Task Sweep_a_queue_that_belonged_to_a_channel_once_it_has_closed_and_its_heartbeat_is_stale()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var replies = rig.NewReplyQueues();
        var channel = await OpenAsync(replies);
        var name = channel.Address.Destination;
        rig.Broker.Fail("DeleteQueue", () => Rig.ServiceError("InternalError"), times: 1);
        await channel.DisposeAsync();
        rig.Clock!.Advance(TimeSpan.FromHours(2));

        await SweepAsync(replies);

        await Assert.That(rig.Broker.Exists(name)).IsFalse();
        await Assert.That(rig.Logged(718).Single().Message).Contains(name);
    }

    [Test]
    public async Task Read_every_page_of_the_queue_list_so_that_an_abandoned_queue_on_a_later_page_is_swept()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var alive = Ago(rig, TimeSpan.FromSeconds(30));
        for (var i = 0; i < 1000; i++)
            Orphan(rig, $"a-{i:D4}", heartbeat: alive);

        var abandoned = Orphan(rig, "z-abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(3)));

        await SweepAsync(rig.NewReplyQueues());

        await Assert.That(rig.Broker.Exists(abandoned)).IsFalse();
        await Assert.That(rig.Broker.QueueNames.Count).IsEqualTo(1000);
        var lists = rig.Broker.Requests<ListQueuesRequest>("ListQueues");
        await Assert.That(lists.Count).IsEqualTo(2);
        await Assert.That(lists[0].NextToken).IsNull();
        await Assert.That(lists[1].NextToken).IsNotNull();
        await Assert.That(lists.All(static request => request.QueueNamePrefix == "darkpeak-reply-" && request.MaxResults == 1000)).IsTrue();
    }

    [Test]
    public async Task Go_on_with_the_next_queue_when_one_vanishes_before_its_tags_are_read()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var vanishing = Orphan(rig, "a-vanishing", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        var abandoned = Orphan(rig, "b-abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.Fail("ListQueueTags", () => new QueueDoesNotExistException("The specified queue does not exist."), times: 1);

        await SweepAsync(rig.NewReplyQueues());

        await Assert.That(rig.Broker.Exists(vanishing)).IsTrue();
        await Assert.That(rig.Broker.Exists(abandoned)).IsFalse();
        await Assert.That(rig.Logged(719)).IsEmpty();
    }

    [Test]
    public async Task Go_on_with_the_next_queue_when_somebody_else_deleted_one_first()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        Orphan(rig, "a-first", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        var second = Orphan(rig, "b-second", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.Fail("DeleteQueue", () => new QueueDoesNotExistException("The specified queue does not exist."), times: 1);

        await SweepAsync(rig.NewReplyQueues());

        await Assert.That(rig.Broker.Exists(second)).IsFalse();
        await Assert.That(rig.Logged(717)).IsEmpty();
        await Assert.That(rig.Logged(719)).IsEmpty();
        await Assert.That(rig.Logged(718).Single().Message).Contains(second);
    }

    [Test]
    public async Task Report_a_delete_that_failed_and_go_on_with_the_next_queue()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var first = Orphan(rig, "a-first", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        var second = Orphan(rig, "b-second", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.Fail("DeleteQueue", () => Rig.ServiceError("InternalError"), times: 1);

        await SweepAsync(rig.NewReplyQueues());

        await Assert.That(rig.Broker.Exists(first)).IsTrue();
        await Assert.That(rig.Broker.Exists(second)).IsFalse();
        var logged = rig.Logged(717).Single();
        await Assert.That(logged.Message).Contains(first);
        await Assert.That(logged.Message).Contains("InternalError");
        await Assert.That(logged.Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Logged(718).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("ListQueues")]
    [Arguments("ListQueueTags")]
    [Arguments("DeleteQueue")]
    public async Task Stop_sweeping_after_a_call_the_role_may_not_make_and_say_so_once(string method)
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var abandoned = Orphan(rig, "abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.Fail(method, () => Rig.ServiceError("AccessDenied", HttpStatusCode.Forbidden));
        var replies = rig.NewReplyQueues();

        await SweepAsync(replies);
        var listed = rig.Broker.Count("ListQueues");
        await SweepAsync(replies);
        await SweepAsync(replies);

        await Assert.That(listed).IsEqualTo(1);
        await Assert.That(rig.Broker.Count("ListQueues")).IsEqualTo(1);
        await Assert.That(rig.Logged(719).Count).IsEqualTo(1);
        await Assert.That(rig.Logged(719).Single().Message).Contains("ACCESS_DENIED");
        await Assert.That(rig.Logged(719).Single().Message).DoesNotContain("secret-queue");
        await Assert.That(rig.Broker.Exists(abandoned)).IsTrue();
    }

    [Test]
    public async Task Sweep_again_at_the_next_sweep_after_a_failure_that_is_not_a_refusal()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var abandoned = Orphan(rig, "abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.Fail("ListQueues", () => new RequestThrottledException("Slow down"), times: 1);
        var replies = rig.NewReplyQueues();

        await SweepAsync(replies);

        await Assert.That(rig.Logged(719).Single().Message).Contains("THROTTLED");
        await Assert.That(rig.Broker.Exists(abandoned)).IsTrue();

        await SweepAsync(replies);

        await Assert.That(rig.Broker.Exists(abandoned)).IsFalse();
        await Assert.That(rig.Logged(719).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("ListQueues", 719)]
    [Arguments("ListQueueTags", 719)]
    [Arguments("DeleteQueue", 717)]
    public async Task Keep_sweeping_after_throttling_that_SQS_answers_with_403_and_not_take_it_for_a_refusal(string method, int eventId)
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var abandoned = Orphan(rig, "abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.Fail(method, () => Rig.ServiceError("ThrottlingException", HttpStatusCode.Forbidden), times: 1);
        var replies = rig.NewReplyQueues();

        await SweepAsync(replies);

        await Assert.That(rig.Logged(eventId).Single().Message).Contains("THROTTLED");
        await Assert.That(rig.Broker.Exists(abandoned)).IsTrue();

        await SweepAsync(replies);

        await Assert.That(rig.Broker.Exists(abandoned)).IsFalse();
        await Assert.That(rig.Logged(718).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("ListQueues", 719)]
    [Arguments("ListQueueTags", 719)]
    [Arguments("DeleteQueue", 717)]
    public async Task Sweep_again_after_a_call_that_something_other_than_the_caller_cut_short(string method, int eventId)
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var abandoned = Orphan(rig, "abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.Fail(method, Unrequested, times: 1);
        var replies = rig.NewReplyQueues();

        await SweepAsync(replies);

        await Assert.That(rig.Logged(eventId).Single().Message).Contains("TIMEOUT");
        await Assert.That(rig.Broker.Exists(abandoned)).IsTrue();

        await SweepAsync(replies);

        await Assert.That(rig.Broker.Exists(abandoned)).IsFalse();
    }

    [Test]
    public async Task Sweep_when_the_first_channel_opens_and_then_once_every_sweep_interval_by_the_prefix_of_the_options()
    {
        await using var rig = Rig.Create(
            options =>
            {
                Tight(options);
                options.ReplyQueuePrefix = "app-replies-";
            },
            fakeClock: true);

        var another = Orphan(rig, "another-instance", heartbeat: Ago(rig, TimeSpan.FromSeconds(5)));
        var untagged = Orphan(rig, "untagged", role: null, heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        rig.Broker.CreateQueue("darkpeak-reply-foreign");
        rig.Broker.SetTag("darkpeak-reply-foreign", "darkpeak-role", "reply-queue");
        rig.Broker.SetTag("darkpeak-reply-foreign", "darkpeak-heartbeat", Ago(rig, TimeSpan.FromHours(2)));

        // It sorts last, so that its deletion shows that the queues before it were looked at and kept.
        var crashed = Orphan(rig, "z-crashed-before", heartbeat: Ago(rig, TimeSpan.FromMinutes(5)));

        var channel = await OpenAsync(rig);

        await Poll.UntilAsync(() => !rig.Broker.Exists(crashed), "the queue of the crashed instance to be swept when the channel opened");
        await Assert.That(rig.Broker.Exists(another)).IsTrue();
        await Assert.That(rig.Broker.Exists(untagged)).IsTrue();
        await Assert.That(rig.Broker.Exists("darkpeak-reply-foreign")).IsTrue();
        await Assert.That(rig.Broker.Exists(channel.Address.Destination)).IsTrue();
        await Assert.That(rig.Broker.Count("ListQueues")).IsEqualTo(1);
        await Assert.That(rig.Broker.Requests<ListQueuesRequest>("ListQueues")[0].QueueNamePrefix).IsEqualTo("app-replies-");

        var later = Orphan(rig, "z-crashed-after", heartbeat: Ago(rig, TimeSpan.FromMinutes(5)));
        await BeatAsync(rig);
        await BeatAsync(rig);
        await Poll.SettleAsync();

        await Assert.That(rig.Broker.Count("ListQueues")).IsEqualTo(1);
        await Assert.That(rig.Broker.Exists(later)).IsTrue();

        await BeatAsync(rig);

        await Poll.UntilAsync(() => !rig.Broker.Exists(later), "the queue of the second crashed instance to be swept at the sweep interval");
        await Assert.That(rig.Broker.Count("ListQueues")).IsEqualTo(2);
        await Assert.That(rig.Broker.Exists(another)).IsTrue();
        await Assert.That(rig.Logged(718).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Not_sweep_when_sweeping_is_switched_off_and_still_refresh_its_own_queues()
    {
        await using var rig = Rig.Create(Manual, fakeClock: true);
        var start = rig.Clock!.GetUtcNow();
        var abandoned = Orphan(rig, "abandoned", heartbeat: Ago(rig, TimeSpan.FromHours(2)));
        var channel = await OpenAsync(rig);

        for (var beat = 1; beat <= 7; beat++)
            await BeatAsync(rig);

        await HeartbeatAsync(rig, channel.Address.Destination, start + (7 * Period));
        await Assert.That(rig.Broker.Count("ListQueues")).IsEqualTo(0);
        await Assert.That(rig.Broker.Exists(abandoned)).IsTrue();
    }
}
