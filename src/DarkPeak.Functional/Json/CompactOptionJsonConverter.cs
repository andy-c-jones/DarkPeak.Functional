using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace DarkPeak.Functional.Json;

/// <summary>
/// Converts <see cref="Option{T}"/> to and from a compact JSON form: <see cref="Some{T}"/> is written as its
/// bare value and <see cref="None{T}"/> as <c>null</c>. Opt in per property or for a whole options instance.
/// </summary>
/// <remarks>
/// <para>
/// The compact form is lossy: <c>Some(null)</c> is written as <c>null</c> and reads back as
/// <see cref="None{T}"/>. Use it for API contracts where clients expect a plain nullable field, and keep the
/// default tagged form from <see cref="OptionJsonConverter{T}"/> when values must round-trip exactly.
/// </para>
/// <para>
/// A JSON <c>null</c> reads as <see cref="None{T}"/>. A property missing from the JSON is not read at all, so
/// initialize optional properties to <see cref="Option.None{T}"/> if they can be omitted.
/// </para>
/// <para>
/// With a source-generated <see cref="JsonSerializerContext"/>, list <typeparamref name="T"/> in the context; the
/// generator does not produce its metadata for values held in an option.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed record UserDto(
///     string Name,
///     [property: JsonConverter(typeof(CompactOptionJsonConverter&lt;string&gt;))] Option&lt;string&gt; MiddleName);
///
/// // {"name":"Ada","middleName":null}
/// </code>
/// </example>
/// <typeparam name="T">The type of the optional value.</typeparam>
public sealed class CompactOptionJsonConverter<T> : JsonConverter<Option<T>>
{
    /// <inheritdoc />
    public override bool HandleNull => true;

    /// <inheritdoc />
    public override Option<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null
            ? new None<T>()
            : new Some<T>(JsonSerializer.Deserialize(ref reader, ValueTypeInfo(options))!);

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Option<T> value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case Some<T>(var some):
                JsonSerializer.Serialize(writer, some, ValueTypeInfo(options));
                break;
            case None<T>:
            case null:
                writer.WriteNullValue();
                break;
        }
    }

    private static JsonTypeInfo<T> ValueTypeInfo(JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
}

/// <summary>
/// Applies <see cref="CompactOptionJsonConverter{T}"/> to every <see cref="Option{T}"/>, <see cref="Some{T}"/>
/// and <see cref="None{T}"/> handled by an options instance.
/// </summary>
/// <remarks>
/// This factory creates converters with <see cref="Type.MakeGenericType"/>, so it is not supported with native
/// AOT. In AOT applications apply <see cref="CompactOptionJsonConverter{T}"/> to individual properties instead.
/// </remarks>
/// <example>
/// <code>
/// var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
/// {
///     Converters = { new CompactOptionJsonConverterFactory() }
/// };
/// </code>
/// </example>
public sealed class CompactOptionJsonConverterFactory : JsonConverterFactory
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CompactOptionJsonConverterFactory"/> class.
    /// </summary>
    [RequiresDynamicCode("Creates generic converters at runtime. Use CompactOptionJsonConverter<T> on individual properties for native AOT.")]
    public CompactOptionJsonConverterFactory()
    {
    }

    /// <inheritdoc />
    public override bool CanConvert(Type typeToConvert)
    {
        if (!typeToConvert.IsGenericType)
            return false;

        var definition = typeToConvert.GetGenericTypeDefinition();
        return definition == typeof(Option<>) || definition == typeof(Some<>) || definition == typeof(None<>);
    }

    /// <inheritdoc />
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The constructor is annotated with RequiresDynamicCode.")]
    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var valueType = typeToConvert.GetGenericArguments()[0];
        var converterType = typeToConvert.GetGenericTypeDefinition() == typeof(Option<>)
            ? typeof(CompactOptionJsonConverter<>).MakeGenericType(valueType)
            : typeof(CompactOptionCaseJsonConverter<,>).MakeGenericType(typeToConvert, valueType);

        return (JsonConverter)Activator.CreateInstance(converterType)!;
    }
}

/// <summary>
/// Adapts <see cref="CompactOptionJsonConverter{T}"/> to <see cref="Some{T}"/> or <see cref="None{T}"/>.
/// </summary>
internal sealed class CompactOptionCaseJsonConverter<TCase, T> : JsonConverter<TCase> where TCase : Option<T>
{
    private static readonly CompactOptionJsonConverter<T> Inner = new();

    public override bool HandleNull => true;

    public override TCase Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Inner.Read(ref reader, typeof(Option<T>), options) as TCase
        ?? throw new JsonException($"The JSON value cannot be read as '{TypeDiscriminator.FormatName(typeof(TCase))}'.");

    public override void Write(Utf8JsonWriter writer, TCase value, JsonSerializerOptions options) =>
        Inner.Write(writer, value, options);
}
