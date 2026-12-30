using System.Reflection;
using System.Text;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// What the transport lets out: a log line or an error never carries a payload, a header value, an ordering key, a correlation id, a session id or the
// text an SDK exception brings with it (it can hold entity paths and tracking ids). The structural test pins what a log event can even take; the others
// run the paths that log and the paths that fail with secrets planted everywhere.
public sealed class ServiceBusSafetyShould
{
    private const string Card = "4111-1111-1111-1111";
    private const string HeaderValue = "secret-header-value";
    private const string Key = "secret-ordering-key";
    private const string Correlation = "secret-correlation";
    private const string SdkText = "SDK-SECRET-TEXT sb://secret-namespace.servicebus.windows.net/queue;SessionId=secret-ordering-key";

    private static readonly string[] Secrets = [Card, HeaderValue, Key, Correlation, "SDK-SECRET-TEXT", "secret-namespace"];

    // What a log event may be given: names of things the caller configured, the logical message id, counters, durations and the failure's reason.
    private static readonly HashSet<string> AllowedParameters =
    [
        "logger", "consumer", "queue", "ordered", "maxConcurrency", "window", "reason", "exceptionType", "delay", "why", "messageId", "attempt",
        "action", "maxDuration", "gracePeriod", "count",
    ];

    [Test]
    public async Task Allow_a_log_event_nothing_that_could_carry_a_secret()
    {
        var events = typeof(ServiceBusLog)
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(candidate => candidate.Attribute is not null)
            .ToArray();

        await Assert.That(events.Length).IsGreaterThan(25);
        foreach (var (method, attribute) in events)
        {
            await Assert.That(attribute!.EventId is >= 401 and <= 499).IsTrue();
            foreach (var parameter in method.GetParameters())
            {
                await Assert.That(AllowedParameters.Contains(parameter.Name!)).IsTrue();
                await Assert.That(typeof(Exception).IsAssignableFrom(parameter.ParameterType)).IsFalse();
            }
        }

        await Assert.That(events.Select(candidate => candidate.Attribute!.EventId).Distinct().Count()).IsEqualTo(events.Length);
    }

    [Test]
    public async Task Never_log_what_a_message_carries_or_what_the_sdk_says_while_consuming_a_queue()
    {
        await using var rig = Rig.Create(fakeClock: true);
        rig.AddQueue();
        var receives = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            switch (operation)
            {
                case "receive" when Interlocked.Increment(ref receives) == 1:
                case "schedule":
                case "deadletter":
                case "complete":
                    throw new ServiceBusException(SdkText, ServiceBusFailureReason.ServiceCommunicationProblem);
            }
        };

        var recorder = new Recorder((delivery, _, _) => delivery.MessageId switch
        {
            "m-throws" when delivery.DeliveryAttempt == 1 => throw new InvalidOperationException($"{SdkText} {Card}"),
            "m-delays" => Task.FromResult<Disposition>(new Redeliver(TimeSpan.FromSeconds(5))),
            "m-dead" => Task.FromResult<Disposition>(new DeadLetter("rejected", new InternalError { Message = $"boom {Card}" })),
            _ => Task.FromResult<Disposition>(new Acknowledge()),
        });
        await rig.StartAsync("q", recorder.Processor, concurrency: 4);
        foreach (var id in new[] { "m-throws", "m-delays", "m-dead", "m-acked" })
            await SendSensitiveAsync(rig, "q", id, Key);

        int[] expected = [405, 415, 416, 417, 418];
        await Eventually.AdvanceUntilAsync(
            rig.Clock, TimeSpan.FromMilliseconds(500), () => expected.All(id => rig.Log.With(id).Length > 0), "every kind of failure has been logged");

