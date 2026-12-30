using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>Names and limits the transport shares between the send path, the receive path and the dead-letter path.</summary>
internal static class ServiceBusProperties
{
    /// <summary>The application property that carries the logical message id: the broker-level id of a retry or replay copy differs.</summary>
    public const string MessageId = "darkpeak-message-id";

    /// <summary>The application property that records when the transport dead-lettered a message (round-trip format).</summary>
    public const string DeadLetteredAt = "darkpeak-dead-lettered-at";

    /// <summary>The application property the SDK reads the dead-letter reason from.</summary>
    public const string DeadLetterReason = "DeadLetterReason";

    /// <summary>The application property the SDK reads the dead-letter error description from.</summary>
    public const string DeadLetterErrorDescription = "DeadLetterErrorDescription";

    /// <summary>The application property the SDK sets for its own distributed tracing.</summary>
    public const string DiagnosticId = "Diagnostic-Id";

    /// <summary>The longest message id, session id and reply session id Service Bus accepts.</summary>
    public const int MaxIdLength = 128;

    /// <summary>The largest value of one message property Service Bus accepts, in UTF-8 bytes (32 KB).</summary>
    public const int MaxPropertyBytes = 32 * 1024;

    /// <summary>The largest total of the properties of a message, user and system, Service Bus accepts, in UTF-8 bytes (64 KB).</summary>
    public const int MaxHeaderBytes = 64 * 1024;

    /// <summary>The longest error message kept on a dead letter.</summary>
    public const int MaxErrorMessageLength = 200;

    /// <summary>The longest dead-letter reason the transport passes to the broker.</summary>
    public const int MaxReasonLength = 1024;

    /// <summary>
    /// Says whether an application property belongs to the transport or to the SDK. Such a property never reaches <see cref="Delivery.Headers"/>
    /// (a replayed message must start from attempt 1 and must not carry the previous dead-letter bookkeeping), and a caller cannot set it on a send.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <returns><c>true</c> when the transport owns it.</returns>
    public static bool IsTransportOwned(string name) => name is
        MessageId
        or DeadLetteredAt
        or DeadLetterReason
        or DeadLetterErrorDescription
        or DiagnosticId
        or MessagingHeaders.DeliveryAttempt
        or MessagingHeaders.DeadLetterReason
        or MessagingHeaders.DeadLetterErrorType
        or MessagingHeaders.DeadLetterErrorMessage
        or MessagingHeaders.OriginalQueue;
}

/// <summary>What the transport passes to the broker to dead-letter a message.</summary>
/// <param name="Reason">The native dead-letter reason (never empty, at most <see cref="ServiceBusProperties.MaxReasonLength"/> characters).</param>
/// <param name="Description">The native error description, at most <see cref="ServiceBusProperties.MaxErrorMessageLength"/> characters, or <c>null</c>.</param>
/// <param name="Properties">The application properties to set on the dead letter.</param>
internal readonly record struct DeadLetterRecord(string Reason, string? Description, Dictionary<string, object> Properties);

