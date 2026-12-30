using Confluent.Kafka;

namespace DarkPeak.Functional.Messaging.Kafka;

// A KRaft broker lists a new topic only after it applies the controller's record (KAFKA-18818), so for a short
// while after CreateTopics returns, metadata and a subscribing consumer both report the topic as unknown.
internal static class KafkaTopicReadiness
{
    private static readonly TimeSpan FirstPoll = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan LongestPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Polls metadata until every topic is listed with its partition count and a leader for each partition. Returns
    /// <see cref="ErrorCode.NoError"/> once they are, or the last reason they were not when the timeout expires.
    /// </summary>
    internal static async Task<ErrorCode> WaitAsync(Func<Metadata> describe, IReadOnlyDictionary<string, int> partitions,
        TimeSpan timeout, TimeProvider time, Action<ErrorCode> waiting, CancellationToken token)
    {
        var started = time.GetTimestamp();
        for (var delay = FirstPoll; ; delay = delay * 2 < LongestPoll ? delay * 2 : LongestPoll)
        {
            var metadata = await Task.Run(describe, token);
            var reason = Pending(metadata, partitions);
            var left = timeout - time.GetElapsedTime(started);
            if (reason == ErrorCode.NoError || left <= TimeSpan.Zero)
                return reason;
            if (delay == FirstPoll)
                waiting(reason);
            await Task.Delay(delay < left ? delay : left, time, token);
        }
    }

    /// <summary>Why the topics are not usable yet, or <see cref="ErrorCode.NoError"/>. Throws for an error that waiting cannot fix.</summary>
    internal static ErrorCode Pending(Metadata metadata, IReadOnlyDictionary<string, int> partitions)
    {
        foreach (var (name, count) in partitions)
        {
            var reason = metadata.Topics.Find(topic => topic.Topic == name) switch
            {
                null => ErrorCode.UnknownTopicOrPart,
                { Error.Code: ErrorCode.UnknownTopicOrPart or ErrorCode.LeaderNotAvailable } topic => topic.Error.Code,
                { Error.IsError: true } topic => throw new KafkaException(topic.Error),
                var topic when topic.Partitions.Count != count => ErrorCode.InvalidPartitions,
                var topic when topic.Partitions.Exists(partition => partition.Leader < 0) => ErrorCode.LeaderNotAvailable,
                _ => ErrorCode.NoError,
            };
            if (reason != ErrorCode.NoError)
                return reason;
        }

        return ErrorCode.NoError;
    }
}