        await AssertSafeAsync(rig.Log);
    }

    [Test]
    public async Task Never_log_an_ordering_key_or_what_the_sdk_says_while_consuming_a_session_queue()
    {
        await using var rig = Rig.Create(fakeClock: true);
        var queue = rig.AddQueue(sessions: true);
        var completes = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "complete" && Interlocked.Increment(ref completes) == 1)
                throw new ServiceBusException(SdkText, ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder(async (_, call, _) =>
        {
            if (call == 2)
                await hold.Task;

            return new Acknowledge();
        });
        await SendSensitiveAsync(rig, "q", "A1", Key);
        await SendSensitiveAsync(rig, "q", "A2", Key);
        await rig.StartAsync("q", recorder.Processor, ordered: true, window: 1);

        // The first completion is not confirmed (the session is given up), then the session lock is lost while the second delivery runs.
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromMilliseconds(500), () => recorder.Calls >= 2, "A1 is delivered again");
        queue.RevokeSession(Key);
        hold.SetResult();
        await Eventually.AdvanceUntilAsync(
            rig.Clock, TimeSpan.FromMilliseconds(500), () => rig.Log.With(410).Length > 0 && rig.Log.With(431).Length > 0, "the lost session and the unsettled one are logged");

        await AssertSafeAsync(rig.Log);
    }

    [Test]
    public async Task Never_log_a_reply_session_or_a_dead_letters_content()
    {
        await using var rig = Rig.Create(fakeClock: true, options => options with { ReplyQueue = "replies" });
        var replyQueue = rig.AddQueue("replies", sessions: true);
        var queue = rig.AddQueue();
        var completes = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "complete" && Interlocked.Increment(ref completes) == 1)
                throw new ServiceBusException(SdkText, ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var opened = await rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);
        var channel = ((Success<IReplyChannel, Error>)opened).Value;
        var session = channel.Address.Session!;
        await SendSensitiveAsync(rig, "replies", "reply-1", session);
        await Eventually.HoldsAsync(() => rig.Log.With(416).Length == 1, "the reply that cannot be completed is logged");
        replyQueue.RevokeSession(session);
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => rig.Log.With(410).Length == 1, "the lost session is logged");
        await channel.DisposeAsync();

        var dead = new Recorder((_, _, _) => Task.FromResult<Disposition>(new DeadLetter("rejected", new ValidationError { Message = $"card {Card}" })));
        var consumer = await rig.StartAsync("q", dead.Processor);
        await SendSensitiveAsync(rig, "q", "d-1", Key);
        await Eventually.HoldsAsync(() => queue.DeadCount == 1, "the message is dead-lettered");
        await consumer.StopAsync(CancellationToken.None);
        var taken = await rig.Transport.ReceiveDeadLettersAsync("q", 1, CancellationToken.None);
        _ = ((Success<IReadOnlyList<IDeadLetterLease>, Error>)taken).Value.Single();
        queue.RevokeLock("d-1");
        await Eventually.AdvanceUntilAsync(rig.Clock, TimeSpan.FromSeconds(5), () => rig.Log.With(423).Length == 1, "the lapsed lease is logged");

        await Assert.That(rig.Log.With(421).Length).IsEqualTo(1);
        await Assert.That(rig.Log.With(422).Length).IsEqualTo(1);
        await AssertSafeAsync(rig.Log, session);
    }

    [Test]
    public async Task Never_put_what_the_sdk_says_in_an_error_the_caller_sees()
    {
        await using var rig = Rig.Create(configure: options => options with { ReplyQueue = "replies" });
        rig.AddQueue();
        rig.AddQueue("replies", sessions: true);
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation is "send" or "send-batch" or "create-batch" or "peek" or "peek-dlq" or "receive-dlq" or "accept-session")
                throw new ServiceBusException(SdkText, ServiceBusFailureReason.GeneralError);
        };

        var errors = new List<Error>
        {
            ((Failure<Unit, Error>)await rig.Transport.SendAsync(Messages.Outbound("q", "m-1", null), CancellationToken.None)).Error,
            ((Failure<Unit, Error>)(await rig.Transport.SendBatchAsync([Messages.Outbound("q", "m-2")], CancellationToken.None)).Single()).Error,
            ((Failure<IReadOnlyList<DeadLetteredMessage>, Error>)await rig.Transport.PeekDeadLettersAsync("q", 1, CancellationToken.None)).Error,
            ((Failure<IReadOnlyList<IDeadLetterLease>, Error>)await rig.Transport.ReceiveDeadLettersAsync("q", 1, CancellationToken.None)).Error,
            ((Failure<IReplyChannel, Error>)await rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None)).Error,
            ((Failure<IConsumerHandle, Error>)await rig.Transport.StartConsumingAsync(
                new ConsumeEndpoint { Queue = "q", Name = "n" }, new Recorder().Processor, CancellationToken.None)).Error,
        };

        foreach (var error in errors)
        {
            var text = $"{error.Code} {error.Message} {string.Join(" ", error.Metadata?.Values.Select(value => value.ToString()) ?? [])}";
            foreach (var secret in Secrets)
                await Assert.That(text).DoesNotContain(secret);
        }

        await Assert.That(errors.Count).IsEqualTo(6);
    }

    [Test]
    [Arguments(Refusals.TooLarge)]
    [Arguments(Refusals.NotAllowed)]
    [Arguments(Refusals.Invalid)]
    [Arguments(Refusals.Unsupported)]
    [Arguments(Refusals.General)]
    public async Task Never_log_or_report_what_a_refused_batch_carries_while_its_messages_are_sent_one_at_a_time(string refusal)
    {
        await using var rig = Rig.Create();
        rig.AddQueue();
        rig.Bus.Refuse = message => message.ApplicationProperties.ContainsKey("x-poison") ? Refusals.Create(refusal, SdkText) : null;

        OutboundMessage Sensitive(string id, bool poison) => Messages.Outbound("q", id, null) with
        {
            Body = Encoding.UTF8.GetBytes($$"""{"card":"{{Card}}"}"""),
            CorrelationId = Correlation,
            Headers = poison
                ? new Dictionary<string, string> { ["x-tenant"] = HeaderValue, ["x-poison"] = HeaderValue }
                : new Dictionary<string, string> { ["x-tenant"] = HeaderValue },
        };

        var results = await rig.Transport.SendBatchAsync([Sensitive("m-1", false), Sensitive("m-2", true), Sensitive("m-3", false)], CancellationToken.None);

        var error = ((Failure<Unit, Error>)results[1]).Error;
        var text = $"{error.Code} {error.Message} {string.Join(" ", error.Metadata?.Values.Select(value => value.ToString()) ?? [])}";
        foreach (var secret in Secrets)
            await Assert.That(text).DoesNotContain(secret);

        await Assert.That(rig.Log.With(432).Length).IsEqualTo(1);
        await AssertSafeAsync(rig.Log);
    }

    private static async Task SendSensitiveAsync(Rig rig, string queue, string id, string key)
    {
        var message = Messages.Outbound(queue, id, key) with
        {
            Body = Encoding.UTF8.GetBytes($$"""{"card":"{{Card}}"}"""),
            CorrelationId = Correlation,
            Headers = new Dictionary<string, string> { ["x-tenant"] = HeaderValue },
        };

        var sent = await rig.Transport.SendAsync(message, CancellationToken.None);
        if (sent is Failure<Unit, Error>(var error))
            throw new InvalidOperationException($"Sending {id} failed: {error.Code}");
    }

    private static async Task AssertSafeAsync(CapturingLogger log, params string[] more)
    {
        var entries = log.Entries;
        await Assert.That(entries.Count).IsGreaterThan(0);
        foreach (var entry in entries)
        {
            await Assert.That(entry.Id.Id is >= 401 and <= 499).IsTrue();
            await Assert.That(entry.Exception).IsNull();
            var text = $"{entry.Message} {string.Join(" ", entry.Properties.Select(property => $"{property.Key}={property.Value}"))}";
            foreach (var secret in Secrets.Concat(more))
                await Assert.That(text).DoesNotContain(secret);
        }
    }
}
