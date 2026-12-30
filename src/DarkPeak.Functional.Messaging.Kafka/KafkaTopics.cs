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
        using var admin = new AdminClientBuilder(new AdminClientConfig(options.Client.ToDictionary())
        {
            AllowAutoCreateTopics = false,
        }).SetLogHandler((_, _) => { }).Build();

        // A metadata request for one named topic can cause broker-side auto-creation.
        var topics = await Task.Run(() => admin.GetMetadata(options.BrokerTimeout).Topics.ToDictionary(t => t.Topic), token);
        token.ThrowIfCancellationRequested();
        var missing = new List<TopicSpecification>();
        if (replies)
        {
            if (!topics.ContainsKey(queue))
                missing.Add(new TopicSpecification
                {
                    Name = queue,
                    NumPartitions = 1,
                    ReplicationFactor = -1,
                    Configs = new Dictionary<string, string> { ["retention.ms"] = "300000" },
                });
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
            return Result.Success<Unit, Error>(Unit.Value);
        if (!options.DeclareTopology)
            throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.UnknownTopicOrPart));

        try
        {
            await admin.CreateTopicsAsync(missing, new CreateTopicsOptions
            {
                OperationTimeout = options.BrokerTimeout,
                RequestTimeout = options.BrokerTimeout,
            });
        }
        catch (CreateTopicsException e) when (e.Results.All(result =>
            result.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists))
        {
            // A competing instance declared the same topics after our metadata snapshot.
        }

        // Subscribing before the broker lists them makes the consumer report them unavailable and stop.
        var pending = await KafkaTopicReadiness.WaitAsync(() => admin.GetMetadata(options.BrokerTimeout),
            missing.ToDictionary(topic => topic.Name, topic => topic.NumPartitions), options.BrokerTimeout, time,
            reason => KafkaLog.AwaitingTopics(logger, missing.Count, reason), token);
        if (pending == ErrorCode.NoError)
            return Result.Success<Unit, Error>(Unit.Value);

        KafkaLog.TopicsNotReady(logger, pending);
        return Result.Failure<Unit, Error>(new MessagingError
        {
            Message = $"Kafka created the topics, but cluster metadata did not list them within the broker timeout ({pending}).",
            Code = "KAFKA_TOPICS_NOT_READY",
        });
    }
}
