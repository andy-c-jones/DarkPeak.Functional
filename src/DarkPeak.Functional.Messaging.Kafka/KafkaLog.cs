using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Kafka;

// Never forward a native log line, an exception message or the contents of a record.
internal static partial class KafkaLog
{
    [LoggerMessage(601, LogLevel.Warning, "Kafka did not confirm a publish ({Code})")]
    internal static partial void PublishFailed(ILogger logger, string code);

    [LoggerMessage(602, LogLevel.Warning, "Kafka client reported {Code}")]
    internal static partial void ClientError(ILogger logger, ErrorCode code);

    [LoggerMessage(603, LogLevel.Warning, "Kafka processor threw {ErrorType}; returning the delivery")]
    internal static partial void ProcessorFailed(ILogger logger, string errorType);

    [LoggerMessage(604, LogLevel.Debug, "Kafka assignment changed: {Action} {Count} partitions")]
    internal static partial void AssignmentChanged(ILogger logger, string action, int count);

    [LoggerMessage(605, LogLevel.Warning, "Kafka consumer did not drain revoked partitions within the grace period")]
    internal static partial void GraceExpired(ILogger logger);

    [LoggerMessage(606, LogLevel.Error, "Kafka consumer stopped after {ErrorType}")]
    internal static partial void ConsumerFailed(ILogger logger, string errorType);

    [LoggerMessage(607, LogLevel.Debug, "Kafka is waiting for {Count} new topics to appear in cluster metadata ({Code})")]
    internal static partial void AwaitingTopics(ILogger logger, int count, ErrorCode code);

    [LoggerMessage(608, LogLevel.Warning, "Kafka cluster metadata did not list the new topics within the broker timeout ({Code})")]
    internal static partial void TopicsNotReady(ILogger logger, ErrorCode code);
}
