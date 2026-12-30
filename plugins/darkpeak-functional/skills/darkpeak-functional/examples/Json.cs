using System.Text.Json;
using System.Text.Json.Serialization;
using DarkPeak.Functional;
using DarkPeak.Functional.Dapper;
using DarkPeak.Functional.EntityFramework;
using DarkPeak.Functional.Http;
using DarkPeak.Functional.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Examples.JsonSerialization;

public sealed record Order(string Id, decimal Total);

public sealed record PaymentDeclinedError : Error
{
    public decimal Amount { get; init; }
}

public sealed record UserDto(
    string Name,
    [property: JsonConverter(typeof(CompactOptionJsonConverter<string>))] Option<string> MiddleName);

public static class JsonSetup
{
    // Build options once and reuse them. Every error type that is written needs a discriminator that is chosen once and kept when the type is renamed.
    public static JsonSerializerOptions Options { get; } =
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
            .AddErrorType<PaymentDeclinedError>("paymentDeclined")
            .AddHttpErrorTypes()
            .AddDapperErrorTypes()
            .AddEntityFrameworkErrorTypes();

    public static IServiceCollection AddJson(IServiceCollection services) =>
        services.ConfigureHttpJsonOptions(options => options.SerializerOptions
            .AddErrorType<PaymentDeclinedError>("paymentDeclined")
            .AddHttpErrorTypes());

    // Some(x) is written as x and None as null. The default tagged form round-trips exactly; this one is lossy.
    public static JsonSerializerOptions PlainOptionOptions { get; } =
        new(JsonSerializerDefaults.Web) { Converters = { new CompactOptionJsonConverterFactory() } };
}

public static class Payloads
{
    public static string Write(Result<Order, Error> result) =>
        JsonSerializer.Serialize(result, JsonSetup.Options);

    // An unknown or missing $type reads as UnrecognizedError, so the failure survives a version skew.
    public static string Describe(string json) =>
        JsonSerializer.Deserialize<Result<Order, Error>>(json, JsonSetup.Options) switch
        {
            Success<Order, Error>(var order) => $"Order {order.Id}",
            Failure<Order, Error>(UnrecognizedError error) => $"Unknown failure {error.Code}: {error.Message}",
            Failure<Order, Error>(var error) => error.Message,
            null => "Empty payload",
        };
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Result<Option<Order>, Error>))]
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(PaymentDeclinedError))]
internal partial class AppJsonContext : JsonSerializerContext;

public static class SourceGenerated
{
    // The type held in an Option must be listed too, because the generator does not look inside Option<T>.
    public static JsonSerializerOptions Options { get; } =
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = AppJsonContext.Default }
            .AddErrorType<PaymentDeclinedError>("paymentDeclined");

    public static string Write(Result<Option<Order>, Error> result) =>
        JsonSerializer.Serialize(result, Options);
}
