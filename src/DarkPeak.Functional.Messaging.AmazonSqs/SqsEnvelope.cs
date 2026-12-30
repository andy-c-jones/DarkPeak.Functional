using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

internal sealed record SqsPacked(string Body, Dictionary<string, MessageAttributeValue> Attributes, int Size);

internal sealed record SqsDeadLetterInfo(string Reason, string? ErrorType, string? ErrorMessage, string? OriginalQueue, int Attempt, DateTimeOffset? At);

// The wire format. The body travels as the SQS message body, as text when the bytes are text SQS accepts (so a message stays readable in
// the console) and as Base64 otherwise. Everything else a Delivery needs rides in one String message attribute, darkpeak-headers, because SQS
// allows ten attributes with a restricted character set and an application header can be named anything.
internal static class SqsEnvelope
{
    public const string HeadersAttribute = "darkpeak-headers";
    public const string DeadLetterAttribute = "darkpeak-dead-letter";

    private const int Version = 1;
    private const int ShortReasonLength = 64;
    private const string Base64 = "base64";
    private const string Empty = "empty";

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static SqsPacked Pack(OutboundMessage message)
    {
        var (body, encoding) = EncodeBody(message.Body.Span);
        var attributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal)
        {
            [HeadersAttribute] = StringAttribute(WriteHeaders(message, encoding)),
        };

