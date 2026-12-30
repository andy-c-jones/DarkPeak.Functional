using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace DarkPeak.Functional.Json;

/// <summary>
/// Converts <see cref="Option{T}"/> to and from JSON using the same tagged shape as the other functional types:
/// <c>{"$type":"some","value":...}</c> for <see cref="Some{T}"/> and <c>{"$type":"none"}</c> for <see cref="None{T}"/>.
/// </summary>
/// <remarks>
/// <para>
/// This converter is applied through <see cref="JsonConverterAttribute"/> on <see cref="Option{T}"/>, so no
/// registration is needed. A converter is required because <see cref="Option{T}"/> implements
/// <see cref="IEnumerable{T}"/>, which System.Text.Json would otherwise write as a JSON array.
/// </para>
/// <para>
/// The <c>value</c> property name follows <see cref="JsonSerializerOptions.PropertyNamingPolicy"/> and
/// <see cref="JsonSerializerOptions.PropertyNameCaseInsensitive"/>; the discriminator values do not.
/// The <c>$type</c> property must come first unless <see cref="JsonSerializerOptions.AllowOutOfOrderMetadataProperties"/> is enabled.
/// <c>Some(null)</c> is written as <c>{"$type":"some","value":null}</c> so it reads back as <c>Some(null)</c>.
/// </para>
/// <para>
/// To write options as a bare value or <c>null</c> instead, use <see cref="CompactOptionJsonConverter{T}"/>.
/// </para>
/// <para>
/// The value is read and written through <c>options.GetTypeInfo(typeof(T))</c>. Because a converter handles
/// <see cref="Option{T}"/>, the System.Text.Json source generator does not generate metadata for <typeparamref name="T"/>
/// on its own; with a source-generated <see cref="JsonSerializerContext"/>, list <typeparamref name="T"/> in the
/// context as well (for example <c>[JsonSerializable(typeof(Order))]</c> for <c>Option&lt;Order&gt;</c>).
/// </para>
/// </remarks>
/// <typeparam name="T">The type of the optional value.</typeparam>
public sealed class OptionJsonConverter<T> : JsonConverter<Option<T>>
{
    private const string DiscriminatorPropertyName = TypeDiscriminator.DefaultPropertyName;
    private const string SomeDiscriminator = "some";
    private const string NoneDiscriminator = "none";

    /// <inheritdoc />
    public override Option<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        TypeDiscriminator.ThrowIfNotObject(ref reader, typeof(Option<T>));

        var valuePropertyName = ValuePropertyName(options);
        var comparison = options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? discriminator = null;
        var hasDiscriminator = false;
        var hasValue = false;
        T? value = default;

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var propertyName = reader.GetString()!;
            reader.Read();

