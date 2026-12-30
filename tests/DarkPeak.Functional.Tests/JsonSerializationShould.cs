using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DarkPeak.Functional.Tests;

/// <summary>
/// Tests for the JSON wire format of Option, Result, Either and Validation.
/// </summary>
public class JsonSerializationShould
{
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    private static T RoundTrip<T>(T value, JsonSerializerOptions? options = null) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, options ?? Web), options ?? Web)!;

    [Test]
    public async Task Write_option_as_tagged_object()
    {
        await Assert.That(JsonSerializer.Serialize(Option.Some(42), Web)).IsEqualTo("""{"$type":"some","value":42}""");
        await Assert.That(JsonSerializer.Serialize(Option.None<int>(), Web)).IsEqualTo("""{"$type":"none"}""");
    }

    [Test]
    public async Task Write_result_as_tagged_object_with_tagged_error()
    {
        var success = Result.Success<int, Error>(42);
        var failure = Result.Failure<int, Error>(new NotFoundError { Message = "User not found", ResourceId = "42" });

        await Assert.That(JsonSerializer.Serialize(success, Web)).IsEqualTo("""{"$type":"success","value":42}""");
        await Assert.That(JsonSerializer.Serialize(failure, Web)).IsEqualTo(
            """{"$type":"failure","error":{"$type":"notFound","resourceType":null,"resourceId":"42","message":"User not found","code":null,"metadata":null}}""");
    }

    [Test]
    public async Task Write_either_as_tagged_object()
    {
        await Assert.That(JsonSerializer.Serialize(Either.Left<string, int>("x"), Web)).IsEqualTo("""{"$type":"left","value":"x"}""");
        await Assert.That(JsonSerializer.Serialize(Either.Right<string, int>(1), Web)).IsEqualTo("""{"$type":"right","value":1}""");
    }

    [Test]
    public async Task Write_validation_as_tagged_object()
    {
        var invalid = Validation.Invalid<int, Error>(new BadRequestError { Message = "bad", Parameter = "age" });

        await Assert.That(JsonSerializer.Serialize(Validation.Valid<int, Error>(1), Web)).IsEqualTo("""{"$type":"valid","value":1}""");
        await Assert.That(JsonSerializer.Serialize(invalid, Web)).IsEqualTo(
            """{"$type":"invalid","errors":[{"$type":"badRequest","parameter":"age","message":"bad","code":null,"metadata":null}]}""");
    }

    [Test]
    public async Task Apply_the_naming_policy_to_properties_but_not_to_discriminators()
    {
        var json = JsonSerializer.Serialize(Result.Success<int, Error>(42));

        await Assert.That(json).IsEqualTo("""{"$type":"success","Value":42}""");
        await Assert.That(JsonSerializer.Serialize(Option.Some(42))).IsEqualTo("""{"$type":"some","Value":42}""");
    }

    [Test]
    public async Task Write_the_discriminator_when_a_case_is_serialized_as_object_or_some()
    {
        await Assert.That(JsonSerializer.Serialize<object>(Result.Success<int, Error>(1), Web)).IsEqualTo("""{"$type":"success","value":1}""");
        await Assert.That(JsonSerializer.Serialize<object>(Option.Some(1), Web)).IsEqualTo("""{"$type":"some","value":1}""");
        await Assert.That(JsonSerializer.Serialize(new Some<int>(1), Web)).IsEqualTo("""{"$type":"some","value":1}""");
        await Assert.That(JsonSerializer.Serialize(new None<int>(), Web)).IsEqualTo("""{"$type":"none"}""");
    }

    [Test]
    public async Task Round_trip_options()
    {
        await Assert.That(RoundTrip(Option.Some("hello"))).IsEqualTo(Option.Some("hello"));
        await Assert.That(RoundTrip(Option.None<string>())).IsEqualTo(Option.None<string>());
        await Assert.That(RoundTrip(Option.Some<string?>(null))).IsEqualTo(Option.Some<string?>(null));
        await Assert.That(RoundTrip(Option.Some(Option.None<int>()))).IsEqualTo(Option.Some(Option.None<int>()));
        await Assert.That(RoundTrip(new Some<int>(5))).IsEqualTo(new Some<int>(5));
    }

    [Test]
    public async Task Round_trip_results()
    {
        var success = Result.Success<Option<int>, Error>(Option.Some(3));
        var failure = Result.Failure<Option<int>, Error>(new ConflictError { Message = "taken", Code = "DUP", ConflictingResource = "user/1" });

        await Assert.That(RoundTrip(success)).IsEqualTo(success);
        await Assert.That(RoundTrip(failure)).IsEqualTo(failure);
    }

    [Test]
    public async Task Round_trip_eithers()
    {
        var left = Either.Left<string, Result<int, Error>>("left");
        var right = Either.Right<string, Result<int, Error>>(Result.Success<int, Error>(7));

        await Assert.That(RoundTrip(left)).IsEqualTo(left);
        await Assert.That(RoundTrip(right)).IsEqualTo(right);
    }

    [Test]
    public async Task Round_trip_validations()
    {
        var valid = Validation.Valid<int, Error>(1);
        IReadOnlyList<Error> errors =
        [
            new BadRequestError { Message = "bad", Parameter = "age" },
            new ForbiddenError { Message = "no", Resource = "admin" },
        ];

        var invalid = RoundTrip(Validation.Invalid<int, Error>(errors));

        await Assert.That(RoundTrip(valid)).IsEqualTo(valid);
        await Assert.That(invalid).IsTypeOf<Invalid<int, Error>>();
        await Assert.That(((Invalid<int, Error>)invalid).Errors).IsEquivalentTo(errors);
    }

    [Test]
    public async Task Round_trip_through_a_property_of_another_type()
    {
        var order = new Order(Option.Some("gift"), Result.Failure<decimal, Error>(new TimeoutError { Message = "slow", Timeout = TimeSpan.FromSeconds(5) }));

        await Assert.That(RoundTrip(order)).IsEqualTo(order);
    }

    [Test]
    public async Task Keep_null_values_when_nulls_are_ignored()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        await Assert.That(JsonSerializer.Serialize(Result.Success<string?, Error>(null), options)).IsEqualTo("""{"$type":"success","value":null}""");
        await Assert.That(RoundTrip(Result.Success<string?, Error>(null), options)).IsEqualTo(Result.Success<string?, Error>(null));
        await Assert.That(RoundTrip(Option.Some<string?>(null), options)).IsEqualTo(Option.Some<string?>(null));
    }

    [Test]
    public async Task Round_trip_with_strict_options()
    {
        var failure = Result.Failure<int, Error>(new NotFoundError { Message = "nf" });

        await Assert.That(RoundTrip(failure, JsonSerializerOptions.Strict)).IsEqualTo(failure);
        await Assert.That(RoundTrip(Option.Some(1), JsonSerializerOptions.Strict)).IsEqualTo(Option.Some(1));
    }

    [Test]
    public async Task Read_from_a_stream_in_small_chunks()
    {
        var value = Either.Right<int, Result<Option<string>, Error>>(
            Result.Failure<Option<string>, Error>(new ExternalServiceError { Message = "a message long enough to span many buffers", ServiceName = "payments" }));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Web)));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultBufferSize = 1 };

        var read = await JsonSerializer.DeserializeAsync<Either<int, Result<Option<string>, Error>>>(stream, options);

        await Assert.That(read).IsEqualTo(value);
    }

    [Test]
    [MethodDataSource(nameof(CoreErrors))]
    public async Task Round_trip_core_errors_with_their_discriminator(Error error, string discriminator)
    {
        var json = JsonSerializer.Serialize(error, Web);

        await Assert.That(json).StartsWith($$"""{"$type":"{{discriminator}}",""");
        await Assert.That(JsonSerializer.Deserialize<Error>(json, Web)).IsEqualTo(error);
    }

    public static IEnumerable<Func<(Error, string)>> CoreErrors()
    {
        yield return () => (new ValidationError { Message = "m" }, "validation");
        yield return () => (new NotFoundError { Message = "m", ResourceType = "User", ResourceId = "1" }, "notFound");
        yield return () => (new UnauthorizedError { Message = "m", Reason = "expired" }, "unauthorized");
        yield return () => (new ForbiddenError { Message = "m", Resource = "r" }, "forbidden");
        yield return () => (new ConflictError { Message = "m", ConflictingResource = "c" }, "conflict");
        yield return () => (new ExternalServiceError { Message = "m", ServiceName = "s", InnerMessage = "i" }, "externalService");
        yield return () => (new BadRequestError { Message = "m", Parameter = "p" }, "badRequest");
        yield return () => (new InternalError { Message = "m", ExceptionType = "System.Exception" }, "internal");
        yield return () => (new TimeoutError { Message = "m", Timeout = TimeSpan.FromSeconds(1), Elapsed = TimeSpan.FromSeconds(2) }, "timeout");
        yield return () => (new BulkheadRejectedError { Message = "m", MaxConcurrency = 2, MaxQueueSize = 3 }, "bulkheadRejected");
        yield return () => (new RateLimitError { Message = "m", Code = "RATE_LIMITED", RetryAfter = TimeSpan.FromSeconds(2) }, "rateLimit");
        yield return () => (new RateLimitError { Message = "m", Code = "RATE_LIMIT_QUEUE_TIMEOUT" }, "rateLimit");
        yield return () => (new CircuitBreakerOpenError { Message = "m", Code = "OPEN", RetryAfter = TimeSpan.FromSeconds(30) }, "circuitBreakerOpen");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Round_trip_a_rate_limited_result(bool withHint)
    {
        var result = Result.Failure<int, Error>(new RateLimitError
        {
            Message = "limited",
            RetryAfter = withHint ? TimeSpan.FromMilliseconds(1200) : null
        });
        var json = JsonSerializer.Serialize(result, Web);
        await Assert.That(JsonSerializer.Deserialize<Result<int, Error>>(json, Web)).IsEqualTo(result);
    }

    [Test]
    [Arguments("""{"value":1}""", "must specify a '$type' discriminator")]
    [Arguments("""{"$type":"wat","value":1}""", "discriminator 'wat' is not recognized")]
    [Arguments("""{"$type":"Success","value":1}""", "discriminator 'Success' is not recognized")]
    [Arguments("""{"$type":1,"value":1}""", "discriminator '1' is not recognized")]
    [Arguments("""{"$type":"success"}""", "missing required properties")]
    [Arguments("""{"$type":"failure"}""", "missing required properties")]
    [Arguments("""{"$type":"failure","error":null}""", "non-null error")]
    [Arguments("""[1]""", "could not be converted")]
    public async Task Reject_a_malformed_result(string json, string message)
    {
        await Assert.That(() => JsonSerializer.Deserialize<Result<int, Error>>(json, Web))
            .Throws<JsonException>()
            .WithMessageContaining(message);
    }

    [Test]
    [Arguments("""{"$type":"invalid","errors":null}""")]
    [Arguments("""{"$type":"invalid","errors":[null]}""")]
    [Arguments("""{"$type":"invalid"}""")]
    [Arguments("""{"value":1}""")]
    public async Task Reject_a_malformed_validation(string json)
    {
        await Assert.That(() => JsonSerializer.Deserialize<Validation<int, Error>>(json, Web)).Throws<JsonException>();
    }

    [Test]
    [Arguments("""{"$type":"left"}""")]
    [Arguments("""{"$type":"middle","value":1}""")]
    public async Task Reject_a_malformed_either(string json)
    {
        await Assert.That(() => JsonSerializer.Deserialize<Either<int, int>>(json, Web)).Throws<JsonException>();
    }

    [Test]
    [Arguments("""{"value":1}""", "must specify a '$type' discriminator")]
    [Arguments("""{"$type":"maybe"}""", "discriminator 'maybe' is not recognized")]
    [Arguments("""{"$type":1}""", "must be a string")]
    [Arguments("""{"$type":"some"}""", "must specify 'value'")]
    [Arguments("""{"$type":"none","value":1}""", "must not specify 'value'")]
    [Arguments("""42""", "Expected a JSON object")]
    public async Task Reject_a_malformed_option(string json, string message)
    {
        await Assert.That(() => JsonSerializer.Deserialize<Option<int>>(json, Web))
            .Throws<JsonException>()
            .WithMessageContaining(message);
    }

    [Test]
    public async Task Reject_a_some_payload_read_as_none()
    {
        await Assert.That(() => JsonSerializer.Deserialize<None<int>>("""{"$type":"some","value":1}""", Web)).Throws<JsonException>();
    }

    [Test]
    public async Task Honour_option_reader_settings()
    {
        var strict = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
        };

        await Assert.That(JsonSerializer.Deserialize<Option<int>>("""{"$type":"some","Value":1,"extra":true}""", Web)).IsEqualTo(Option.Some(1));
        await Assert.That(() => JsonSerializer.Deserialize<Option<int>>("""{"$type":"some","value":1,"extra":true}""", strict)).Throws<JsonException>();
        await Assert.That(() => JsonSerializer.Deserialize<Option<int>>("""{"$type":"some","value":1,"value":2}""", strict)).Throws<JsonException>();
    }

    [Test]
    public async Task Require_the_discriminator_first_unless_out_of_order_metadata_is_allowed()
    {
        const string json = """{"value":1,"$type":"success"}""";
        var outOfOrder = new JsonSerializerOptions(JsonSerializerDefaults.Web) { AllowOutOfOrderMetadataProperties = true };

        await Assert.That(() => JsonSerializer.Deserialize<Result<int, Error>>(json, Web)).Throws<JsonException>();
        await Assert.That(JsonSerializer.Deserialize<Result<int, Error>>(json, outOfOrder)).IsEqualTo(Result.Success<int, Error>(1));
    }

    [Test]
    public async Task Require_the_option_discriminator_first_unless_out_of_order_metadata_is_allowed()
    {
        const string some = """{"value":1,"$type":"some"}""";
        const string none = """{"extra":true,"$type":"none"}""";
        var outOfOrder = new JsonSerializerOptions(JsonSerializerDefaults.Web) { AllowOutOfOrderMetadataProperties = true };

        await Assert.That(() => JsonSerializer.Deserialize<Option<int>>(some, Web)).Throws<JsonException>();
        await Assert.That(() => JsonSerializer.Deserialize<Option<int>>(none, Web)).Throws<JsonException>();
        await Assert.That(JsonSerializer.Deserialize<Option<int>>(some, outOfOrder)).IsEqualTo(Option.Some(1));
        await Assert.That(JsonSerializer.Deserialize<Option<int>>(none, outOfOrder)).IsEqualTo(Option.None<int>());
    }

    private sealed record Order(Option<string> Note, Result<decimal, Error> Total);
}
