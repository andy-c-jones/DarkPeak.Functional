using System.Globalization;
using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

public sealed class ServiceBusMessageMapperShould
{
    [Test]
    public async Task Map_an_outbound_message_onto_a_service_bus_message()
    {
        var outbound = Messages.Outbound("q", "m-1", orderingKey: "k-1") with
        {
            CorrelationId = "c-1",
            ReplyTo = new ReplyAddress("replies", "s-1"),
            Headers = new Dictionary<string, string> { ["traceparent"] = "00-abc-def-01", ["tenant"] = "t1" },
        };

        var mapped = Mapped(outbound);

        await Assert.That(mapped.MessageId).IsEqualTo("m-1");
        await Assert.That(mapped.Subject).IsEqualTo("test.message");
        await Assert.That(mapped.CorrelationId).IsEqualTo("c-1");
        await Assert.That(mapped.ContentType).IsEqualTo("application/json");
        await Assert.That(mapped.SessionId).IsEqualTo("k-1");
        await Assert.That(mapped.ReplyTo).IsEqualTo("replies");
        await Assert.That(mapped.ReplyToSessionId).IsEqualTo("s-1");
        await Assert.That(mapped.Body.ToArray().SequenceEqual(outbound.Body.ToArray())).IsTrue();
        await Assert.That(mapped.ApplicationProperties["tenant"]).IsEqualTo("t1");
        await Assert.That(mapped.ApplicationProperties["traceparent"]).IsEqualTo("00-abc-def-01");
        await Assert.That(mapped.ApplicationProperties[ServiceBusProperties.MessageId]).IsEqualTo("m-1");
    }

    [Test]
    [Arguments("", "MESSAGE_ID_REQUIRED")]
    [Arguments("k", "ORDERING_KEY_TOO_LONG")]
    [Arguments("r", "REPLY_ADDRESS_TOO_LONG")]
    public async Task Refuse_what_the_broker_would_refuse(string problem, string code)
    {
        var tooLong = new string('x', 129);
        var outbound = problem switch
        {
            "" => Messages.Outbound("q", ""),
            "k" => Messages.Outbound("q", "m-1", orderingKey: tooLong),
            _ => Messages.Outbound("q", "m-1") with { ReplyTo = new ReplyAddress("replies", tooLong) },
        };

        var mapped = ServiceBusMessageMapper.ToMessage(outbound);

        var error = mapped is Failure<ServiceBusMessage, Error>(var failure) ? failure : null;
        await Assert.That(error).IsNotNull();
        await Assert.That(error).IsTypeOf<PublishError>();
        await Assert.That(error!.Code).IsEqualTo(code);
        await Assert.That(((PublishError)error).Destination).IsEqualTo("q");
    }

    [Test]
    [Arguments("x", 32768, true)]
    [Arguments("x", 32769, false)]
    [Arguments("é", 16384, true)]
    [Arguments("é", 16385, false)]
    public async Task Refuse_a_header_value_over_the_brokers_limit_for_one_property_counting_bytes(string character, int count, bool accepted)
    {
        var outbound = Messages.Outbound("q", "m-1") with { Headers = Header("big", string.Concat(Enumerable.Repeat(character, count))) };

        var mapped = ServiceBusMessageMapper.ToMessage(outbound);

        await Assert.That(mapped is Success<ServiceBusMessage, Error>).IsEqualTo(accepted);
        if (!accepted)
        {
            var error = ((Failure<ServiceBusMessage, Error>)mapped).Error;
            await Assert.That(error).IsTypeOf<PublishError>();
            await Assert.That(error.Code).IsEqualTo("HEADER_TOO_LARGE");
            await Assert.That(error.Message).DoesNotContain("big");
        }
    }

