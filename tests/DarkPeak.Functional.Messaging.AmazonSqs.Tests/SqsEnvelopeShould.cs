using System.Globalization;
using System.Text;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsEnvelopeShould
{
    private static OutboundMessage Outbound(byte[]? body = null) => new()
    {
        Destination = "orders",
        MessageId = "m-1",
        ContentType = "application/json",
        Body = body ?? Encoding.UTF8.GetBytes("""{"id":1}"""),
    };

    private static Message Received(SqsPacked packed, int count = 1, string? group = null)
    {
        var system = new Dictionary<string, string>
        {
            ["ApproximateReceiveCount"] = count.ToString(CultureInfo.InvariantCulture),
            ["SentTimestamp"] = "1767268800000",
        };

        if (group is not null)
            system["MessageGroupId"] = group;

        return new Message
        {
            MessageId = "sqs-id",
            ReceiptHandle = "receipt",
            Body = packed.Body,
            MessageAttributes = packed.Attributes,
            Attributes = system,
        };
    }

    private static Delivery RoundTrip(OutboundMessage message, int count = 1) =>
        SqsEnvelope.Unpack(Received(SqsEnvelope.Pack(message), count), "orders", out _);

    [Test]
    public async Task Carry_everything_the_publisher_set_through_a_round_trip()
    {
        var delivery = RoundTrip(Outbound() with
        {
            Type = "order.placed",
            CorrelationId = "corr-1",
            OrderingKey = "customer-7",
            ReplyTo = new ReplyAddress("reply-queue", "session-1"),
            Headers = new Dictionary<string, string> { ["x-tenant"] = "acme", ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
        });

        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(delivery.Type).IsEqualTo("order.placed");
        await Assert.That(delivery.CorrelationId).IsEqualTo("corr-1");
        await Assert.That(delivery.ContentType).IsEqualTo("application/json");
        await Assert.That(delivery.OrderingKey).IsEqualTo("customer-7");
        await Assert.That(delivery.ReplyTo).IsEqualTo(new ReplyAddress("reply-queue", "session-1"));
        await Assert.That(delivery.Source).IsEqualTo("orders");
        await Assert.That(delivery.Headers["x-tenant"]).IsEqualTo("acme");
        await Assert.That(delivery.Headers["traceparent"]).IsEqualTo("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("""{"id":1}""");
    }

    [Test]
    public async Task Leave_out_what_the_publisher_did_not_set()
    {
        var delivery = RoundTrip(Outbound());

        await Assert.That(delivery.Type).IsNull();
        await Assert.That(delivery.CorrelationId).IsNull();
        await Assert.That(delivery.OrderingKey).IsNull();
        await Assert.That(delivery.ReplyTo).IsNull();
        await Assert.That(delivery.Headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Carry_a_reply_address_without_a_session()
    {
        var delivery = RoundTrip(Outbound() with { ReplyTo = new ReplyAddress("darkpeak-reply-abc") });

        await Assert.That(delivery.ReplyTo).IsEqualTo(new ReplyAddress("darkpeak-reply-abc", null));
    }

    [Test]
    [Arguments("x-tenant")]
    [Arguments("a header with spaces")]
    [Arguments("x:y/z.w")]
    [Arguments("ünïcode-ключ-键")]
    [Arguments("darkpeak-delivery-attempt")]
    public async Task Carry_any_header_name_and_value_unchanged(string name)
    {
        var value = "v \"quoted\" \\ back/slash \u00e9 \u0416 \ud83d\ude00 \t tab";
        var delivery = RoundTrip(Outbound() with { Headers = new Dictionary<string, string> { [name] = value } });

        await Assert.That(delivery.Headers[name]).IsEqualTo(value);
    }

    [Test]
    public async Task Send_the_whole_envelope_in_one_message_attribute_that_SQS_accepts()
    {
        var packed = SqsEnvelope.Pack(Outbound() with
        {
            Headers = new Dictionary<string, string> { ["x-1"] = "a", ["x 2"] = "b", ["ключ"] = "c" },
        });

        var attribute = packed.Attributes.Single();
        await Assert.That(attribute.Key).IsEqualTo(SqsEnvelope.HeadersAttribute);
        await Assert.That(attribute.Value.DataType).IsEqualTo("String");
        await Assert.That(attribute.Value.StringValue).IsNotNull();
    }

    [Test]
    public async Task Send_a_text_body_as_text_so_that_it_can_be_read_in_the_console()
    {
        var packed = SqsEnvelope.Pack(Outbound());

        await Assert.That(packed.Body).IsEqualTo("""{"id":1}""");
        await Assert.That(packed.Attributes[SqsEnvelope.HeadersAttribute].StringValue!).DoesNotContain("bodyEncoding");
    }

    [Test]
    public async Task Send_a_body_that_is_not_text_as_base64_and_get_the_same_bytes_back()
    {
        byte[] bytes = [0xFF, 0xFE, 0x00, 0x01, 0x80, 0xC3, 0x28];

        var packed = SqsEnvelope.Pack(Outbound(bytes));
        var delivery = SqsEnvelope.Unpack(Received(packed), "orders", out var unreadable);

        await Assert.That(packed.Body).IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(unreadable).IsFalse();
        await Assert.That(delivery.Body.ToArray()).IsEquivalentTo(bytes, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("line one\r\nline two")]
    [Arguments("bell\a")]
    [Arguments("nul\0nul")]
    [Arguments("tab\tand\nnewline are fine but \u0001 is not")]
    public async Task Send_a_body_with_characters_SQS_rejects_or_may_normalize_as_base64(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);

        var packed = SqsEnvelope.Pack(Outbound(bytes));
        var delivery = SqsEnvelope.Unpack(Received(packed), "orders", out _);

        await Assert.That(packed.Body).IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(delivery.Body.ToArray()).IsEquivalentTo(bytes, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Keep_tabs_newlines_and_unicode_as_text()
    {
        var text = "tab\tnewline\nunicode \u00e9\u0416\u952e emoji \ud83d\ude00";

        var packed = SqsEnvelope.Pack(Outbound(Encoding.UTF8.GetBytes(text)));

        await Assert.That(packed.Body).IsEqualTo(text);
    }

    [Test]
    public async Task Send_an_empty_body_as_a_placeholder_because_SQS_refuses_an_empty_message_and_read_it_back_empty()
    {
        var packed = SqsEnvelope.Pack(Outbound([]));
        var delivery = SqsEnvelope.Unpack(Received(packed), "orders", out _);

        await Assert.That(packed.Body.Length).IsGreaterThan(0);
        await Assert.That(delivery.Body.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Count_the_attributes_the_way_SQS_does_for_the_size_limit()
    {
        var packed = SqsEnvelope.Pack(Outbound());
        var attribute = packed.Attributes[SqsEnvelope.HeadersAttribute];
        var expected = Encoding.UTF8.GetByteCount(packed.Body)
            + Encoding.UTF8.GetByteCount(SqsEnvelope.HeadersAttribute)
            + Encoding.UTF8.GetByteCount("String")
            + Encoding.UTF8.GetByteCount(attribute.StringValue!);

        await Assert.That(packed.Size).IsEqualTo(expected);
    }

    [Test]
    public async Task Take_the_delivery_attempt_from_the_receive_count_and_the_enqueue_time_from_the_sent_timestamp()
    {
        var delivery = RoundTrip(Outbound(), count: 4);

        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(4);
        await Assert.That(delivery.EnqueuedAt).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1767268800000));
    }

    [Test]
    public async Task Count_the_first_delivery_as_attempt_one_when_the_broker_reports_no_count()
    {
        var message = Received(SqsEnvelope.Pack(Outbound()));
        message.Attributes.Remove("ApproximateReceiveCount");

        var delivery = SqsEnvelope.Unpack(message, "orders", out _);

        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(1);
    }

    [Test]
    public async Task Use_the_message_group_as_the_ordering_key_of_a_message_that_carries_none()
    {
        var message = Received(SqsEnvelope.Pack(Outbound()), group: "group-9");

        var delivery = SqsEnvelope.Unpack(message, "orders.fifo", out _);

        await Assert.That(delivery.OrderingKey).IsEqualTo("group-9");
    }

    [Test]
    public async Task Prefer_the_ordering_key_of_the_publisher_over_the_hash_of_it_that_names_the_group()
    {
        var long_key = new string('k', 300);
        var message = Received(SqsEnvelope.Pack(Outbound() with { OrderingKey = long_key }), group: SqsEnvelope.BrokerId(long_key));

        var delivery = SqsEnvelope.Unpack(message, "orders.fifo", out _);

        await Assert.That(delivery.OrderingKey).IsEqualTo(long_key);
    }

    [Test]
    public async Task Deliver_a_message_from_another_producer_as_it_is()
    {
        var message = new Message
        {
            MessageId = "foreign-1",
            ReceiptHandle = "r",
            Body = "plain text from somewhere else",
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                ["tenant"] = new() { DataType = "String", StringValue = "acme" },
                ["priority"] = new() { DataType = "Number", StringValue = "5" },
                ["blob"] = new() { DataType = "Binary", BinaryValue = new MemoryStream([1, 2, 3]) },
            },
            Attributes = new Dictionary<string, string> { ["ApproximateReceiveCount"] = "2" },
        };

        var delivery = SqsEnvelope.Unpack(message, "orders", out var unreadable);

        await Assert.That(unreadable).IsFalse();
        await Assert.That(delivery.MessageId).IsEqualTo("foreign-1");
        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(2);
        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("plain text from somewhere else");
        await Assert.That(delivery.Headers["tenant"]).IsEqualTo("acme");
        await Assert.That(delivery.Headers["priority"]).IsEqualTo("5");
        await Assert.That(delivery.Headers.ContainsKey("blob")).IsFalse();
        await Assert.That(delivery.Type).IsNull();
        await Assert.That(delivery.ContentType).IsNull();
    }

    [Test]
    [Arguments("not json at all")]
    [Arguments("[1,2,3]")]
    [Arguments("{\"messageId\": ")]
    public async Task Deliver_a_message_whose_envelope_cannot_be_read_as_a_foreign_message_and_say_so(string envelope)
    {
        var message = Received(SqsEnvelope.Pack(Outbound()));
        message.MessageAttributes[SqsEnvelope.HeadersAttribute] = SqsEnvelope.StringAttribute(envelope);

        var delivery = SqsEnvelope.Unpack(message, "orders", out var unreadable);

        await Assert.That(unreadable).IsTrue();
        await Assert.That(delivery.MessageId).IsEqualTo("sqs-id");
        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("""{"id":1}""");
    }

    [Test]
    [Arguments("""{"messageId":"x\ud800"}""")]
    [Arguments("""{"type":"t\udc00"}""")]
    [Arguments("""{"\ud800":"x"}""")]
    [Arguments("""{"headers":{"k":"v\ud800"}}""")]
    [Arguments("""{"headers":{"k\ud800":"v"}}""")]
    [Arguments("""{"replyTo":{"destination":"d\ud800"}}""")]
    [Arguments("""{"replyTo":{"\udc00":"d","destination":"ok"}}""")]
    [Arguments("""{"messageId":"fine","orderingKey":"k\ud83d"}""")]
    public async Task Deliver_a_message_whose_envelope_holds_a_lone_surrogate_as_a_foreign_message_instead_of_throwing(string envelope)
    {
        var message = Received(SqsEnvelope.Pack(Outbound()));
        message.MessageAttributes[SqsEnvelope.HeadersAttribute] = SqsEnvelope.StringAttribute(envelope);

        var delivery = SqsEnvelope.Unpack(message, "orders", out var unreadable);

        await Assert.That(unreadable).IsTrue();
        await Assert.That(delivery.MessageId).IsEqualTo("sqs-id");
        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("""{"id":1}""");
    }

    [Test]
    public async Task Deliver_a_message_whose_base64_body_cannot_be_decoded_as_a_foreign_message_and_say_so()
    {
        var message = Received(SqsEnvelope.Pack(Outbound([0xFF, 0xFE])));
        message.Body = "this is !!! not base64";

        var delivery = SqsEnvelope.Unpack(message, "orders", out var unreadable);

        await Assert.That(unreadable).IsTrue();
        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("this is !!! not base64");
    }

    [Test]
    public async Task Use_a_group_id_or_deduplication_id_as_it_is_when_SQS_accepts_it()
    {
        await Assert.That(SqsEnvelope.BrokerId("customer-7")).IsEqualTo("customer-7");
        await Assert.That(SqsEnvelope.BrokerId("a!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~")).IsEqualTo("a!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~");
    }

    [Test]
    [Arguments("has a space")]
    [Arguments("\u00fcn\u00efcode")]
    [Arguments("tab\there")]
    public async Task Hash_a_group_id_that_SQS_would_refuse_and_hash_it_the_same_way_every_time(string key)
    {
        var first = SqsEnvelope.BrokerId(key);
        var second = SqsEnvelope.BrokerId(key);

        await Assert.That(first).IsEqualTo(second);
        await Assert.That(first).StartsWith("h-");
        await Assert.That(first.Length).IsEqualTo(2 + 64);
        await Assert.That(first).IsNotEqualTo(SqsEnvelope.BrokerId(key + "x"));
    }

    [Test]
    public async Task Hash_a_group_id_of_more_than_128_characters()
    {
        var key = new string('k', 129);

        await Assert.That(SqsEnvelope.BrokerId(key)).StartsWith("h-");
        await Assert.That(SqsEnvelope.BrokerId(new string('k', 128))).IsEqualTo(new string('k', 128));
    }

    [Test]
    public async Task Give_a_replayed_message_a_deduplication_id_of_its_own_so_that_a_FIFO_queue_does_not_drop_it()
    {
        var original = SqsEnvelope.DeduplicationId("m-1", 0);
        var firstReplay = SqsEnvelope.DeduplicationId("m-1", 1);
        var secondReplay = SqsEnvelope.DeduplicationId("m-1", 2);

        await Assert.That(original).IsEqualTo("m-1");
        await Assert.That(firstReplay).IsNotEqualTo(original);
        await Assert.That(secondReplay).IsNotEqualTo(firstReplay);
    }

    [Test]
    public async Task Read_the_replay_count_from_the_header_and_ignore_a_value_that_is_not_a_count()
    {
        await Assert.That(SqsEnvelope.ReplayCount(new Dictionary<string, string> { [MessagingHeaders.ReplayCount] = "3" })).IsEqualTo(3);
        await Assert.That(SqsEnvelope.ReplayCount(new Dictionary<string, string> { [MessagingHeaders.ReplayCount] = "-1" })).IsEqualTo(0);
        await Assert.That(SqsEnvelope.ReplayCount(new Dictionary<string, string> { [MessagingHeaders.ReplayCount] = "many" })).IsEqualTo(0);
        await Assert.That(SqsEnvelope.ReplayCount(new Dictionary<string, string>())).IsEqualTo(0);
    }

    [Test]
    public async Task Give_the_dead_letter_copy_a_deduplication_id_that_differs_from_the_original_and_between_replays()
    {
        await Assert.That(SqsEnvelope.DeadLetterDeduplicationId("m-1", 0)).IsNotEqualTo(SqsEnvelope.DeduplicationId("m-1", 0));
        await Assert.That(SqsEnvelope.DeadLetterDeduplicationId("m-1", 0)).IsNotEqualTo(SqsEnvelope.DeadLetterDeduplicationId("m-1", 1));
    }

    [Test]
    public async Task Round_trip_the_dead_letter_attribute_and_keep_what_the_reader_needs()
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 30, 5, TimeSpan.Zero);
        var message = new Message
        {
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(
                    SqsEnvelope.WriteDeadLetter("Permanent: ValidationError", "ValidationError", "the amount is negative", "orders", 4, at)),
            },
        };

        var info = SqsEnvelope.ReadDeadLetter(message)!;

        await Assert.That(info.Reason).IsEqualTo("Permanent: ValidationError");
        await Assert.That(info.ErrorType).IsEqualTo("ValidationError");
        await Assert.That(info.ErrorMessage).IsEqualTo("the amount is negative");
        await Assert.That(info.OriginalQueue).IsEqualTo("orders");
        await Assert.That(info.Attempt).IsEqualTo(4);
        await Assert.That(info.At).IsEqualTo(at);
    }

    [Test]
    public async Task Truncate_a_long_reason_and_error_message_instead_of_overflowing_the_attribute()
    {
        var message = new Message
        {
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(
                    SqsEnvelope.WriteDeadLetter(new string('r', 1000), new string('t', 1000), new string('m', 1000), "orders", 1, DateTimeOffset.UnixEpoch)),
            },
        };

        var info = SqsEnvelope.ReadDeadLetter(message)!;

        await Assert.That(info.Reason.Length).IsLessThanOrEqualTo(256);
        await Assert.That(info.ErrorType!.Length).IsLessThanOrEqualTo(128);
        await Assert.That(info.ErrorMessage!.Length).IsLessThanOrEqualTo(200);
    }

    [Test]
    [Arguments(255, 128, 199)]
    [Arguments(256, 127, 200)]
    [Arguments(10, 10, 5)]
    public async Task Never_cut_a_surrogate_pair_in_half_when_it_truncates_the_text_of_the_dead_letter_attribute(int reasonAt, int typeAt, int messageAt)
    {
        // A cut that falls between the two halves of a character would leave a lone surrogate, which the JSON writer replaces by U+FFFD.
        static string Text(int at) => new string('x', at) + "\U0001F600\U0001F600\U0001F600";
        static bool IsCleanPrefix(string? cut, string whole) =>
            cut is not null
            && whole.StartsWith(cut, StringComparison.Ordinal)
            && !cut.Contains('\uFFFD')
            && (cut.Length == 0 || !char.IsHighSurrogate(cut[^1]));

        var written = SqsEnvelope.WriteDeadLetter(Text(reasonAt), Text(typeAt), Text(messageAt), "orders", 1, DateTimeOffset.UnixEpoch);

        using var document = System.Text.Json.JsonDocument.Parse(written);
        var root = document.RootElement;
        var reason = root.GetProperty("reason").GetString();
        var type = root.GetProperty("errorType").GetString();
        var message = root.GetProperty("errorMessage").GetString();
        await Assert.That(IsCleanPrefix(reason, Text(reasonAt))).IsTrue();
        await Assert.That(IsCleanPrefix(type, Text(typeAt))).IsTrue();
        await Assert.That(IsCleanPrefix(message, Text(messageAt))).IsTrue();
        await Assert.That(reason!.Length).IsLessThanOrEqualTo(256);
        await Assert.That(type!.Length).IsLessThanOrEqualTo(128);
        await Assert.That(message!.Length).IsLessThanOrEqualTo(200);
        await Assert.That(message.Any(char.IsSurrogate)).IsEqualTo(messageAt + 6 <= 200);
    }

    [Test]
    public async Task Write_a_short_dead_letter_attribute_that_keeps_the_reason_the_queue_and_the_time_and_leaves_out_the_error()
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 30, 5, TimeSpan.Zero);
        var reason = new string('r', 200);
        var full = SqsEnvelope.WriteDeadLetter(reason, "ValidationError", new string('m', 150), "orders", 4, at);
        var shortened = SqsEnvelope.WriteShortDeadLetter(reason, "orders", 4, at);

        var info = SqsEnvelope.ReadDeadLetter(new Message
        {
            MessageAttributes = new Dictionary<string, MessageAttributeValue> { [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(shortened) },
        })!;

        await Assert.That(shortened.Length).IsLessThan(full.Length - 200);
        await Assert.That(info.Reason).IsEqualTo(new string('r', 64));
        await Assert.That(info.ErrorType).IsNull();
        await Assert.That(info.ErrorMessage).IsNull();
        await Assert.That(info.OriginalQueue).IsEqualTo("orders");
        await Assert.That(info.Attempt).IsEqualTo(4);
        await Assert.That(info.At).IsEqualTo(at);
    }

    [Test]
    public async Task Read_a_message_without_a_dead_letter_attribute_or_with_one_that_is_not_json_as_no_information()
    {
        await Assert.That(SqsEnvelope.ReadDeadLetter(new Message())).IsNull();
        await Assert.That(SqsEnvelope.ReadDeadLetter(new Message
        {
            MessageAttributes = new Dictionary<string, MessageAttributeValue> { [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute("{nope") },
        })).IsNull();
    }

    [Test]
    [Arguments("[]")]
    [Arguments("[1,2,3]")]
    [Arguments("5")]
    [Arguments("\"text\"")]
    [Arguments("true")]
    [Arguments("null")]
    public async Task Read_a_dead_letter_attribute_that_is_not_a_json_object_as_no_information_instead_of_throwing(string json)
    {
        var message = new Message
        {
            MessageAttributes = new Dictionary<string, MessageAttributeValue> { [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(json) },
        };

        await Assert.That(SqsEnvelope.ReadDeadLetter(message)).IsNull();
    }

    [Test]
    public async Task Skip_the_values_of_a_dead_letter_attribute_that_have_the_wrong_kind_and_keep_the_ones_that_do_not()
    {
        var message = new Message
        {
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(
                    """{"reason":7,"errorType":["x"],"errorMessage":{"a":1},"originalQueue":false,"attempt":"three","deadLetteredAt":12}"""),
            },
        };

        var info = SqsEnvelope.ReadDeadLetter(message)!;

        await Assert.That(info.Reason).IsEqualTo("Unknown");
        await Assert.That(info.ErrorType).IsNull();
        await Assert.That(info.ErrorMessage).IsNull();
        await Assert.That(info.OriginalQueue).IsNull();
        await Assert.That(info.Attempt).IsEqualTo(0);
        await Assert.That(info.At).IsNull();
    }

    [Test]
    public async Task Read_the_right_values_of_a_dead_letter_attribute_that_also_has_wrong_ones()
    {
        var message = new Message
        {
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                [SqsEnvelope.DeadLetterAttribute] = SqsEnvelope.StringAttribute(
                    """{"attempt":"three","reason":"Permanent: ValidationError","errorType":"ValidationError","originalQueue":"orders","attempt":4.5}"""),
            },
        };

        var info = SqsEnvelope.ReadDeadLetter(message)!;

        await Assert.That(info.Reason).IsEqualTo("Permanent: ValidationError");
        await Assert.That(info.ErrorType).IsEqualTo("ValidationError");
        await Assert.That(info.OriginalQueue).IsEqualTo("orders");
        await Assert.That(info.Attempt).IsEqualTo(0);
    }
}
