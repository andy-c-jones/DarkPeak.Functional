using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Kafka;

internal static class KafkaTopics
{
    internal static string DeadLetters(string topic) => $"{topic}.dead-letter";

    // Segregate immediate, short and long delays so a long wait cannot stall an immediate retry.
    internal static string Retry(string topic, TimeSpan? delay)
    {
        var seconds = delay.GetValueOrDefault().TotalSeconds;
        return $"{topic}.retry.{(seconds <= 0 ? 0 : seconds <= 30 ? 1 : 2)}";
    }

    internal static string[] Subscriptions(string topic) =>
        [topic, $"{topic}.retry.0", $"{topic}.retry.1", $"{topic}.retry.2"];

    internal static bool Valid(string topic) => !string.IsNullOrEmpty(topic) && topic.Length <= 249 &&
        topic is not ("." or "..") && topic.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    internal static async Task<Result<Unit, Error>> EnsureAsync(KafkaTransportOptions options, string queue, bool replies,
        TimeProvider time, ILogger logger, CancellationToken token)
    {
        var pending = await KafkaTopicReadiness.WaitAsync(
            readiness => PrepareAsync(options, queue, replies, logger, readiness), options.BrokerTimeout, time, token);
        if (pending == ErrorCode.NoError)
            return Result.Success<Unit, Error>(Unit.Value);

        KafkaLog.TopicsNotReady(logger, pending);
        return Result.Failure<Unit, Error>(new MessagingError
        {
            Message = $"Kafka topic setup did not complete within the broker timeout ({pending}).",
            Code = "KAFKA_TOPICS_NOT_READY",
        });
    }

    private static async Task PrepareAsync(KafkaTransportOptions options, string queue, bool replies,
        ILogger logger, KafkaTopicReadiness readiness)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig(options.Client.ToDictionary())
        {
            AllowAutoCreateTopics = false,
        }).SetLogHandler((_, _) => { }).Build();

        // A metadata request for one named topic can cause broker-side auto-creation.
        var topics = admin.GetMetadata(readiness.Remaining).Topics.ToDictionary(t => t.Topic);
        var missing = new List<TopicSpecification>();
        if (replies)
        {
            if (!topics.TryGetValue(queue, out var reply))
                missing.Add(new TopicSpecification
                {
                    Name = queue,
                    NumPartitions = 1,
                    ReplicationFactor = -1,
                    Configs = new Dictionary<string, string> { ["retention.ms"] = "300000" },
                });
            else if (reply.Error.IsError)
                throw new KafkaException(reply.Error);
        }
        else
        {
            // The source belongs to the caller: one that is not listed yet fails now, whether missing or still propagating.
            if (!topics.TryGetValue(queue, out var source))
                throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.UnknownTopicOrPart));
            if (source.Error.IsError)
                throw new KafkaException(source.Error);
            if (source.Partitions.Count == 0)
                throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.UnknownTopicOrPart));

            var count = source.Partitions.Count;
            var replication = checked((short)source.Partitions[0].Replicas.Length);
            foreach (var name in Subscriptions(queue).Skip(1).Append(DeadLetters(queue)))
            {
                if (!topics.TryGetValue(name, out var existing))
                    missing.Add(new TopicSpecification { Name = name, NumPartitions = count, ReplicationFactor = replication });
                else if (existing.Error.IsError)
                    throw new KafkaException(existing.Error);
                else if (existing.Partitions.Count != count)
                    throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.InvalidPartitions));
            }
        }

        if (missing.Count == 0)
            return;
        if (!options.DeclareTopology)
            throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.UnknownTopicOrPart));

        try
        {
            var remaining = readiness.Remaining;
            await admin.CreateTopicsAsync(missing, new CreateTopicsOptions
            {
                OperationTimeout = remaining,
                RequestTimeout = remaining,
            });
        }
        catch (CreateTopicsException e)
        {
            // A competing instance can declare topics between the snapshot and CreateTopics.
            // A partial failure must still report the broker's specific error, not just Local_Partial.
            var failure = e.Results.FirstOrDefault(result =>
                result.Error.Code is not (ErrorCode.NoError or ErrorCode.TopicAlreadyExists));
            if (failure is not null)
                throw new KafkaException(failure.Error);
            if (e.Results.Count == 0)
                throw;
        }

        // Subscribing before the broker lists them makes the consumer report them unavailable and stop.
        await readiness.PollAsync(admin.GetMetadata, missing.ToDictionary(topic => topic.Name, topic => topic.NumPartitions),
            reason => KafkaLog.AwaitingTopics(logger, missing.Count, reason));
    }
}