    [Test]
    [Arguments(2, true)]
    [Arguments(3, false)]
    public async Task Refuse_headers_that_together_are_over_the_brokers_limit_for_a_message_header(int headers, bool accepted)
    {
        var values = Enumerable.Range(1, headers).ToDictionary(i => $"h-{i}", _ => new string('x', 30_000));
        var outbound = Messages.Outbound("q", "m-1") with { Headers = values };

        var mapped = ServiceBusMessageMapper.ToMessage(outbound);

        await Assert.That(mapped is Success<ServiceBusMessage, Error>).IsEqualTo(accepted);
        if (!accepted)
            await Assert.That(((Failure<ServiceBusMessage, Error>)mapped).Error.Code).IsEqualTo("HEADER_TOTAL_TOO_LARGE");
    }

    [Test]
    public async Task Keep_the_logical_id_for_a_publish_and_derive_an_id_for_a_replay()
    {
        var publish = Mapped(Messages.Outbound("q", "m-1"));
        var replay = Mapped(Messages.Outbound("q", "m-1") with { Headers = Header(MessagingHeaders.ReplayCount, "2") });

        await Assert.That(publish.MessageId).IsEqualTo("m-1");
        await Assert.That(replay.MessageId).IsEqualTo("m-1:replay-2");
        await Assert.That(replay.ApplicationProperties[ServiceBusProperties.MessageId]).IsEqualTo("m-1");
    }

    [Test]
    [Arguments("0")]
    [Arguments("-1")]
    [Arguments("abc")]
    [Arguments("")]
    [Arguments("1234567890")]
    public async Task Ignore_a_replay_count_that_is_not_a_small_positive_number(string count)
    {
        var mapped = Mapped(Messages.Outbound("q", "m-1") with { Headers = Header(MessagingHeaders.ReplayCount, count) });

        await Assert.That(mapped.MessageId).IsEqualTo("m-1");
    }

    [Test]
    public async Task Hash_an_id_longer_than_the_broker_allows_and_keep_the_logical_id()
    {
        var logical = new string('a', 200);

        var mapped = Mapped(Messages.Outbound("q", logical));
        var again = Mapped(Messages.Outbound("q", logical));

        await Assert.That(mapped.MessageId.Length).IsLessThanOrEqualTo(ServiceBusProperties.MaxIdLength);
        await Assert.That(mapped.MessageId).StartsWith("sha256:");
        await Assert.That(mapped.MessageId).IsEqualTo(again.MessageId);
        await Assert.That(mapped.ApplicationProperties[ServiceBusProperties.MessageId]).IsEqualTo(logical);
    }

    [Test]
    public async Task Never_let_a_caller_set_what_the_transport_owns_on_a_send()
    {
        var headers = new Dictionary<string, string>
        {
            [ServiceBusProperties.MessageId] = "forged",
            [MessagingHeaders.DeliveryAttempt] = "9",
            [ServiceBusProperties.DiagnosticId] = "forged",
            [ServiceBusProperties.DeadLetterReason] = "forged",
            [MessagingHeaders.OriginalQueue] = "forged",
            ["kept"] = "yes",
        };

        var mapped = Mapped(Messages.Outbound("q", "m-1") with { Headers = headers });

        await Assert.That(mapped.ApplicationProperties[ServiceBusProperties.MessageId]).IsEqualTo("m-1");
        await Assert.That(mapped.ApplicationProperties.ContainsKey(MessagingHeaders.DeliveryAttempt)).IsFalse();
        await Assert.That(mapped.ApplicationProperties.ContainsKey(ServiceBusProperties.DiagnosticId)).IsFalse();
        await Assert.That(mapped.ApplicationProperties.ContainsKey(ServiceBusProperties.DeadLetterReason)).IsFalse();
        await Assert.That(mapped.ApplicationProperties.ContainsKey(MessagingHeaders.OriginalQueue)).IsFalse();
        await Assert.That(mapped.ApplicationProperties["kept"]).IsEqualTo("yes");
    }

