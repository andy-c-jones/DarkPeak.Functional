using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.Tests;

/// <summary>
/// Tests that the functional types serialize through a source-generated <see cref="JsonSerializerContext"/>.
/// </summary>
public class SourceGeneratedJsonShould
{
    private static JsonTypeInfo<T> TypeInfo<T>(IJsonTypeInfoResolver resolver, JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)resolver.GetTypeInfo(typeof(T), options)!;

    [Test]
    public async Task Round_trip_through_a_source_generated_context()
    {
        var context = FunctionalJsonContext.Default;
        var result = Result.Failure<Option<int>, Error>(new NotFoundError { Message = "nf", ResourceId = "1" });
        var either = Either.Right<string, int>(5);
        var validation = Validation.Valid<int, Error>(3);

        var json = JsonSerializer.Serialize(result, context.ResultOptionInt32Error);

        await Assert.That(json).IsEqualTo(
            """{"$type":"failure","error":{"$type":"notFound","resourceType":null,"resourceId":"1","message":"nf","code":null,"metadata":null}}""");
        await Assert.That(JsonSerializer.Deserialize(json, context.ResultOptionInt32Error)).IsEqualTo(result);
        await Assert.That(JsonSerializer.Deserialize(JsonSerializer.Serialize(either, context.EitherStringInt32), context.EitherStringInt32)).IsEqualTo(either);
        await Assert.That(JsonSerializer.Deserialize(JsonSerializer.Serialize(validation, context.ValidationInt32Error), context.ValidationInt32Error)).IsEqualTo(validation);
        await Assert.That(JsonSerializer.Serialize(Result.Success<Option<int>, Error>(Option.Some(1)), context.ResultOptionInt32Error))
            .IsEqualTo("""{"$type":"success","value":{"$type":"some","value":1}}""");
    }

    [Test]
    public async Task Round_trip_an_option_of_a_record_listed_in_the_context()
    {
        var context = FunctionalJsonContext.Default;
        var result = Result.Success<Option<GeneratedOrder>, Error>(Option.Some(new GeneratedOrder("o-1", 3)));

        var json = JsonSerializer.Serialize(result, context.ResultOptionGeneratedOrderError);

        await Assert.That(json).IsEqualTo(
            """{"$type":"success","value":{"$type":"some","value":{"id":"o-1","quantity":3}}}""");
        await Assert.That(JsonSerializer.Deserialize(json, context.ResultOptionGeneratedOrderError)).IsEqualTo(result);
    }

    [Test]
    public async Task Read_unknown_errors_through_a_source_generated_context()
    {
        var context = FunctionalJsonContext.Default;

        var result = JsonSerializer.Deserialize("""{"$type":"failure","error":{"$type":"new","message":"m"}}""", context.ResultOptionInt32Error);

        await Assert.That(result).IsEqualTo(Result.Failure<Option<int>, Error>(new UnrecognizedError { Message = "m" }));
    }

    [Test]
    public async Task Round_trip_the_additional_properties_of_an_unknown_error_through_a_source_generated_context()
    {
        var context = FunctionalJsonContext.Default;
        const string json = """{"$type":"failure","error":{"$type":"new","amount":5,"tags":["a"],"message":"m"}}""";

        var result = JsonSerializer.Deserialize(json, context.ResultOptionInt32Error);
        var error = (UnrecognizedError)((Failure<Option<int>, Error>)result!).Error;

        await Assert.That(error.AdditionalProperties!["amount"].GetInt32()).IsEqualTo(5);
        await Assert.That(() => ((IDictionary<string, JsonElement>)error.AdditionalProperties).Clear()).Throws<NotSupportedException>();
        await Assert.That(JsonSerializer.Serialize(result, context.ResultOptionInt32Error)).IsEqualTo(
            """{"$type":"failure","error":{"$type":"unrecognized","message":"m","code":null,"metadata":null,"amount":5,"tags":["a"]}}""");
    }

    [Test]
    public async Task Register_error_types_on_a_source_generated_context()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = FunctionalJsonContext.Default }
            .AddErrorType<GeneratedPaymentDeclinedError>("paymentDeclined");
        var typeInfo = TypeInfo<Result<Option<int>, Error>>(options.TypeInfoResolver!, options);
        var result = Result.Failure<Option<int>, Error>(new GeneratedPaymentDeclinedError { Message = "m", Amount = 2 });

        var json = JsonSerializer.Serialize(result, typeInfo);

        await Assert.That(json).Contains("\"error\":{\"$type\":\"paymentDeclined\",\"amount\":2,");
        await Assert.That(JsonSerializer.Deserialize(json, typeInfo)).IsEqualTo(result);
    }
}

internal sealed record GeneratedPaymentDeclinedError : Error
{
    public decimal Amount { get; init; }
}

internal sealed record GeneratedOrder(string Id, int Quantity);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Result<Option<int>, Error>))]
[JsonSerializable(typeof(Result<Option<GeneratedOrder>, Error>))]
[JsonSerializable(typeof(GeneratedOrder))]
[JsonSerializable(typeof(Either<string, int>))]
[JsonSerializable(typeof(Validation<int, Error>))]
[JsonSerializable(typeof(GeneratedPaymentDeclinedError))]
internal partial class FunctionalJsonContext : JsonSerializerContext;