/// <summary>Maps between the transport SPI's messages and the Service Bus SDK's.</summary>
internal static class ServiceBusMessageMapper
{
    /// <summary>Turns an outbound message into a Service Bus message, or says why it cannot be sent.</summary>
    /// <param name="message">The outbound message.</param>
    /// <returns>The Service Bus message, or a <see cref="PublishError"/>.</returns>
    public static Result<ServiceBusMessage, Error> ToMessage(OutboundMessage message)
    {
        if (string.IsNullOrEmpty(message.MessageId))
            return Rejected(message, "MESSAGE_ID_REQUIRED", "A message needs a logical message id.");

        if (message.OrderingKey is { Length: > ServiceBusProperties.MaxIdLength })
            return Rejected(message, "ORDERING_KEY_TOO_LONG", $"The ordering key becomes the session id, which Service Bus limits to {ServiceBusProperties.MaxIdLength} characters.");

        if (message.ReplyTo is { } reply && (reply.Session?.Length > ServiceBusProperties.MaxIdLength || reply.Destination.Length > ServiceBusProperties.MaxIdLength))
            return Rejected(message, "REPLY_ADDRESS_TOO_LONG", $"The reply address is limited to {ServiceBusProperties.MaxIdLength} characters.");

        var replayCount = message.Headers.TryGetValue(MessagingHeaders.ReplayCount, out var replay) ? ValidReplayCount(replay) : null;
        var sbMessage = new ServiceBusMessage(BinaryData.FromBytes(message.Body))
        {
            MessageId = BrokerId(message.MessageId, replayCount, attempt: 1),
            Subject = message.Type,
            CorrelationId = message.CorrelationId,
            ContentType = message.ContentType,
            SessionId = message.OrderingKey,
            ReplyTo = message.ReplyTo?.Destination,
            ReplyToSessionId = message.ReplyTo?.Session,
        };

        // The broker refuses a message whose properties are too big, and a native batch holding it with it. A message certainly over a documented limit fails
        // alone, here. The sizes are lower bounds (the UTF-8 bytes of the values), so a message the broker would accept is never refused.
        var headerBytes = Utf8Bytes(sbMessage.MessageId) + Utf8Bytes(sbMessage.Subject) + Utf8Bytes(sbMessage.CorrelationId) + Utf8Bytes(sbMessage.ContentType)
            + Utf8Bytes(sbMessage.SessionId) + Utf8Bytes(sbMessage.ReplyTo) + Utf8Bytes(sbMessage.ReplyToSessionId) + Utf8Bytes(message.MessageId);
        foreach (var (name, value) in message.Headers)
        {
            if (string.IsNullOrEmpty(name) || value is null || ServiceBusProperties.IsTransportOwned(name))
                continue;

            var size = Utf8Bytes(value);
            if (size > ServiceBusProperties.MaxPropertyBytes)
                return Rejected(message, "HEADER_TOO_LARGE", $"A header value is larger than the {ServiceBusProperties.MaxPropertyBytes / 1024} KB Service Bus allows for one message property.");

            headerBytes += size;
            sbMessage.ApplicationProperties[name] = value;
        }

        if (headerBytes > ServiceBusProperties.MaxHeaderBytes)
            return Rejected(message, "HEADER_TOTAL_TOO_LARGE", $"The headers and properties of the message together are larger than the {ServiceBusProperties.MaxHeaderBytes / 1024} KB Service Bus allows.");

        sbMessage.ApplicationProperties[ServiceBusProperties.MessageId] = message.MessageId;
        return Result.Success<ServiceBusMessage, Error>(sbMessage);
    }

    /// <summary>
    /// Builds the scheduled copy a delayed <see cref="Redeliver"/> sends before the original is completed: the same message with a new
    /// broker-level id (so that duplicate detection cannot drop it), the logical id and the next attempt in application properties.
    /// </summary>
    /// <param name="original">The message as received.</param>
    /// <param name="logicalId">The logical message id of <paramref name="original"/>.</param>
    /// <param name="nextAttempt">The attempt number the copy will be delivered as.</param>
    /// <returns>The copy.</returns>
    public static ServiceBusMessage ToRetryCopy(ServiceBusReceivedMessage original, string logicalId, int nextAttempt)
    {
        var copy = new ServiceBusMessage(original);
        var replayCount = original.ApplicationProperties.TryGetValue(MessagingHeaders.ReplayCount, out var replay) ? ValidReplayCount(Stringify(replay)) : null;
        copy.MessageId = BrokerId(logicalId, replayCount, nextAttempt);
        copy.ApplicationProperties.Remove(ServiceBusProperties.DiagnosticId);
        copy.ApplicationProperties.Remove(ServiceBusProperties.DeadLetterReason);
        copy.ApplicationProperties.Remove(ServiceBusProperties.DeadLetterErrorDescription);
        copy.ApplicationProperties[ServiceBusProperties.MessageId] = logicalId;
        copy.ApplicationProperties[MessagingHeaders.DeliveryAttempt] = nextAttempt.ToString(CultureInfo.InvariantCulture);
        return copy;
    }