    [Test]
    public async Task Read_a_received_message_as_a_delivery_without_the_transports_own_properties()
    {
        var enqueued = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var received = Received(
            messageId: "broker-id",
            sessionId: "k-1",
            replyTo: "replies",
            replyToSessionId: "s-1",
            subject: "order.placed",
            correlationId: "c-1",
            contentType: "application/json",
            enqueuedAt: enqueued,
            properties: new Dictionary<string, object>
            {
                [ServiceBusProperties.MessageId] = "logical-id",
                [ServiceBusProperties.DiagnosticId] = "00-trace",
                [MessagingHeaders.DeliveryAttempt] = "1",
                ["tenant"] = "t1",
                ["count"] = 42,
                ["flag"] = true,
            });

        var delivery = ServiceBusMessageMapper.ToDelivery(received, "orders");

        await Assert.That(delivery.MessageId).IsEqualTo("logical-id");
        await Assert.That(delivery.Type).IsEqualTo("order.placed");
        await Assert.That(delivery.CorrelationId).IsEqualTo("c-1");
        await Assert.That(delivery.ContentType).IsEqualTo("application/json");
        await Assert.That(delivery.Source).IsEqualTo("orders");
        await Assert.That(delivery.OrderingKey).IsEqualTo("k-1");
        await Assert.That(delivery.ReplyTo).IsEqualTo(new ReplyAddress("replies", "s-1"));
        await Assert.That(delivery.EnqueuedAt).IsEqualTo(enqueued);
        await Assert.That(delivery.Headers.Keys.Order().ToArray()).IsEquivalentTo(new[] { "count", "flag", "tenant" });
        await Assert.That(delivery.Headers["count"]).IsEqualTo("42");
        await Assert.That(delivery.Headers["flag"]).IsEqualTo("true");
    }

    [Test]
    public async Task Fall_back_to_the_brokers_id_for_a_message_another_client_sent()
    {
        var withId = ServiceBusMessageMapper.ToDelivery(Received(messageId: "their-id"), "orders");
        var withoutId = ServiceBusMessageMapper.ToDelivery(Received(messageId: null, sequence: 42), "orders");

        await Assert.That(withId.MessageId).IsEqualTo("their-id");
        await Assert.That(withoutId.MessageId).IsEqualTo("orders/42");
        await Assert.That(withoutId.Type).IsNull();
        await Assert.That(withoutId.ReplyTo).IsNull();
        await Assert.That(withoutId.OrderingKey).IsNull();
    }

    [Test]
    [Arguments(1, null, 1)]
    [Arguments(0, null, 1)]
    [Arguments(3, null, 3)]
    [Arguments(1, "2", 2)]
    [Arguments(2, "2", 3)]
    [Arguments(1, "0", 1)]
    [Arguments(1, "garbage", 1)]
    public async Task Count_the_attempt_from_the_copy_it_carries_and_the_brokers_delivery_count(int deliveryCount, string? carried, int expected)
    {
        var properties = carried is null ? null : new Dictionary<string, object> { [MessagingHeaders.DeliveryAttempt] = carried };

        var attempt = ServiceBusMessageMapper.AttemptOf(Received(deliveryCount: deliveryCount, properties: properties));

        await Assert.That(attempt).IsEqualTo(expected);
    }

    [Test]
    public async Task Build_a_retry_copy_with_a_new_broker_id_the_logical_id_and_the_next_attempt()
    {
        var received = Received(
            body: """{"a":1}""",
            messageId: "m-1",
            sessionId: "k-1",
            replyTo: "replies",
            replyToSessionId: "s-1",
            subject: "order.placed",
            correlationId: "c-1",
            contentType: "application/json",
            properties: new Dictionary<string, object>
            {
                [ServiceBusProperties.MessageId] = "m-1",
                [ServiceBusProperties.DiagnosticId] = "00-trace",
                [ServiceBusProperties.DeadLetterReason] = "old",
                ["tenant"] = "t1",
            });

        var copy = ServiceBusMessageMapper.ToRetryCopy(received, "m-1", nextAttempt: 3);

        await Assert.That(copy.MessageId).IsEqualTo("m-1:3");
        await Assert.That(copy.SessionId).IsEqualTo("k-1");
        await Assert.That(copy.ReplyTo).IsEqualTo("replies");
        await Assert.That(copy.ReplyToSessionId).IsEqualTo("s-1");
        await Assert.That(copy.Subject).IsEqualTo("order.placed");
        await Assert.That(copy.CorrelationId).IsEqualTo("c-1");
        await Assert.That(copy.ContentType).IsEqualTo("application/json");
        await Assert.That(copy.Body.ToString()).IsEqualTo("""{"a":1}""");
        await Assert.That(copy.ApplicationProperties[ServiceBusProperties.MessageId]).IsEqualTo("m-1");
        await Assert.That(copy.ApplicationProperties[MessagingHeaders.DeliveryAttempt]).IsEqualTo("3");
        await Assert.That(copy.ApplicationProperties["tenant"]).IsEqualTo("t1");
        await Assert.That(copy.ApplicationProperties.ContainsKey(ServiceBusProperties.DiagnosticId)).IsFalse();
        await Assert.That(copy.ApplicationProperties.ContainsKey(ServiceBusProperties.DeadLetterReason)).IsFalse();
    }