        return new SqsPacked(body, attributes, SizeOf(body, attributes));
    }

    public static MessageAttributeValue StringAttribute(string value) => new() { DataType = "String", StringValue = value };

    public static int SizeOf(string body, IReadOnlyDictionary<string, MessageAttributeValue> attributes)
    {
        var size = Encoding.UTF8.GetByteCount(body);
        foreach (var (name, value) in attributes)
        {
            size += Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value.DataType ?? "String");
            if (value.StringValue is { } text)
                size += Encoding.UTF8.GetByteCount(text);
            else if (value.BinaryValue is { } binary)
                size += (int)binary.Length;
        }

        return size;
    }

    public static string WriteDeadLetter(string reason, string? errorType, string? errorMessage, string originalQueue, int attempt, DateTimeOffset at)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer, WriterOptions))
        {
            json.WriteStartObject();
            json.WriteNumber("version", Version);
            json.WriteString("reason", Truncate(reason, 256));
            if (errorType is not null)
                json.WriteString("errorType", Truncate(errorType, 128));

            if (errorMessage is not null)
                json.WriteString("errorMessage", Truncate(errorMessage, 200));

            json.WriteString("originalQueue", originalQueue);
            json.WriteNumber("attempt", attempt);
            json.WriteString("deadLetteredAt", at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // What is left of the attribute when a message is so close to the size limit that the whole one does not fit beside it: the reason, cut
    // short, and where and when the message was dead-lettered. The error goes first because the reason says what the runtime decided.
    public static string WriteShortDeadLetter(string reason, string originalQueue, int attempt, DateTimeOffset at) =>
        WriteDeadLetter(Truncate(reason, ShortReasonLength), null, null, originalQueue, attempt, at);

    public static Delivery Unpack(Message message, string source, out bool unreadable)
    {
        var attempt = IntAttribute(message, "ApproximateReceiveCount") ?? 1;
        var enqueued = LongAttribute(message, "SentTimestamp") is { } sent ? DateTimeOffset.FromUnixTimeMilliseconds(sent) : (DateTimeOffset?)null;
        var group = message.Attributes is { } system && system.TryGetValue("MessageGroupId", out var groupId) ? groupId : null;

        if (TryReadEnvelope(message, out var envelope, out var body))
        {
            unreadable = false;
            return new Delivery
            {
                MessageId = envelope.MessageId ?? message.MessageId ?? string.Empty,
                Type = envelope.Type,
                CorrelationId = envelope.CorrelationId,
                ContentType = envelope.ContentType,
                Source = source,
                Body = body,
                DeliveryAttempt = Math.Max(1, attempt),
                EnqueuedAt = enqueued,
                Headers = (IReadOnlyDictionary<string, string>?)envelope.Headers ?? FrozenDictionary<string, string>.Empty,
                ReplyTo = envelope.ReplyTo,
                OrderingKey = envelope.OrderingKey ?? group,
            };
        }

        unreadable = HasEnvelope(message);
        return new Delivery
        {
            MessageId = message.MessageId ?? string.Empty,
            Source = source,
            Body = Encoding.UTF8.GetBytes(message.Body ?? string.Empty),
            DeliveryAttempt = Math.Max(1, attempt),
            EnqueuedAt = enqueued,
            Headers = PlainHeaders(message),
            OrderingKey = group,
        };
    }

    public static bool HasEnvelope(Message message) =>
        message.MessageAttributes is { } attributes && attributes.TryGetValue(HeadersAttribute, out var packed) && packed.StringValue is not null;

    public static SqsDeadLetterInfo? ReadDeadLetter(Message message)
    {
        if (message.MessageAttributes is not { } attributes
            || !attributes.TryGetValue(DeadLetterAttribute, out var packed)
            || packed.StringValue is not { } text)
            return null;

        // The marker is read from messages that anybody can have put on the queue, so a value of the wrong kind is skipped and a marker
        // that cannot be read at all is the same as none: neither may stop a dead-letter queue from being read.
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            string? reason = null, errorType = null, errorMessage = null, original = null;
            var attempt = 0;
            DateTimeOffset? at = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value;
                switch (property.Name)
                {
                    case "reason" when value.ValueKind == JsonValueKind.String:
                        reason = value.GetString();
                        break;
                    case "errorType" when value.ValueKind == JsonValueKind.String:
                        errorType = value.GetString();
                        break;
                    case "errorMessage" when value.ValueKind == JsonValueKind.String:
                        errorMessage = value.GetString();
                        break;
                    case "originalQueue" when value.ValueKind == JsonValueKind.String:
                        original = value.GetString();
                        break;
                    case "attempt" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number):
                        attempt = number;
                        break;
                    case "deadLetteredAt" when value.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed):
                        at = parsed;
                        break;
                }
            }

            return new SqsDeadLetterInfo(reason ?? "Unknown", errorType, errorMessage, original, attempt, at);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // A value MessageGroupId and MessageDeduplicationId accept: up to 128 printable ASCII characters. Anything else is replaced by its
    // SHA-256, which is stable, so the same logical id always maps to the same broker id.
    public static string BrokerId(string value)
    {
        if (value.Length is > 0 and <= 128 && value.All(static c => c is >= '!' and <= '~'))
            return value;

        return "h-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    public static int ReplayCount(IReadOnlyDictionary<string, string> headers) =>
        headers.TryGetValue(MessagingHeaders.ReplayCount, out var text)
        && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : 0;

    // Within the five minutes in which a FIFO queue drops a message whose deduplication id it has seen, a replay is a different message
    // from the original even though its logical id is the same, so a replayed copy carries its replay count in its broker id.
    public static string DeduplicationId(string messageId, int replayCount) =>
        BrokerId(replayCount > 0 ? $"{messageId}:replay-{replayCount.ToString(CultureInfo.InvariantCulture)}" : messageId);

    public static string DeadLetterDeduplicationId(string messageId, int replayCount) =>
        BrokerId($"{messageId}:dead-letter:{replayCount.ToString(CultureInfo.InvariantCulture)}");

    // Cuts a value to at most the given length, never between the two halves of a surrogate pair: a lone half cannot be written as UTF-8.
    public static string Truncate(string value, int length)
    {
        if (value.Length <= length)
            return value;

        return length > 0 && char.IsHighSurrogate(value[length - 1]) ? value[..(length - 1)] : value[..length];
    }

    private static (string Body, string? Encoding) EncodeBody(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return ("-", Empty);

        try
        {
            var text = Strict.GetString(bytes);
            if (IsPlainText(text))
                return (text, null);
        }
        catch (DecoderFallbackException)
        {
        }

        return (Convert.ToBase64String(bytes), Base64);
    }

    // SQS rejects any character outside #x9 | #xA | #xD | #x20 to #xD7FF | #xE000 to #xFFFD | #x10000 to #x10FFFF. A carriage return
    // is sent as Base64 too, because a transport that normalizes line endings would otherwise change the bytes.
    private static bool IsPlainText(string text)
    {
        foreach (var c in text)
        {
            if (c is '\t' or '\n' || c is >= ' ' and <= '\uD7FF' || c is >= '\uE000' and <= '\uFFFD' || char.IsSurrogate(c))
                continue;

            return false;
        }

        return true;
    }

    private static string WriteHeaders(OutboundMessage message, string? bodyEncoding)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer, WriterOptions))
        {
            json.WriteStartObject();
            json.WriteNumber("version", Version);
            json.WriteString("messageId", message.MessageId);
            if (message.Type is not null)
                json.WriteString("type", message.Type);

            if (message.CorrelationId is not null)
                json.WriteString("correlationId", message.CorrelationId);

            json.WriteString("contentType", message.ContentType);
            if (message.OrderingKey is not null)
                json.WriteString("orderingKey", message.OrderingKey);

            if (message.ReplyTo is { } reply)
            {
                json.WriteStartObject("replyTo");
                json.WriteString("destination", reply.Destination);
                if (reply.Session is not null)
                    json.WriteString("session", reply.Session);

                json.WriteEndObject();
            }

            if (bodyEncoding is not null)
                json.WriteString("bodyEncoding", bodyEncoding);

            if (message.Headers.Count > 0)
            {
                json.WriteStartObject("headers");
                foreach (var (name, value) in message.Headers)
                    json.WriteString(name, value);

                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private sealed class Parsed
    {
        public string? MessageId { get; set; }

        public string? Type { get; set; }

        public string? CorrelationId { get; set; }

        public string? ContentType { get; set; }

        public string? OrderingKey { get; set; }

        public string? BodyEncoding { get; set; }

        public ReplyAddress? ReplyTo { get; set; }

        public Dictionary<string, string>? Headers { get; set; }
    }

    private static bool TryReadEnvelope(Message message, out Parsed envelope, out ReadOnlyMemory<byte> body)
    {
        envelope = new Parsed();
        body = default;
        if (message.MessageAttributes is not { } attributes
            || !attributes.TryGetValue(HeadersAttribute, out var packed)
            || packed.StringValue is not { } text)
            return false;

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value;
                switch (property.Name)
                {
                    case "messageId" when value.ValueKind == JsonValueKind.String:
                        envelope.MessageId = value.GetString();
                        break;
                    case "type" when value.ValueKind == JsonValueKind.String:
                        envelope.Type = value.GetString();
                        break;
                    case "correlationId" when value.ValueKind == JsonValueKind.String:
                        envelope.CorrelationId = value.GetString();
                        break;
                    case "contentType" when value.ValueKind == JsonValueKind.String:
                        envelope.ContentType = value.GetString();
                        break;
                    case "orderingKey" when value.ValueKind == JsonValueKind.String:
                        envelope.OrderingKey = value.GetString();
                        break;
                    case "bodyEncoding" when value.ValueKind == JsonValueKind.String:
                        envelope.BodyEncoding = value.GetString();
                        break;
                    case "replyTo" when value.ValueKind == JsonValueKind.Object:
                        envelope.ReplyTo = ReadReplyTo(value);
                        break;
                    case "headers" when value.ValueKind == JsonValueKind.Object:
                        envelope.Headers = ReadHeaders(value);
                        break;
                }
            }

            body = envelope.BodyEncoding switch
            {
                Empty => ReadOnlyMemory<byte>.Empty,
                Base64 => Convert.FromBase64String(message.Body ?? string.Empty),
                _ => Encoding.UTF8.GetBytes(message.Body ?? string.Empty),
            };

            return true;
        }
        // JSON that parses can still fail when it is read: a \ud800 escape with no partner is accepted by the parser and refused by GetString.
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static ReplyAddress? ReadReplyTo(JsonElement element)
    {
        string? destination = null, session = null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                continue;

            if (property.Name == "destination")
                destination = property.Value.GetString();
            else if (property.Name == "session")
                session = property.Value.GetString();
        }

        return destination is null ? null : new ReplyAddress(destination, session);
    }

    private static Dictionary<string, string> ReadHeaders(JsonElement element)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
                headers[property.Name] = property.Value.GetString() ?? string.Empty;
        }

        return headers;
    }

    private static Dictionary<string, string> PlainHeaders(Message message)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (message.MessageAttributes is null)
            return headers;

        foreach (var (name, value) in message.MessageAttributes)
        {
            if (value.StringValue is { } text && (value.DataType?.StartsWith("String", StringComparison.Ordinal) == true || value.DataType?.StartsWith("Number", StringComparison.Ordinal) == true))
                headers[name] = text;
        }

        return headers;
    }

    private static int? IntAttribute(Message message, string name) =>
        message.Attributes is { } attributes
        && attributes.TryGetValue(name, out var text)
        && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static long? LongAttribute(Message message, string name) =>
        message.Attributes is { } attributes
        && attributes.TryGetValue(name, out var text)
        && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
}
