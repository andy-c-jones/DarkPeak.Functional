using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// Starting a consumer: what is refused up front, what only shows later, and that the transport never creates an entity.
public sealed class ServiceBusStartShould
{
    [Test]
    public async Task Refuse_a_consumer_that_cannot_run_without_asking_the_broker_anything()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();

        var errors = new[]
        {
            await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "  ", Name = "n" }),
            await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "q", Name = "n", MaxConcurrency = 0 }),
            await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "q", Name = "n", Ordered = true, MaxInFlightPerKey = 0 }),
        };

        await Assert.That(string.Join(",", errors.Select(error => error.Code))).IsEqualTo("QUEUE_REQUIRED,CONCURRENCY_INVALID,WINDOW_INVALID");
        await Assert.That(errors.All(error => error is MessagingConfigurationError)).IsTrue();
        await Assert.That(rig.Bus.Entries()).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Say_so_when_the_queue_does_not_exist_and_never_create_it(bool ordered)
    {
        await using var rig = Rig.Create();

        var error = await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "missing", Name = "n", Ordered = ordered });

        await Assert.That(error).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(error.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(rig.Bus.Find("missing")).IsNull();
    }

    [Test]
    public async Task Say_so_when_the_session_setting_of_the_queue_does_not_match_the_endpoint()
    {
        await using var rig = Rig.Create();
        rig.AddQueue("plain");
        rig.AddQueue("sessions", sessions: true);

        var orderedOnPlain = await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "plain", Name = "n", Ordered = true });
        var unorderedOnSessions = await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "sessions", Name = "n" });

        await Assert.That(orderedOnPlain).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(orderedOnPlain.Code).IsEqualTo("BROKER_REJECTED");
        await Assert.That(unorderedOnSessions).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(unorderedOnSessions.Code).IsEqualTo("BROKER_REJECTED");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Say_so_when_the_connection_does_not_reach_the_queue(bool ordered)
    {
        await using var rig = Rig.Create();
        rig.AddQueue("q", sessions: ordered);
        rig.Bus.EntityPath = "another";

        var error = await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "q", Name = "n", Ordered = ordered });

        await Assert.That(error).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(error.Code).IsEqualTo("INVALID_REQUEST");
    }

    [Test]
    public async Task Say_so_when_the_credential_is_refused_without_repeating_what_the_sdk_said()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "peek")
                throw new UnauthorizedAccessException("the token for tenant 9c1f is not valid");
        };

        var error = await FailureOfAsync(rig, new ConsumeEndpoint { Queue = "q", Name = "n" });

        await Assert.That(error).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(error.Code).IsEqualTo("UNAUTHORIZED");
        await Assert.That(error.Message).DoesNotContain("9c1f");
    }

    [Test]
    public async Task Start_anyway_when_the_check_fails_for_a_reason_that_may_pass_and_say_so_in_the_log()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        var checks = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "peek" && Interlocked.Increment(ref checks) == 1)
                throw new ServiceBusException("the service is busy", ServiceBusFailureReason.ServiceBusy);
        };

        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor);
        await rig.SendAsync("q", "m-1");
        await recorder.NextAsync();

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
        var skipped = rig.Log.With(430).Single();
        await Assert.That(skipped.Property("Reason")).IsEqualTo("ServiceBusy");
        await Assert.That(skipped.Property("ExceptionType")).IsEqualTo(nameof(ServiceBusException));
    }

    [Test]
    public async Task Release_the_receiver_it_used_for_the_check_and_leave_the_queue_as_it_was()
    {
        await using var rig = Rig.Create();
        var queue = rig.AddQueue(sessions: true);
        await rig.SendAsync("q", "A1", key: "A");

        var recorder = new Recorder();
        var consumer = await rig.StartAsync("q", recorder.Processor, ordered: true);
        await recorder.NextAsync();
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the message is completed");
        await consumer.StopAsync(CancellationToken.None);

        // Every session taken, the check's included, is released again, and the check receives nothing.
        var journal = rig.Bus.Entries();
        await Assert.That(journal.Count(entry => entry == "accept-session q")).IsEqualTo(2);
        await Assert.That(journal.Count(entry => entry == "release-session q")).IsEqualTo(2);
        await Assert.That(journal.Count(entry => entry.StartsWith("receive q A1"))).IsEqualTo(1);
    }

    [Test]
    public async Task Throw_only_for_the_callers_cancellation()
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var thrown = await Capture.ThrownAsync(() => rig.Transport.StartConsumingAsync(
            new ConsumeEndpoint { Queue = "q", Name = "n" }, new Recorder().Processor, cancelled.Token));

        await Assert.That(thrown is OperationCanceledException).IsTrue();
    }

    private static async Task<Error> FailureOfAsync(Rig rig, ConsumeEndpoint endpoint)
    {
        var started = await rig.Transport.StartConsumingAsync(endpoint, new Recorder().Processor, CancellationToken.None);
        return started is Failure<IConsumerHandle, Error>(var error) ? error : throw new InvalidOperationException("The consumer started.");
    }
}
