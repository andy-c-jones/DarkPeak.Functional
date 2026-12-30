using System.Diagnostics;
using Confluent.Kafka;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.Kafka.Tests;

public sealed class KafkaTopicReadinessShould
{
    [Test]
    public async Task Wait_until_metadata_lists_a_topic_the_broker_did_not_know_at_first()
    {
        await using var broker = new MockKafka();
        var topic = $"late-{Guid.NewGuid():N}";
        var partitions = broker.Describe(MockKafka.Timeout).Topics.Single(t => t.Topic == "replies").Partitions.Count;
        var waits = new List<ErrorCode>();

        var pending = await KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(broker.Describe, new Dictionary<string, int> { [topic] = partitions }, reason =>
            {
                waits.Add(reason);
                broker.Declare(topic);
            }), MockKafka.Timeout, TimeProvider.System, CancellationToken.None);

        await Assert.That(pending).IsEqualTo(ErrorCode.NoError);
        await Assert.That(waits).IsEquivalentTo([ErrorCode.UnknownTopicOrPart]);
    }

    [Test]
    public async Task Give_up_with_the_last_reason_when_the_timeout_expires()
    {
        await using var broker = new MockKafka();
        var timeout = TimeSpan.FromMilliseconds(400);
        var watch = Stopwatch.StartNew();

        var pending = await KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(broker.Describe, new Dictionary<string, int> { [$"never-{Guid.NewGuid():N}"] = 1 }, _ => { }),
            timeout, TimeProvider.System, CancellationToken.None);

        await Assert.That(pending).IsEqualTo(ErrorCode.UnknownTopicOrPart);
        await Assert.That(watch.Elapsed).IsGreaterThanOrEqualTo(timeout);
        await Assert.That(watch.Elapsed).IsLessThan(MockKafka.Timeout);
    }

    [Test]
    public async Task Stop_waiting_when_cancelled()
    {
        await using var broker = new MockKafka();
        using var cancel = new CancellationTokenSource();

        await Assert.That(async () => await KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(broker.Describe, new Dictionary<string, int> { [$"never-{Guid.NewGuid():N}"] = 1 }, _ => cancel.Cancel()),
            MockKafka.Timeout, TimeProvider.System, cancel.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stop_waiting_while_a_metadata_call_is_blocked(bool cancel)
    {
        var clock = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Metadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(2);

        Metadata Describe(TimeSpan remaining)
        {
            entered.SetResult();
            try
            {
                return release.Task.GetAwaiter().GetResult();
            }
            finally
            {
                finished.SetResult();
            }
        }

        var pending = KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(Describe, new Dictionary<string, int> { ["topic"] = 2 }, _ => { }),
            MockKafka.Timeout, clock, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(limit);
            if (cancel)
            {
                await cancellation.CancelAsync();
                var thrown = await Assert.That(async () => await pending.WaitAsync(limit)).Throws<OperationCanceledException>();
                await Assert.That(thrown!.CancellationToken).IsEqualTo(cancellation.Token);
            }
            else
            {
                clock.Advance(MockKafka.Timeout);
                await Assert.That(await pending.WaitAsync(limit)).IsEqualTo(ErrorCode.Local_TimedOut);
            }
        }
        finally
        {
            release.SetResult(Listed(ErrorCode.NoError, 2, 1));
            await finished.Task.WaitAsync(limit);
        }
    }

    [Test]
    public async Task Reject_a_late_success()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        Metadata Describe(TimeSpan remaining)
        {
            calls++;
            clock.Advance(MockKafka.Timeout);
            return Listed(ErrorCode.NoError, 2, 1);
        }

        var reason = await KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(Describe, new Dictionary<string, int> { ["topic"] = 2 }, _ => { }),
            MockKafka.Timeout, clock, CancellationToken.None);

        await Assert.That(reason).IsEqualTo(ErrorCode.Local_TimedOut);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(1)]
    [Arguments(5)]
    public async Task Charge_setup_metadata_and_backoff_to_one_budget_and_never_poll_at_expiry(int advanceSeconds)
    {
        var clock = new FakeTimeProvider();
        var budgets = new List<TimeSpan>();
        var scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        Metadata Describe(TimeSpan remaining)
        {
            budgets.Add(remaining);
            clock.Advance(TimeSpan.FromSeconds(3));
            return Listed(ErrorCode.NoError, 2, budgets.Count == 1 ? -1 : 1);
        }

        var pending = KafkaTopicReadiness.WaitAsync(async readiness =>
        {
            try
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                var poll = readiness.PollAsync(Describe, new Dictionary<string, int> { ["topic"] = 2 }, _ => { });
                scheduled.SetResult();
                await poll;
            }
            finally
            {
                finished.SetResult();
            }
        }, timeout, clock, CancellationToken.None);
        await scheduled.Task.WaitAsync(MockKafka.Timeout);
        clock.Advance(TimeSpan.FromSeconds(advanceSeconds));
        await finished.Task.WaitAsync(MockKafka.Timeout);
        var reason = await pending.WaitAsync(MockKafka.Timeout);

        if (advanceSeconds == 5)
        {
            await Assert.That(reason).IsEqualTo(ErrorCode.LeaderNotAvailable);
            await Assert.That(budgets).IsEquivalentTo([TimeSpan.FromSeconds(8)]);
        }
        else
        {
            await Assert.That(reason).IsEqualTo(ErrorCode.NoError);
            await Assert.That(budgets).IsEquivalentTo([TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(4)]);
        }
    }

    [Test]
    public async Task Surface_an_authorization_error_even_when_an_earlier_topic_is_missing()
    {
        var expected = new Dictionary<string, int> { ["missing"] = 2, ["topic"] = 2 };
        var metadata = Listed(ErrorCode.TopicAuthorizationFailed, 0, -1);
        var thrown = await Assert.That(async () => await KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(_ => metadata, expected, _ => throw new InvalidOperationException("Authorization is not transient.")),
            MockKafka.Timeout, TimeProvider.System, CancellationToken.None)).Throws<KafkaException>();
        await Assert.That(thrown!.Error.Code).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
    }

    [Test]
    public async Task Surface_a_partition_error_even_when_an_earlier_partition_has_no_leader()
    {
        var metadata = Listed(ErrorCode.NoError, 1, -1);
        metadata.Topics.Single().Partitions.Add(new PartitionMetadata(1, 1, [1], [1],
            new Confluent.Kafka.Error(ErrorCode.TopicAuthorizationFailed)));

        var thrown = await Assert.That(() => KafkaTopicReadiness.Pending(metadata, new Dictionary<string, int> { ["topic"] = 2 }))
            .Throws<KafkaException>();
        await Assert.That(thrown!.Error.Code).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
    }

    [Test]
    [Arguments(ErrorCode.NoError, 2, 1, ErrorCode.NoError)]
    [Arguments(ErrorCode.UnknownTopicOrPart, 0, 1, ErrorCode.UnknownTopicOrPart)]
    [Arguments(ErrorCode.LeaderNotAvailable, 2, 1, ErrorCode.LeaderNotAvailable)]
    [Arguments(ErrorCode.NoError, 2, -1, ErrorCode.LeaderNotAvailable)]
    [Arguments(ErrorCode.NoError, 1, 1, ErrorCode.InvalidPartitions)]
    public async Task Report_why_a_listed_topic_is_not_usable_yet(ErrorCode topicError, int partitions, int leader, ErrorCode reason)
    {
        var metadata = Listed(topicError, partitions, leader);

        await Assert.That(KafkaTopicReadiness.Pending(metadata, new Dictionary<string, int> { ["topic"] = 2 })).IsEqualTo(reason);
    }

    [Test]
    public async Task Fail_at_once_for_a_topic_error_that_waiting_cannot_fix()
    {
        var metadata = Listed(ErrorCode.TopicAuthorizationFailed, 0, 1);

        var thrown = await Assert.That(() => KafkaTopicReadiness.Pending(metadata, new Dictionary<string, int> { ["topic"] = 2 }))
            .Throws<KafkaException>();
        await Assert.That(thrown!.Error.Code).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
    }

    private static Metadata Listed(ErrorCode error, int partitions, int leader) => new(
        [],
        [new TopicMetadata("topic",
            [.. Enumerable.Range(0, partitions).Select(id => new PartitionMetadata(id, leader, [1], [1], new Confluent.Kafka.Error(ErrorCode.NoError)))],
            new Confluent.Kafka.Error(error))],
        1,
        "broker");
}
