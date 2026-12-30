using System.Reflection;
using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsLoggingShould
{
    private static readonly Dictionary<int, LogLevel> Levels = new()
    {
        [701] = LogLevel.Information,
        [702] = LogLevel.Information,
        [703] = LogLevel.Warning,
        [704] = LogLevel.Error,
        [705] = LogLevel.Information,
        [706] = LogLevel.Debug,
        [707] = LogLevel.Error,
        [708] = LogLevel.Debug,
        [709] = LogLevel.Warning,
        [710] = LogLevel.Warning,
        [711] = LogLevel.Warning,
        [712] = LogLevel.Warning,
        [713] = LogLevel.Debug,
        [714] = LogLevel.Debug,
        [715] = LogLevel.Debug,
        [716] = LogLevel.Debug,
        [717] = LogLevel.Warning,
        [718] = LogLevel.Information,
        [719] = LogLevel.Warning,
        [720] = LogLevel.Warning,
        [721] = LogLevel.Warning,
        [722] = LogLevel.Debug,
        [723] = LogLevel.Warning,
        [724] = LogLevel.Information,
        [725] = LogLevel.Warning,
        [726] = LogLevel.Warning,
        [727] = LogLevel.Warning,
    };

    // What a log method may carry: names, ids, counts and codes. Never a body, a header, an error, or an exception.
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "logger", "queue", "code", "messageId", "sqsMessageId", "deadLetterQueue", "operation", "reason", "exceptionType",
        "count", "concurrency", "ordered", "retryInSeconds", "ageMinutes",
    };

    private static List<(MethodInfo Method, LoggerMessageAttribute Attribute)> Events() =>
    [
        .. typeof(SqsLog)
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Select(static method => (Method: method, Attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(static pair => pair.Attribute is not null)
            .Select(static pair => (pair.Method, pair.Attribute!)),
    ];

    private static async Task AssertQuietAsync(Rig rig)
    {
        await Assert.That(rig.Logs.Entries.All(static entry => entry.Exception is null)).IsTrue();
        await Assert.That(rig.Logs.Entries.All(static entry => entry.Category == "rig" || entry.Category == "DarkPeak.Functional.Messaging.AmazonSqs")).IsTrue();
    }

    [Test]
    public async Task Use_event_ids_701_to_799_once_each_with_a_name_that_says_sqs()
    {
        var events = Events();

        await Assert.That(events.Count).IsGreaterThan(0);
        await Assert.That(events.Select(static pair => pair.Attribute.EventId).Distinct().Count()).IsEqualTo(events.Count);
        await Assert.That(events.All(static pair => pair.Attribute.EventId is >= 701 and <= 799)).IsTrue();
        await Assert.That(events.All(static pair => pair.Attribute.EventName is { } name && name.StartsWith("Sqs", StringComparison.Ordinal))).IsTrue();
        await Assert.That(events.Select(static pair => pair.Attribute.EventName).Distinct().Count()).IsEqualTo(events.Count);
    }

    [Test]
    public async Task Decide_the_level_of_every_event_so_that_what_happens_per_message_stays_quiet()
    {
        var events = Events().ToDictionary(static pair => pair.Attribute.EventId, static pair => pair.Attribute.Level);

        await Assert.That(events.Keys.Order().ToArray()).IsEquivalentTo(Levels.Keys.Order().ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var different = Levels.Where(pair => events[pair.Key] != pair.Value).Select(pair => $"{pair.Key}: {events[pair.Key]} instead of {pair.Value}").ToList();
        await Assert.That(different).IsEmpty();
    }

    [Test]
    public async Task Carry_only_names_ids_codes_and_counts_and_never_an_exception()
    {
        var offenders = new List<string>();
        foreach (var (method, attribute) in Events())
        {
            var parameters = method.GetParameters();
            if (parameters.Length == 0 || parameters[0].ParameterType != typeof(ILogger))
                offenders.Add($"{attribute.EventId}: the first parameter is not the logger");

            foreach (var parameter in parameters.Where(static parameter => !Allowed.Contains(parameter.Name ?? string.Empty)))
                offenders.Add($"{attribute.EventId}: {parameter.Name}");

            foreach (var parameter in parameters.Where(static parameter => typeof(Exception).IsAssignableFrom(parameter.ParameterType)))
                offenders.Add($"{attribute.EventId}: an exception ({parameter.Name})");
        }

        await Assert.That(offenders).IsEmpty();
    }

    [Test]
    public async Task Log_that_a_consumer_started_and_that_it_stopped()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();

        var consumer = await rig.StartAsync(Rig.Endpoint(queue, concurrency: 3), new Recorder().Processor);
        await consumer.StopAsync(CancellationToken.None);

        var started = rig.Logged(701).Single();
        await Assert.That(started.Level).IsEqualTo(LogLevel.Information);
        await Assert.That(started.Message).Contains(queue);
        await Assert.That(started.Message).Contains("concurrency 3");
        await Assert.That(started.Message).Contains("ordered: False");
        await Assert.That(rig.Logged(702).Single().Message).Contains(queue);
        await AssertQuietAsync(rig);
    }

    [Test]
    public async Task Log_the_queues_it_creates_and_the_queue_it_finds_already_there()
    {
        await using var rig = Rig.Create();
        var endpoint = Rig.Endpoint("billing");

        await rig.StartAsync(endpoint, new Recorder().Processor);
        await rig.StartAsync(endpoint, new Recorder().Processor);

        await Assert.That(rig.Logged(705).Select(static entry => entry.Message).ToArray())
            .IsEquivalentTo(["Created SQS queue billing-dead-letter.", "Created SQS queue billing."], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Logged(706).Single().Message).Contains("billing");
        await Assert.That(rig.Logged(706).Single().Level).IsEqualTo(LogLevel.Debug);
        await AssertQuietAsync(rig);
    }

    [Test]
    public async Task Log_a_dead_lettered_message_by_its_id_and_its_queues_and_never_by_its_error()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = new Recorder((_, _, _) => Task.FromResult<Disposition>(Rig.Poison("secret-error-text for 4111-1111-1111-1111")));
        await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await Poll.UntilAsync(() => rig.Logged(708).Count == 1, "the dead letter to be logged");

        var logged = rig.Logged(708).Single().Message;
        await Assert.That(logged).Contains("m-1");
        await Assert.That(logged).Contains(queue);
        await Assert.That(logged).Contains(Rig.DeadLettersOf(queue));
        await Assert.That(logged).DoesNotContain("secret-error-text");
        await Assert.That(logged).DoesNotContain("4111-1111-1111-1111");
        await AssertQuietAsync(rig);
    }

    [Test]
    public async Task Log_a_processor_that_threw_by_the_type_of_its_exception_and_never_by_its_text()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        var recorder = new Recorder((_, call, _) => call == 1
            ? throw new InvalidOperationException("secret-processor-text at https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue")
            : Task.FromResult<Disposition>(new Acknowledge()));
        await rig.StartAsync(Rig.Endpoint(queue), recorder.Processor);

        await rig.SendAsync(queue, "m-1");
        await Poll.UntilAsync(() => rig.Logged(712).Count == 1, "the failed processor to be logged");
        await recorder.SeenAsync(2);

        var logged = rig.Logged(712).Single().Message;
        await Assert.That(logged).Contains("InvalidOperationException");
        await Assert.That(logged).Contains("m-1");
        await Assert.That(logged).Contains(queue);
        await Assert.That(logged).DoesNotContain("secret");
        await Assert.That(logged).DoesNotContain("123456789012");
        await AssertQuietAsync(rig);
    }

    [Test]
    public async Task Log_a_rejected_send_by_its_queue_and_code_and_never_by_the_text_of_the_service()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Fail("SendMessage", () => Rig.ServiceError("InvalidParameterValue", System.Net.HttpStatusCode.BadRequest), times: 1);

        var sent = await rig.Transport.SendAsync(ContractSupport.Message(queue, "m-1", null), CancellationToken.None);

        await Assert.That(sent is Failure<Unit, Error>).IsTrue();
        var logged = rig.Logged(722).Single();
        await Assert.That(logged.Level).IsEqualTo(LogLevel.Debug);
        await Assert.That(logged.Message).Contains(queue);
        await Assert.That(logged.Message).Contains("InvalidParameterValue");
        await Assert.That(logged.Message).DoesNotContain("secret-queue");
        await Assert.That(logged.Message).DoesNotContain("123456789012");
        await AssertQuietAsync(rig);
    }
}
