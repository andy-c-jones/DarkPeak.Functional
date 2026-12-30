using System.Diagnostics;
using Confluent.Kafka;

namespace DarkPeak.Functional.Messaging.Kafka.Tests;

public sealed class KafkaTopicReadinessShould
{
    [Test]
    public async Task Wait_until_metadata_lists_a_topic_the_broker_did_not_know_at_first()
    {
        await using var broker = new MockKafka();
        var topic = $"late-{Guid.NewGuid():N}";
        var partitions = broker.Describe().Topics.Single(t => t.Topic == "replies").Partitions.Count;
        var waits = new List<ErrorCode>();

        var pending = await KafkaTopicReadiness.WaitAsync(broker.Describe, new Dictionary<string, int> { [topic] = partitions },
            MockKafka.Timeout, TimeProvider.System, reason =>
            {
                waits.Add(reason);
                broker.Declare(topic);
            }, CancellationToken.None);

        await Assert.That(pending).IsEqualTo(ErrorCode.NoError);
        await Assert.That(waits).IsEquivalentTo([ErrorCode.UnknownTopicOrPart]);
    }

    [Test]
    public async Task Give_up_with_the_last_reason_when_the_timeout_expires()
    {
        await using var broker = new MockKafka();
        var timeout = TimeSpan.FromMilliseconds(400);
        var watch = Stopwatch.StartNew();

        var pending = await KafkaTopicReadiness.WaitAsync(broker.Describe, new Dictionary<string, int> { [$"never-{Guid.NewGuid():N}"] = 1 },
            timeout, TimeProvider.System, _ => { }, CancellationToken.None);

        await Assert.That(pending).IsEqualTo(ErrorCode.UnknownTopicOrPart);
        await Assert.That(watch.Elapsed).IsGreaterThanOrEqualTo(timeout);
        await Assert.That(watch.Elapsed).IsLessThan(MockKafka.Timeout);
    }

    [Test]
    public async Task Stop_waiting_when_cancelled()
    {
        await using var broker = new MockKafka();
        using var cancel = new CancellationTokenSource();

        await Assert.That(async () => await KafkaTopicReadiness.WaitAsync(broker.Describe,
            new Dictionary<string, int> { [$"never-{Guid.NewGuid():N}"] = 1 }, MockKafka.Timeout, TimeProvider.System,
            _ => cancel.Cancel(), cancel.Token)).Throws<OperationCanceledException>();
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
