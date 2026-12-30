using System.Globalization;
using System.Text;
using Confluent.Kafka;

namespace DarkPeak.Functional.Messaging.Kafka;

internal static class KafkaEnvelope
{
    private const string Id = MessagingHeaders.Prefix + "message-id";
    private const string Type = MessagingHeaders.Prefix + "type";
    private const string Correlation = MessagingHeaders.Prefix + "correlation-id";
    private const string ContentType = MessagingHeaders.Prefix + "content-type";
    private const string ReplyTopic = MessagingHeaders.Prefix + "reply-to";
    private const string ReplySession = MessagingHeaders.Prefix + "reply-session";
    private const string OriginalPartition = MessagingHeaders.Prefix + "original-partition";
    private const string OriginalOffset = MessagingHeaders.Prefix + "original-offset";
    private const string NotBefore = MessagingHeaders.Prefix + "not-before";
    private const string RetryGroup = MessagingHeaders.Prefix + "retry-group";

    internal static Message<string?, byte[]> Encode(OutboundMessage message)
    {
        var headers = new Headers();
        foreach (var (key, value) in message.Headers)
        {
            if (key is not (Id or Type or Correlation or ContentType or ReplyTopic or ReplySession or
                OriginalPartition or OriginalOffset or NotBefore or RetryGroup or MessagingHeaders.DeliveryAttempt or
                MessagingHeaders.OriginalQueue or MessagingHeaders.DeadLetterReason or MessagingHeaders.DeadLetterErrorType or
                MessagingHeaders.DeadLetterErrorMessage))
                Add(headers, key, value);
        }

        Add(headers, Id, message.MessageId);
        Add(headers, Type, message.Type);
        Add(headers, Correlation, message.CorrelationId);
        Add(headers, ContentType, message.ContentType);
        Add(headers, ReplyTopic, message.ReplyTo?.Destination);
        Add(headers, ReplySession, message.ReplyTo?.Session);
        return new Message<string?, byte[]> { Key = message.OrderingKey, Value = message.Body.ToArray(), Headers = headers };
    }

    internal static Delivery Decode(ConsumeResult<string?, byte[]> record, string source)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in record.Message.Headers ?? [])
        {
            if (header.GetValueBytes() is { } value)
                headers[header.Key] = Encoding.UTF8.GetString(value);
        }

        var reply = headers.GetValueOrDefault(ReplyTopic);
        var timestamp = record.Message.Timestamp;
        return new Delivery
        {
            Source = source,
            MessageId = headers.GetValueOrDefault(Id) ?? $"{record.Topic}/{record.Partition.Value}/{record.Offset.Value}",
            Type = headers.GetValueOrDefault(Type),
            ContentType = headers.GetValueOrDefault(ContentType),
            CorrelationId = headers.GetValueOrDefault(Correlation),
            ReplyTo = reply is null ? null : new ReplyAddress(reply, headers.GetValueOrDefault(ReplySession)),
            OrderingKey = record.Message.Key,
            Body = record.Message.Value ?? [],
            DeliveryAttempt = int.TryParse(headers.GetValueOrDefault(MessagingHeaders.DeliveryAttempt),
                NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) && attempt > 0 ? attempt : 1,
            EnqueuedAt = timestamp.Type == TimestampType.NotAvailable ? null : timestamp.UtcDateTime,
            Headers = headers,
        };
    }

    internal static bool IsForGroup(Delivery delivery, string group) =>
        delivery.Headers.GetValueOrDefault(RetryGroup) is not { } target || target == group;

    internal static long Due(Delivery delivery) =>
        long.TryParse(delivery.Headers.GetValueOrDefault(NotBefore), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var due) ? due : 0;

    internal static Message<string?, byte[]> Copy(
        ConsumeResult<string?, byte[]> record, Delivery delivery, Disposition disposition, string group, DateTimeOffset now)
    {
        var headers = new Headers();
        foreach (var header in record.Message.Headers ?? [])
        {
            if (header.Key is not (Id or MessagingHeaders.DeliveryAttempt or RetryGroup or NotBefore or
                MessagingHeaders.OriginalQueue or MessagingHeaders.DeadLetterReason or
                MessagingHeaders.DeadLetterErrorType or MessagingHeaders.DeadLetterErrorMessage))
                headers.Add(header.Key, header.GetValueBytes());
        }

        Add(headers, Id, delivery.MessageId);
        Add(headers, MessagingHeaders.OriginalQueue, delivery.Source);
        if (!delivery.Headers.ContainsKey(OriginalPartition))
            Add(headers, OriginalPartition, record.Partition.Value.ToString(CultureInfo.InvariantCulture));
        if (!delivery.Headers.ContainsKey(OriginalOffset))
            Add(headers, OriginalOffset, record.Offset.Value.ToString(CultureInfo.InvariantCulture));

        var attempt = delivery.DeliveryAttempt;
        if (disposition is Redeliver retry)
        {
            if (attempt < int.MaxValue)
                attempt++;
            var delay = retry.Delay.GetValueOrDefault();
            var due = delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + (delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
            Add(headers, NotBefore, due.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            Add(headers, RetryGroup, group);
        }
        else if (disposition is DeadLetter dead)
        {
            var error = dead.Error.Cause().ForTheWire();
            Add(headers, MessagingHeaders.DeadLetterReason, dead.Reason);
            Add(headers, MessagingHeaders.DeadLetterErrorType, error.GetType().Name);
            Add(headers, MessagingHeaders.DeadLetterErrorMessage, error.Message[..Math.Min(200, error.Message.Length)]);
        }

        Add(headers, MessagingHeaders.DeliveryAttempt, attempt.ToString(CultureInfo.InvariantCulture));
        return new Message<string?, byte[]> { Key = record.Message.Key, Value = record.Message.Value, Headers = headers };
    }

    internal static DeadLetteredMessage DeadLetter(ConsumeResult<string?, byte[]> record, string queue)
    {
        var delivery = Decode(record, queue);
        return new DeadLetteredMessage
        {
            Delivery = delivery,
            OriginalQueue = queue,
            Reason = delivery.Headers.GetValueOrDefault(MessagingHeaders.DeadLetterReason) ?? "Unknown",
            ErrorType = delivery.Headers.GetValueOrDefault(MessagingHeaders.DeadLetterErrorType),
            ErrorMessage = delivery.Headers.GetValueOrDefault(MessagingHeaders.DeadLetterErrorMessage),
            DeadLetteredAt = delivery.EnqueuedAt,
        };
    }

    private static void Add(Headers headers, string name, string? value)
    {
        if (value is not null)
            headers.Add(name, Encoding.UTF8.GetBytes(value));
    }
}
