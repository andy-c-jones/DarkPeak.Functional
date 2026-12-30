using System.Text.Json;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.Tests;

/// <summary>
/// Tests for JSON serialization of the open Error hierarchy.
/// </summary>
public class ErrorJsonSerializationShould
{
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    private static JsonSerializerOptions WithPaymentDeclined() =>
        new JsonSerializerOptions(JsonSerializerDefaults.Web).AddErrorType<PaymentDeclinedError>("paymentDeclined");

    [Test]
    public async Task Read_an_unknown_error_type_as_unrecognized_error()
    {
        const string json = """{"$type":"failure","error":{"$type":"paymentDeclined","amount":12.5,"message":"Card declined","code":"DECLINED","metadata":{"attempt":2}}}""";

        var result = JsonSerializer.Deserialize<Result<int, Error>>(json, Web);

        await Assert.That(result).IsTypeOf<Failure<int, Error>>();
        var error = ((Failure<int, Error>)result!).Error;
        await Assert.That(error).IsTypeOf<UnrecognizedError>();
        var unrecognized = (UnrecognizedError)error;
        await Assert.That(unrecognized.Message).IsEqualTo("Card declined");
        await Assert.That(unrecognized.Code).IsEqualTo("DECLINED");
        await Assert.That(unrecognized.Metadata!["attempt"]).IsTypeOf<JsonElement>();
        await Assert.That(unrecognized.AdditionalProperties!["amount"].GetDecimal()).IsEqualTo(12.5m);
        await Assert.That(unrecognized.AdditionalProperties.ContainsKey("$type")).IsFalse();
    }

    [Test]
    public async Task Round_trip_the_field_errors_and_metadata_of_a_validation_error()
    {
        Result<int, Error> original = new ValidationError
        {
            Message = "Invalid order",
            Errors = new Dictionary<string, string[]> { ["Quantity"] = ["must be positive", "must be whole"] },
            Metadata = new Dictionary<string, object> { ["orderId"] = "o-1" },
        };

        var json = JsonSerializer.Serialize(original, Web);
        var read = JsonSerializer.Deserialize<Result<int, Error>>(json, Web);

        await Assert.That(json).IsEqualTo(
            """{"$type":"failure","error":{"$type":"validation","errors":{"Quantity":["must be positive","must be whole"]},"message":"Invalid order","code":null,"metadata":{"orderId":"o-1"}}}""");
        var error = (ValidationError)((Failure<int, Error>)read!).Error;
        await Assert.That(error.Errors!["Quantity"]).IsEquivalentTo(["must be positive", "must be whole"]);
        await Assert.That(((JsonElement)error.Metadata!["orderId"]).GetString()).IsEqualTo("o-1");
    }

    [Test]
    public async Task Read_an_error_without_a_discriminator_as_unrecognized_error()
    {
        var error = JsonSerializer.Deserialize<Error>("""{"message":"from another system"}""", Web);

        await Assert.That(error).IsEqualTo(new UnrecognizedError { Message = "from another system" });
    }

    [Test]
    public async Task Round_trip_the_additional_properties_of_an_unknown_error_at_their_original_level()
    {
        const string payload = """{"$type":"paymentDeclined","amount":12.5,"card":{"last4":"4242","brands":["visa",null]},"retryable":false,"note":null,"message":"Card declined","code":"DECLINED","metadata":null}""";

        var error = (UnrecognizedError)JsonSerializer.Deserialize<Error>(payload, Web)!;
        var written = JsonSerializer.Serialize<Error>(error, Web);
        var reread = (UnrecognizedError)JsonSerializer.Deserialize<Error>(written, Web)!;

        await Assert.That(written).IsEqualTo(
            """{"$type":"unrecognized","message":"Card declined","code":"DECLINED","metadata":null,"amount":12.5,"card":{"last4":"4242","brands":["visa",null]},"retryable":false,"note":null}""");
        await Assert.That(reread.AdditionalProperties!.Keys).IsEquivalentTo(["amount", "card", "retryable", "note"]);
        foreach (var (name, value) in error.AdditionalProperties!)
            await Assert.That(JsonElement.DeepEquals(reread.AdditionalProperties[name], value)).IsTrue();
        await Assert.That(JsonSerializer.Serialize<Error>(reread, Web)).IsEqualTo(written);
    }

    [Test]
    public async Task Not_let_a_reader_change_the_additional_properties_it_deserialized()
    {
        var result = JsonSerializer.Deserialize<Result<int, Error>>(
            """{"$type":"failure","error":{"$type":"somethingNew","amount":5,"message":"m"}}""", Web);
        var error = (UnrecognizedError)((Failure<int, Error>)result!).Error;
        var properties = (IDictionary<string, JsonElement>)error.AdditionalProperties!;

        await Assert.That(() => properties["amount"] = default).Throws<NotSupportedException>();
        await Assert.That(() => properties.Remove("amount")).Throws<NotSupportedException>();
        await Assert.That(error.AdditionalProperties!["amount"].GetInt32()).IsEqualTo(5);
    }

