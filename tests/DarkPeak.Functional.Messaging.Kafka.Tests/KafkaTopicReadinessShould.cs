using System.Threading.Channels;
using Confluent.Kafka;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.Kafka.Tests;

// Every deadline here runs on a fake clock that a test advances only once the wait it means to end is registered,
// so neither a cold process nor a busy thread pool can decide an outcome. Real time only bounds a hang.
public sealed class KafkaTopicReadinessShould
{
    private static readonly TimeSpan Hang = MockKafka.Timeout;
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(50);
    private static readonly Dictionary<string, int> Topic = new() { ["topic"] = 2 };

    [Test]
    public async Task Wait_until_metadata_lists_a_topic_the_broker_did_not_know_at_first()
    {
        await using var broker = new MockKafka();
        var clock = new TimerClock();
        var topic = $"late-{Guid.NewGuid():N}";
        var partitions = broker.Describe(Hang).Topics.Single(t => t.Topic == "replies").Partitions.Count;
        var waits = new List<ErrorCode>();
        var reads = 0;
        Metadata Describe(TimeSpan remaining)
        {
            reads++;
            return broker.Describe(remaining);
        }

        var pending = KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(Describe, new Dictionary<string, int> { [topic] = partitions }, reason =>
            {
                waits.Add(reason);
                broker.Declare(topic);
            }), Hang, clock, CancellationToken.None);
        await Assert.That(await clock.NextTimerAsync()).IsEqualTo(Hang);
        await Assert.That(await clock.NextTimerAsync()).IsEqualTo(FirstBackoff);
        clock.Advance(FirstBackoff);

        await Assert.That(await pending.WaitAsync(Hang)).IsEqualTo(ErrorCode.NoError);
        await Assert.That(waits).IsEquivalentTo([ErrorCode.UnknownTopicOrPart]);
        await Assert.That(reads).IsEqualTo(2);
    }

    [Test]
    public async Task Give_up_with_the_last_reason_when_the_timeout_expires()
    {
        var clock = new TimerClock();
        var timeout = TimeSpan.FromSeconds(1);
        Metadata[] snapshots = [new([], [], 1, "broker"), Listed(ErrorCode.NoError, 1, 1), Listed(ErrorCode.NoError, 2, -1)];
        var reads = 0;
        var waits = new List<ErrorCode>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = KafkaTopicReadiness.WaitAsync(async readiness =>
        {
            try
            {
                await readiness.PollAsync(_ => snapshots[Math.Min(reads++, snapshots.Length - 1)], Topic, waits.Add);
            }
            finally
            {
                finished.SetResult();
            }
        }, timeout, clock, CancellationToken.None);
        await Assert.That(await clock.NextTimerAsync()).IsEqualTo(timeout);
        await Assert.That(await clock.NextTimerAsync()).IsEqualTo(FirstBackoff);
        clock.Advance(FirstBackoff);
        await Assert.That(await clock.NextTimerAsync()).IsEqualTo(FirstBackoff * 2);
        clock.Advance(timeout - FirstBackoff - TimeSpan.FromTicks(1));
        await Assert.That(await clock.NextTimerAsync()).IsEqualTo(FirstBackoff * 4);
        await Assert.That(pending.IsCompleted).IsFalse();

        clock.Advance(TimeSpan.FromTicks(1));
        var reason = await pending.WaitAsync(Hang);
        await finished.Task.WaitAsync(Hang);

        await Assert.That(reason).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(reads).IsEqualTo(3);
        await Assert.That(waits).IsEquivalentTo([ErrorCode.UnknownTopicOrPart]);
    }

    [Test]
    public async Task Stop_waiting_when_cancelled()
    {
        await using var broker = new MockKafka();
        using var cancel = new CancellationTokenSource();

        var thrown = await Assert.That(async () => await KafkaTopicReadiness.WaitAsync(readiness =>
            readiness.PollAsync(broker.Describe, new Dictionary<string, int> { [$"never-{Guid.NewGuid():N}"] = 1 }, _ => cancel.Cancel()),
            Hang, new FakeTimeProvider(), cancel.Token).WaitAsync(Hang)).Throws<OperationCanceledException>();
        await Assert.That(thrown!.CancellationToken).IsEqualTo(cancel.Token);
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
            await entered.Task.WaitAsync(Hang);
            if (cancel)
            {
                await cancellation.CancelAsync();
                var thrown = await Assert.That(async () => await pending.WaitAsync(Hang)).Throws<OperationCanceledException>();
                await Assert.That(thrown!.CancellationToken).IsEqualTo(cancellation.Token);
            }
            else
            {
                clock.Advance(MockKafka.Timeout);
                await Assert.That(await pending.WaitAsync(Hang)).IsEqualTo(ErrorCode.Local_TimedOut);
            }
        }
        finally
        {
            release.SetResult(Listed(ErrorCode.NoError, 2, 1));
            await finished.Task.WaitAsync(Hang);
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
        await scheduled.Task.WaitAsync(Hang);
        clock.Advance(TimeSpan.FromSeconds(advanceSeconds));
        await finished.Task.WaitAsync(Hang);
        var reason = await pending.WaitAsync(Hang);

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
            Hang, new FakeTimeProvider(), CancellationToken.None).WaitAsync(Hang)).Throws<KafkaException>();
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

    // Reports the due time of every timer the code under test creates: the deadline, then one per backoff.
    private sealed class TimerClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _created = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _created.Writer.TryWrite(dueTime);
            return timer;
        }

        internal Task<TimeSpan> NextTimerAsync() => _created.Reader.ReadAsync().AsTask().WaitAsync(Hang);
    }

    private static Metadata Listed(ErrorCode error, int partitions, int leader) => new(
        [],
        [new TopicMetadata("topic",
            [.. Enumerable.Range(0, partitions).Select(id => new PartitionMetadata(id, leader, [1], [1], new Confluent.Kafka.Error(ErrorCode.NoError)))],
            new Confluent.Kafka.Error(error))],
        1,
        "broker");
}
