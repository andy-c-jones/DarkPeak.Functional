using System.Globalization;
using System.Text;
using RabbitMQ.Client;

namespace DarkPeak.Functional.Messaging.RabbitMQ;

internal static class RabbitMqEnvelope
{
    private const string LogicalId = MessagingHeaders.Prefix + "message-id";
    private const string Key = MessagingHeaders.Prefix + "ordering-key";

    // The client writes its own traceparent and tracestate into the headers of every publish when anything listens to its
    // activity source, replacing what the publisher set. The publisher's context therefore travels a second time under a name
    // the client never touches, and a read puts it back.
    private static readonly (string Name, string Copy)[] TraceHeaders =
    [
        (MessagingHeaders.TraceParent, MessagingHeaders.Prefix + "traceparent"),
        (MessagingHeaders.TraceState, MessagingHeaders.Prefix + "tracestate"),
    ];

    internal static BasicProperties Properties(OutboundMessage message)
    {
        var headers = new Dictionary<string, object?>();
        foreach (var (key, value) in message.Headers)
            headers[key] = value;
        foreach (var (name, copy) in TraceHeaders)
            if (message.Headers.TryGetValue(name, out var trace))
                headers[copy] = trace;
        headers[LogicalId] = message.MessageId;
        if (message.OrderingKey is not null)
            headers[Key] = message.OrderingKey;

        return new BasicProperties
        {
            Persistent = true,
            MessageId = message.MessageId,
            Type = message.Type,
            ContentType = message.ContentType,
            CorrelationId = message.CorrelationId,
            ReplyTo = message.ReplyTo?.Destination,
            Headers = headers,
        };
    }

    internal static Delivery Read(string queue, IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, bool redelivered)
    {
        var headers = new Dictionary<string, string>();
        var returns = redelivered ? 1L : 0L;
        if (properties.Headers is { } values)
        {
            foreach (var (key, value) in values)
            {
                if (key == "x-delivery-count" && value is long or int)
                    returns = Math.Max(0, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                else if (value is byte[] bytes)
                    headers[key] = Encoding.UTF8.GetString(bytes);
                else if (value is string text)
                    headers[key] = text;
            }
        }

        headers.Remove(LogicalId, out var id);
        headers.Remove(Key, out var orderingKey);
        foreach (var (name, copy) in TraceHeaders)
            if (headers.Remove(copy, out var trace))
                headers[name] = trace;
        int.TryParse(headers.GetValueOrDefault(MessagingHeaders.DeliveryAttempt), NumberStyles.None,
            CultureInfo.InvariantCulture, out var previous);
        return new Delivery
        {
            MessageId = id ?? properties.MessageId ?? Guid.NewGuid().ToString("N"),
            Type = properties.Type,
            ContentType = properties.ContentType,
            CorrelationId = properties.CorrelationId,
            ReplyTo = properties.ReplyTo is { Length: > 0 } address ? new ReplyAddress(address) : null,
            OrderingKey = orderingKey,
            Source = queue,
            Headers = headers,
            DeliveryAttempt = (int)Math.Min(int.MaxValue, 1L + previous + Math.Min(int.MaxValue, returns)),
            // The client owns the delivery buffer only until the delivery callback returns.
            Body = body.ToArray(),
        };
    }

    internal static OutboundMessage Copy(Delivery delivery, Disposition disposition)
    {
        var headers = new Dictionary<string, string>(delivery.Headers);
        var destination = delivery.Source;
        TimeSpan? delay = null;
        switch (disposition)
        {
            case Redeliver retry:
                delay = retry.Delay;
                headers[MessagingHeaders.DeliveryAttempt] = delivery.DeliveryAttempt.ToString(CultureInfo.InvariantCulture);
                break;
            case DeadLetter dead:
                destination = RabbitMqTopology.DeadLetters(delivery.Source);
                var error = dead.Error.Cause().ForTheWire();
                headers[MessagingHeaders.OriginalQueue] = delivery.Source;
                headers[MessagingHeaders.DeadLetterReason] = dead.Reason;
                headers[MessagingHeaders.DeadLetterErrorType] = error.GetType().Name;
                headers[MessagingHeaders.DeadLetterErrorMessage] = error.Message.Length > 200 ? error.Message[..200] : error.Message;
                headers[MessagingHeaders.DeliveryAttempt] = (delivery.DeliveryAttempt - 1).ToString(CultureInfo.InvariantCulture);
                break;
            default:
                throw new ArgumentException("Only retries and dead letters need a copy.", nameof(disposition));
        }

        return new OutboundMessage
        {
            Destination = destination,
            MessageId = delivery.MessageId,
            Type = delivery.Type,
            ContentType = delivery.ContentType ?? "application/octet-stream",
            CorrelationId = delivery.CorrelationId,
            Body = delivery.Body,
            Headers = headers,
            OrderingKey = delivery.OrderingKey,
            ReplyTo = delivery.ReplyTo,
            DeliverAfter = delay,
        };
    }

    internal static DeadLetteredMessage DeadLetter(string queue, BasicGetResult result)
    {
        // A peek/release is not a further delivery of the original message.
        var delivery = Read(queue, result.BasicProperties, result.Body, redelivered: false);
        return new DeadLetteredMessage
        {
            Delivery = delivery,
            OriginalQueue = queue,
            Reason = delivery.Headers.GetValueOrDefault(MessagingHeaders.DeadLetterReason) ?? "BrokerDeadLetter",
            ErrorType = delivery.Headers.GetValueOrDefault(MessagingHeaders.DeadLetterErrorType),
            ErrorMessage = delivery.Headers.GetValueOrDefault(MessagingHeaders.DeadLetterErrorMessage),
        };
    }
}
