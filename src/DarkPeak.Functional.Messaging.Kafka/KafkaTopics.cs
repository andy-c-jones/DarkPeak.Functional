using Confluent.Kafka;
using Confluent.Kafka.Admin;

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

    internal static async Task EnsureAsync(KafkaTransportOptions options, string queue, bool replies, CancellationToken token)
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
            if (!topics.TryGetValue(queue, out var source) || source.Partitions.Count == 0 || source.Error.IsError)
                throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.UnknownTopicOrPart));

            var count = source.Partitions.Count;
            var replication = checked((short)source.Partitions[0].Replicas.Length);
            foreach (var name in Subscriptions(queue).Skip(1).Append(DeadLetters(queue)))
            {
                if (!topics.TryGetValue(name, out var existing))
                    missing.Add(new TopicSpecification { Name = name, NumPartitions = count, ReplicationFactor = replication });
                else if (existing.Partitions.Count != count || existing.Error.IsError)
                    throw new KafkaException(new Confluent.Kafka.Error(ErrorCode.InvalidPartitions));
            }
        }

        if (missing.Count == 0)
            return;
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
    }
}