            if (propertyName == DiscriminatorPropertyName)
            {
                ThrowIfDuplicate(hasDiscriminator, propertyName, options);
                if (reader.TokenType != JsonTokenType.String)
                    throw new JsonException($"The '{DiscriminatorPropertyName}' discriminator of '{TypeDiscriminator.FormatName(typeof(Option<T>))}' must be a string.");

                discriminator = reader.GetString();
                hasDiscriminator = true;
            }
            else if (!hasDiscriminator && !options.AllowOutOfOrderMetadataProperties)
            {
                throw new JsonException(
                    $"The JSON object for '{TypeDiscriminator.FormatName(typeof(Option<T>))}' must specify a '{DiscriminatorPropertyName}' discriminator as its first property.");
            }
            else if (string.Equals(propertyName, valuePropertyName, comparison))
            {
                ThrowIfDuplicate(hasValue, propertyName, options);
                value = JsonSerializer.Deserialize(ref reader, ValueTypeInfo(options));
                hasValue = true;
            }
            else if (options.UnmappedMemberHandling == JsonUnmappedMemberHandling.Disallow)
            {
                throw new JsonException(
                    $"The JSON property '{propertyName}' could not be mapped to '{TypeDiscriminator.FormatName(typeof(Option<T>))}'.");
            }
            else if (!reader.TrySkip())
            {
                throw new JsonException("The JSON payload is incomplete.");
            }
        }

        var typeName = TypeDiscriminator.FormatName(typeof(Option<T>));
        return discriminator switch
        {
            SomeDiscriminator when hasValue => new Some<T>(value!),
            SomeDiscriminator => throw new JsonException(
                $"The JSON object for '{typeName}' with discriminator '{SomeDiscriminator}' must specify '{valuePropertyName}'."),
            NoneDiscriminator when hasValue => throw new JsonException(
                $"The JSON object for '{typeName}' with discriminator '{NoneDiscriminator}' must not specify '{valuePropertyName}'."),
            NoneDiscriminator => new None<T>(),
            null => throw new JsonException(
                $"The JSON object for '{typeName}' must specify a '{DiscriminatorPropertyName}' discriminator. Expected one of '{SomeDiscriminator}', '{NoneDiscriminator}'."),
            _ => throw new JsonException(
                $"The '{DiscriminatorPropertyName}' discriminator '{discriminator}' is not recognized for '{typeName}'. Expected one of '{SomeDiscriminator}', '{NoneDiscriminator}'."),
        };
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Option<T> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        switch (value)
        {
            case Some<T>(var some):
                writer.WriteString(DiscriminatorPropertyName, SomeDiscriminator);
                writer.WritePropertyName(ValuePropertyName(options));
                JsonSerializer.Serialize(writer, some, ValueTypeInfo(options));
                break;
            case None<T>:
                writer.WriteString(DiscriminatorPropertyName, NoneDiscriminator);
                break;
            case null:
                throw new ArgumentNullException(nameof(value));
        }

        writer.WriteEndObject();
    }

    private static string ValuePropertyName(JsonSerializerOptions options) =>
        options.PropertyNamingPolicy?.ConvertName(nameof(Some<>.Value)) ?? nameof(Some<>.Value);

    private static JsonTypeInfo<T> ValueTypeInfo(JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    private static void ThrowIfDuplicate(bool seen, string propertyName, JsonSerializerOptions options)
    {
        if (seen && !options.AllowDuplicateProperties)
            throw new JsonException($"Duplicate JSON property '{propertyName}' for '{TypeDiscriminator.FormatName(typeof(Option<T>))}'.");
    }
}

/// <summary>
/// Converts <see cref="Some{T}"/> using the tagged shape of <see cref="OptionJsonConverter{T}"/>, so a
/// <see cref="Some{T}"/> serialized through its own type or as <see cref="object"/> keeps its discriminator.
/// </summary>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class SomeJsonConverter<T> : JsonConverter<Some<T>>
{
    private static readonly OptionJsonConverter<T> Inner = new();

    /// <inheritdoc />
    public override Some<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Inner.Read(ref reader, typeof(Option<T>), options) as Some<T>
        ?? throw new JsonException($"Expected a 'some' value for '{TypeDiscriminator.FormatName(typeof(Some<T>))}'.");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Some<T> value, JsonSerializerOptions options) =>
        Inner.Write(writer, value, options);
}

/// <summary>
/// Converts <see cref="None{T}"/> using the tagged shape of <see cref="OptionJsonConverter{T}"/>, so a
/// <see cref="None{T}"/> serialized through its own type or as <see cref="object"/> keeps its discriminator.
/// </summary>
/// <typeparam name="T">The type parameter.</typeparam>
public sealed class NoneJsonConverter<T> : JsonConverter<None<T>>
{
    private static readonly OptionJsonConverter<T> Inner = new();

    /// <inheritdoc />
    public override None<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Inner.Read(ref reader, typeof(Option<T>), options) as None<T>
        ?? throw new JsonException($"Expected a 'none' value for '{TypeDiscriminator.FormatName(typeof(None<T>))}'.");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, None<T> value, JsonSerializerOptions options) =>
        Inner.Write(writer, value, options);
}