    /// <summary>
    /// Derives the id the broker sees. A normal publish keeps the logical id, so that an outbox re-send is absorbed by duplicate detection;
    /// a replay (the replay-count header) and a retry copy (attempt above 1) get an id of their own, and an id above the broker's limit is hashed.
    /// </summary>
    /// <param name="logicalId">The logical message id.</param>
    /// <param name="replayCount">The replay count, when the message is a replay.</param>
    /// <param name="attempt">The attempt the message will be delivered as.</param>
    /// <returns>The broker-level message id.</returns>
    public static string BrokerId(string logicalId, string? replayCount, int attempt)
    {
        var id = replayCount is null ? logicalId : $"{logicalId}:replay-{replayCount}";
        if (attempt > 1)
            id = $"{id}:{attempt.ToString(CultureInfo.InvariantCulture)}";

        return id.Length <= ServiceBusProperties.MaxIdLength
            ? id
            : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    }

    /// <summary>Reads a received message as a delivery. It never throws: a message the transport cannot read still has to reach the runtime.</summary>
    /// <param name="message">The received message.</param>
    /// <param name="queue">The queue it came from.</param>
    /// <returns>The delivery.</returns>
    public static Delivery ToDelivery(ServiceBusReceivedMessage message, string queue)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in message.ApplicationProperties)
        {
            if (!ServiceBusProperties.IsTransportOwned(name) && Stringify(value) is { } text)
                headers[name] = text;
        }

        return new Delivery
        {
            MessageId = LogicalIdOf(message, queue),
            Type = Clean(message.Subject),
            CorrelationId = Clean(message.CorrelationId),
            ContentType = Clean(message.ContentType),
            Source = queue,
            Body = BodyOf(message),
            DeliveryAttempt = AttemptOf(message),
            EnqueuedAt = message.EnqueuedTime == default ? null : message.EnqueuedTime,
            Headers = headers,
            ReplyTo = Clean(message.ReplyTo) is { } replyTo ? new ReplyAddress(replyTo, Clean(message.ReplyToSessionId)) : null,
            OrderingKey = Clean(message.SessionId),
        };
    }

    /// <summary>Reads a message taken from a dead-letter sub-queue.</summary>
    /// <param name="message">The received or peeked message.</param>
    /// <param name="queue">The source queue (not the sub-queue).</param>
    /// <returns>The dead letter.</returns>
    public static DeadLetteredMessage ToDeadLettered(ServiceBusReceivedMessage message, string queue)
    {
        var properties = message.ApplicationProperties;
        return new DeadLetteredMessage
        {
            Delivery = ToDelivery(message, queue),
            OriginalQueue = Property(properties, MessagingHeaders.OriginalQueue) ?? queue,
            Reason = Clean(message.DeadLetterReason) ?? Property(properties, MessagingHeaders.DeadLetterReason) ?? "Unknown",
            ErrorType = Property(properties, MessagingHeaders.DeadLetterErrorType),
            ErrorMessage = Truncate(
                Clean(message.DeadLetterErrorDescription) ?? Property(properties, MessagingHeaders.DeadLetterErrorMessage),
                ServiceBusProperties.MaxErrorMessageLength),
            DeadLetteredAt = DateTimeOffset.TryParse(
                Property(properties, ServiceBusProperties.DeadLetteredAt), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null,
        };
    }

    /// <summary>
    /// What the transport hands the broker to dead-letter a message: the reason and description the broker shows (cut to the lengths it accepts) and
    /// the application properties that carry the failure's type, the queue it came from and the time. The failure is recorded as it may leave the
    /// process, the same as the other transports record it: the type and the message of the cause under any <see cref="TransientError"/> or
    /// <see cref="PermanentError"/> wrapper (<see cref="MessagingErrors.Cause"/>), with the text of an unexpected exception replaced
    /// (<see cref="MessagingErrors.ForTheWire"/>).
    /// </summary>
    /// <param name="deadLetter">The disposition the processor returned.</param>
    /// <param name="queue">The queue the message is dead-lettered from.</param>
    /// <param name="now">The current time.</param>
    /// <returns>What to pass to the broker.</returns>
    public static DeadLetterRecord ToDeadLetterRecord(DeadLetter deadLetter, string queue, DateTimeOffset now)
    {
        var cause = deadLetter.Error.Cause().ForTheWire();
        var reason = Truncate(deadLetter.Reason, ServiceBusProperties.MaxReasonLength);
        var description = Truncate(cause.Message, ServiceBusProperties.MaxErrorMessageLength);
        return new DeadLetterRecord(
            string.IsNullOrEmpty(reason) ? "Unknown" : reason,
            string.IsNullOrEmpty(description) ? null : description,
            new Dictionary<string, object>
            {
                [MessagingHeaders.DeadLetterErrorType] = cause.GetType().Name,
                [MessagingHeaders.OriginalQueue] = queue,
                [ServiceBusProperties.DeadLetteredAt] = now.ToString("O", CultureInfo.InvariantCulture),
            });
    }

    /// <summary>Reads the logical message id: the application property when a DarkPeak publisher set it, else the broker's id.</summary>
    /// <param name="message">The received message.</param>
    /// <param name="queue">The queue, for the last-resort id.</param>
    /// <returns>The logical id.</returns>
    public static string LogicalIdOf(ServiceBusReceivedMessage message, string queue)
    {
        if (Property(message.ApplicationProperties, ServiceBusProperties.MessageId) is { } logical)
            return logical;

        return Clean(message.MessageId) ?? $"{queue}/{message.SequenceNumber.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Counts the deliveries of a message: the attempt a retry copy carries (1 when absent) plus the broker's delivery count, which
    /// includes every abandon and every lock that lapsed.
    /// </summary>
    /// <param name="message">The received message.</param>
    /// <returns>The attempt, 1 for the first delivery.</returns>
    public static int AttemptOf(ServiceBusReceivedMessage message)
    {
        var carried = message.ApplicationProperties.TryGetValue(MessagingHeaders.DeliveryAttempt, out var raw) && ToInt(raw) is >= 1 and var attempt
            ? attempt
            : 1;

        return carried + Math.Max(message.DeliveryCount, 1) - 1;
    }

    /// <summary>Cuts a text to a length.</summary>
    /// <param name="text">The text.</param>
    /// <param name="max">The longest length kept.</param>
    /// <returns>The text, cut when it is longer than <paramref name="max"/>.</returns>
    public static string? Truncate(string? text, int max) => text is null || text.Length <= max ? text : text[..max];

    /// <summary>Writes an application property as the text a header carries, with the invariant culture.</summary>
    /// <param name="value">The property value.</param>
    /// <returns>The text, or <c>null</c> for no value.</returns>
    public static string? Stringify(object? value) => value switch
    {
        null => null,
        string text => text,
        bool flag => flag ? "true" : "false",
        DateTimeOffset moment => moment.ToString("O", CultureInfo.InvariantCulture),
        DateTime moment => moment.ToString("O", CultureInfo.InvariantCulture),
        TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
        Guid guid => guid.ToString("D"),
        Uri uri => uri.OriginalString,
        byte[] bytes => Convert.ToBase64String(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static ReadOnlyMemory<byte> BodyOf(ServiceBusReceivedMessage message)
    {
        try
        {
            return message.Body.ToMemory();
        }
        catch (NotSupportedException)
        {
            // An AMQP value or sequence body written by another client: there are no bytes to hand over, and the runtime dead-letters it as unreadable.
            return ReadOnlyMemory<byte>.Empty;
        }
    }

    private static string? Property(IReadOnlyDictionary<string, object> properties, string name) =>
        properties.TryGetValue(name, out var value) ? Clean(Stringify(value)) : null;

    private static string? Clean(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static int? ToInt(object? value) => value switch
    {
        int number => number,
        long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
        string text when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
        _ => null,
    };

    private static string? ValidReplayCount(string? text) =>
        text is { Length: > 0 and <= 9 } && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= 1
            ? count.ToString(CultureInfo.InvariantCulture)
            : null;

    private static int Utf8Bytes(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    private static Result<ServiceBusMessage, Error> Rejected(OutboundMessage message, string code, string text) =>
        Result.Failure<ServiceBusMessage, Error>(new PublishError { Message = text, Code = code, Destination = message.Destination });
}
