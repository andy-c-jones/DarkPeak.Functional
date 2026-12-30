using Confluent.Kafka;

namespace DarkPeak.Functional.Messaging.Kafka;

// CreateTopics can complete before a broker advertises the new topics to a subscribing consumer.
internal sealed class KafkaTopicReadiness(TimeSpan timeout, TimeProvider time, CancellationToken token)
{
    private const int FirstPollMs = 50;
    private const int LongestPollMs = 500;
    private readonly long _started = time.GetTimestamp();
    private volatile ErrorCode _pending = ErrorCode.Local_TimedOut;

    internal TimeSpan Remaining
    {
        get
        {
            token.ThrowIfCancellationRequested();
            var left = timeout - time.GetElapsedTime(_started);
            return left > TimeSpan.Zero ? left : throw new TimeoutException();
        }
    }

    // GetMetadata is synchronous and cannot be interrupted. The worker owns the admin client until the
    // native call returns, even if the caller stops waiting. Never dispose it underneath an active call.
    internal static async Task<ErrorCode> WaitAsync(Func<KafkaTopicReadiness, Task> prepare,
        TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(timeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var readiness = new KafkaTopicReadiness(timeout, time, stop.Token);
        var worker = Task.Run(() => prepare(readiness), stop.Token);
        try
        {
            await worker.WaitAsync(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            return time.GetElapsedTime(readiness._started) < timeout ? ErrorCode.NoError : readiness._pending;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            _ = worker.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            return readiness._pending;
        }
        catch (TimeoutException) when (time.GetElapsedTime(readiness._started) >= timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return readiness._pending;
        }
    }

    internal async Task PollAsync(Func<TimeSpan, Metadata> describe, IReadOnlyDictionary<string, int> partitions,
        Action<ErrorCode> waiting)
    {
        for (var delay = FirstPollMs; ; delay = Math.Min(delay * 2, LongestPollMs))
        {
            var reason = Pending(describe(Remaining), partitions);
            token.ThrowIfCancellationRequested();
            if (reason == ErrorCode.NoError)
                return;
            _pending = reason;
            if (delay == FirstPollMs)
                waiting(reason);
            // The same deadline cancels the delay, even if there is less than one backoff interval left.
            await Task.Delay(TimeSpan.FromMilliseconds(delay), time, token);
        }
    }

    /// <summary>Why the topics are not usable yet, or <see cref="ErrorCode.NoError"/>. Throws for an error that waiting cannot fix.</summary>
    internal static ErrorCode Pending(Metadata metadata, IReadOnlyDictionary<string, int> partitions)
    {
        var pending = ErrorCode.NoError;
        foreach (var (name, count) in partitions)
        {
            var topic = metadata.Topics.Find(topic => topic.Topic == name);
            if (topic is null)
            {
                pending = ErrorCode.UnknownTopicOrPart;
                continue;
            }

            // Inspect every requested topic and partition: a transient gap must not hide a permanent error.
            if (topic.Error.IsError)
                pending = Transient(topic.Error);
            else if (topic.Partitions.Count != count)
                pending = ErrorCode.InvalidPartitions;
            foreach (var partition in topic.Partitions)
            {
                if (partition.Error.IsError)
                    pending = Transient(partition.Error);
                else if (partition.Leader < 0)
                    pending = ErrorCode.LeaderNotAvailable;
            }
        }

        return pending;
    }

    private static ErrorCode Transient(Confluent.Kafka.Error error) =>
        error.Code is ErrorCode.UnknownTopicOrPart or ErrorCode.LeaderNotAvailable
            ? error.Code : throw new KafkaException(error);
}