    [Test]
    public async Task Keep_the_replay_in_the_id_of_a_retry_copy()
    {
        var received = Received(
            messageId: "m-1:replay-2",
            properties: new Dictionary<string, object> { [ServiceBusProperties.MessageId] = "m-1", [MessagingHeaders.ReplayCount] = "2" });

        var copy = ServiceBusMessageMapper.ToRetryCopy(received, "m-1", nextAttempt: 2);

        await Assert.That(copy.MessageId).IsEqualTo("m-1:replay-2:2");
    }

    [Test]
    public async Task Read_a_dead_letter_with_what_the_transport_recorded()
    {
        var now = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var record = ServiceBusMessageMapper.ToDeadLetterRecord(new DeadLetter("invalid", new ValidationError { Message = "bad input" }), "orders", now);
        var properties = record.Properties;
        properties[ServiceBusProperties.MessageId] = "m-1";
        properties[ServiceBusProperties.DeadLetterReason] = record.Reason;
        properties[ServiceBusProperties.DeadLetterErrorDescription] = record.Description!;

        var dead = ServiceBusMessageMapper.ToDeadLettered(Received(messageId: "m-1", properties: properties), "orders");

        await Assert.That(dead.Delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(dead.OriginalQueue).IsEqualTo("orders");
        await Assert.That(dead.Reason).IsEqualTo("invalid");
        await Assert.That(dead.ErrorType).IsEqualTo(nameof(ValidationError));
        await Assert.That(dead.ErrorMessage).IsEqualTo("bad input");
        await Assert.That(dead.DeadLetteredAt).IsEqualTo(now);
        await Assert.That(dead.Delivery.Headers.Keys.Any(ServiceBusProperties.IsTransportOwned)).IsFalse();
    }

    [Test]
    public async Task Record_the_cause_under_a_retry_or_permanent_wrapper_when_dead_lettering()
    {
        var now = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var wrapped = new ValidationError { Message = "the amount is negative" }.AsTransient(TimeSpan.FromSeconds(5)).AsPermanent();

        var record = ServiceBusMessageMapper.ToDeadLetterRecord(new DeadLetter("Permanent: ValidationError", wrapped), "orders", now);

        await Assert.That(record.Reason).IsEqualTo("Permanent: ValidationError");
        await Assert.That(record.Description).IsEqualTo("the amount is negative");
        await Assert.That(record.Properties[MessagingHeaders.DeadLetterErrorType]).IsEqualTo(nameof(ValidationError));
        await Assert.That(record.Properties[MessagingHeaders.OriginalQueue]).IsEqualTo("orders");
    }

    [Test]
    public async Task Keep_the_text_of_an_unexpected_exception_out_of_a_dead_letter_even_inside_a_wrapper()
    {
        var now = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var internalError = new InternalError { Message = "NullReferenceException at Orders.Handle, card 4111-1111-1111-1111", Code = "BOOM" };

        var plain = ServiceBusMessageMapper.ToDeadLetterRecord(new DeadLetter("Failed", internalError), "orders", now);
        var wrapped = ServiceBusMessageMapper.ToDeadLetterRecord(new DeadLetter("Failed", internalError.AsTransient()), "orders", now);

        foreach (var record in new[] { plain, wrapped })
        {
            await Assert.That(record.Description).IsEqualTo(internalError.ForTheWire().Message);
            await Assert.That(record.Description).DoesNotContain("4111");
            await Assert.That(record.Properties[MessagingHeaders.DeadLetterErrorType]).IsEqualTo(nameof(InternalError));
        }
    }

    [Test]
    public async Task Show_the_brokers_reason_for_a_message_the_broker_dead_lettered()
    {
        var properties = new Dictionary<string, object>
        {
            [ServiceBusProperties.DeadLetterReason] = "MaxDeliveryCountExceeded",
            [ServiceBusProperties.DeadLetterErrorDescription] = new string('d', 500),
        };

        var dead = ServiceBusMessageMapper.ToDeadLettered(Received(properties: properties), "orders");

        await Assert.That(dead.Reason).IsEqualTo("MaxDeliveryCountExceeded");
        await Assert.That(dead.OriginalQueue).IsEqualTo("orders");
        await Assert.That(dead.ErrorType).IsNull();
        await Assert.That(dead.ErrorMessage!.Length).IsEqualTo(ServiceBusProperties.MaxErrorMessageLength);
        await Assert.That(dead.DeadLetteredAt).IsNull();
    }

    [Test]
    public async Task Write_properties_as_text_with_the_invariant_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var moment = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);
            await Assert.That(ServiceBusMessageMapper.Stringify(1234.5)).IsEqualTo("1234.5");
            await Assert.That(ServiceBusMessageMapper.Stringify(1234.5m)).IsEqualTo("1234.5");
            await Assert.That(ServiceBusMessageMapper.Stringify(42L)).IsEqualTo("42");
            await Assert.That(ServiceBusMessageMapper.Stringify(true)).IsEqualTo("true");
            await Assert.That(ServiceBusMessageMapper.Stringify(false)).IsEqualTo("false");
            await Assert.That(ServiceBusMessageMapper.Stringify(moment)).IsEqualTo("2030-05-06T07:08:09.0000000+00:00");
            await Assert.That(ServiceBusMessageMapper.Stringify(TimeSpan.FromSeconds(90))).IsEqualTo("00:01:30");
            await Assert.That(ServiceBusMessageMapper.Stringify(new Guid("00000000-0000-0000-0000-000000000001"))).IsEqualTo("00000000-0000-0000-0000-000000000001");
            await Assert.That(ServiceBusMessageMapper.Stringify(new byte[] { 1, 2, 3 })).IsEqualTo("AQID");
            await Assert.That(ServiceBusMessageMapper.Stringify(null)).IsNull();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public async Task Cut_a_text_to_a_length()
    {
        await Assert.That(ServiceBusMessageMapper.Truncate(null, 5)).IsNull();
        await Assert.That(ServiceBusMessageMapper.Truncate("short", 5)).IsEqualTo("short");
        await Assert.That(ServiceBusMessageMapper.Truncate("longer than five", 5)).IsEqualTo("longe");
    }

    private static ServiceBusMessage Mapped(OutboundMessage message) =>
        ServiceBusMessageMapper.ToMessage(message) is Success<ServiceBusMessage, Error>(var mapped)
            ? mapped
            : throw new InvalidOperationException("The message was refused.");

    private static Dictionary<string, string> Header(string name, string value) => new() { [name] = value };

    private static ServiceBusReceivedMessage Received(
        string body = "{}",
        string? messageId = "broker-1",
        string? sessionId = null,
        string? replyTo = null,
        string? replyToSessionId = null,
        string? subject = null,
        string? correlationId = null,
        string? contentType = null,
        int deliveryCount = 1,
        long sequence = 7,
        DateTimeOffset? enqueuedAt = null,
        IDictionary<string, object>? properties = null) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(body),
            messageId: messageId,
            sessionId: sessionId,
            replyToSessionId: replyToSessionId,
            timeToLive: TimeSpan.FromDays(1),
            correlationId: correlationId,
            subject: subject,
            contentType: contentType,
            replyTo: replyTo,
            properties: properties,
            lockTokenGuid: Guid.NewGuid(),
            deliveryCount: deliveryCount,
            sequenceNumber: sequence,
            enqueuedTime: enqueuedAt ?? default);
}