    [Test]
    public async Task Not_expose_mutable_extension_data_through_collection_sync_roots()
    {
        var error = (UnrecognizedError)JsonSerializer.Deserialize<Error>(
            """{"$type":"new","message":"m","amount":5}""", Web)!;
        var properties = error.AdditionalProperties!;

        foreach (var view in new object[] { properties, properties.Keys, properties.Values })
        {
            try
            {
                if (view is System.Collections.ICollection { SyncRoot: IDictionary<string, JsonElement> alias })
                    alias.Clear();
            }
            catch (NotSupportedException)
            {
                // Immutable collections can reject SyncRoot itself or the write through it.
            }
        }

        await Assert.That(error.AdditionalProperties!["amount"].GetInt32()).IsEqualTo(5);
    }

    [Test]
    public async Task Write_additional_properties_assigned_in_code_at_the_top_level()
    {
        using var document = JsonDocument.Parse("""{"amount":5}""");
        Error error = new UnrecognizedError
        {
            Message = "m",
            AdditionalProperties = new Dictionary<string, JsonElement> { ["amount"] = document.RootElement.GetProperty("amount") },
        };

        await Assert.That(JsonSerializer.Serialize(error, Web))
            .IsEqualTo("""{"$type":"unrecognized","message":"m","code":null,"metadata":null,"amount":5}""");
    }

    [Test]
    public async Task Reject_an_error_without_a_message()
    {
        await Assert.That(() => JsonSerializer.Deserialize<Error>("""{"$type":"notFound"}""", Web)).Throws<JsonException>();
        await Assert.That(() => JsonSerializer.Deserialize<Error>("""{"$type":"somethingNew"}""", Web)).Throws<JsonException>();
    }

    [Test]
    public async Task Write_an_unrecognized_error_with_its_additional_properties()
    {
        var error = JsonSerializer.Deserialize<Error>("""{"$type":"paymentDeclined","amount":5,"message":"m"}""", Web);

        await Assert.That(JsonSerializer.Serialize(error, Web))
            .IsEqualTo("""{"$type":"unrecognized","message":"m","code":null,"metadata":null,"amount":5}""");
    }

    [Test]
    public async Task Reject_writing_an_unregistered_error_type()
    {
        var result = Result.Failure<int, Error>(new PaymentDeclinedError { Message = "m", Amount = 5 });

        await Assert.That(() => JsonSerializer.Serialize(result, Web)).Throws<NotSupportedException>();
    }

    [Test]
    public async Task Round_trip_a_registered_error_type()
    {
        var options = WithPaymentDeclined();
        var result = Result.Failure<int, Error>(new PaymentDeclinedError { Message = "Card declined", Amount = 5 });

        var json = JsonSerializer.Serialize(result, options);

        await Assert.That(json).IsEqualTo(
            """{"$type":"failure","error":{"$type":"paymentDeclined","amount":5,"message":"Card declined","code":null,"metadata":null}}""");
        await Assert.That(JsonSerializer.Deserialize<Result<int, Error>>(json, options)).IsEqualTo(result);
        await Assert.That(JsonSerializer.Deserialize<Error>("""{"$type":"notFound","message":"still known"}""", options))
            .IsTypeOf<NotFoundError>();
    }

    [Test]
    public async Task Register_error_types_on_their_own_base_types()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            .AddErrorType<OutOfStockError>("outOfStock")
            .AddErrorType<OrderClosedError>("orderClosed");
        var result = Result.Failure<int, OrderError>(new OutOfStockError { Message = "m", Sku = "ABC" });

        var json = JsonSerializer.Serialize(result, options);

        await Assert.That(json).Contains("\"error\":{\"$type\":\"outOfStock\",\"sku\":\"ABC\",");
        await Assert.That(JsonSerializer.Deserialize<Result<int, OrderError>>(json, options)).IsEqualTo(result);
        await Assert.That(JsonSerializer.Deserialize<Error>("""{"$type":"orderClosed","message":"m"}""", options))
            .IsTypeOf<OrderClosedError>();
        await Assert.That(() => JsonSerializer.Deserialize<OrderError>("""{"$type":"notFound","message":"m"}""", options))
            .Throws<JsonException>()
            .WithMessageContaining("discriminator 'notFound' is not recognized for 'OrderError'");
    }

    [Test]
    public async Task Reject_registering_an_abstract_error_type_or_an_empty_discriminator()
    {
        var options = new JsonSerializerOptions();

        await Assert.That(() => options.AddErrorType<OrderError>("order")).Throws<ArgumentException>();
        await Assert.That(() => options.AddErrorType<PaymentDeclinedError>(" ")).Throws<ArgumentException>();
    }

    [Test]
    public async Task Reject_registering_on_read_only_options()
    {
        await Assert.That(() => JsonSerializerOptions.Web.AddErrorType<PaymentDeclinedError>("paymentDeclined"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Reject_a_discriminator_that_is_already_registered()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddErrorType<PaymentDeclinedError>("notFound");

        await Assert.That(() => JsonSerializer.Serialize<Error>(new NotFoundError { Message = "m" }, options))
            .Throws<InvalidOperationException>();
    }

    private sealed record PaymentDeclinedError : Error
    {
        public decimal Amount { get; init; }
    }

    private abstract record OrderError : Error;

    private sealed record OutOfStockError : OrderError
    {
        public string? Sku { get; init; }
    }

    private sealed record OrderClosedError : OrderError;
}
