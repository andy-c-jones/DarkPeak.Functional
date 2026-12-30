using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace DarkPeak.Functional.Json;

/// <summary>
/// Reads the type discriminator of a polymorphic JSON object without consuming it.
/// </summary>
internal static class TypeDiscriminator
{
    /// <summary>
    /// The System.Text.Json default name of the discriminator property.
    /// </summary>
    public const string DefaultPropertyName = "$type";

    /// <summary>
    /// Scans the root-level properties of the object at the reader's position for the discriminator
    /// and returns the derived type registered for it. The reader is a copy, so the caller's reader is not advanced.
    /// </summary>
    /// <returns>The registered derived type, or <c>null</c> when the discriminator is missing or not registered.</returns>
    public static Type? Find(
        Utf8JsonReader reader,
        string propertyName,
        IEnumerable<JsonDerivedType> derivedTypes,
        out string? discriminator)
    {
        discriminator = null;

        if (reader.TokenType != JsonTokenType.StartObject)
            return null;

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isDiscriminator = reader.ValueTextEquals(propertyName);
            if (!reader.Read())
                return null;

            if (isDiscriminator)
            {
                if (reader.TokenType != JsonTokenType.String)
                {
                    discriminator = reader.HasValueSequence
                        ? Encoding.UTF8.GetString(reader.ValueSequence)
                        : Encoding.UTF8.GetString(reader.ValueSpan);
                    return null;
                }

                discriminator = reader.GetString();
                foreach (var derivedType in derivedTypes)
                {
                    if (derivedType.TypeDiscriminator is string value && value == discriminator)
                        return derivedType.DerivedType;
                }

                return null;
            }

            if (!reader.TrySkip())
                return null;
        }

        return null;
    }

    /// <summary>
    /// Returns the derived type registered for the discriminator, or throws a <see cref="JsonException"/>
    /// describing a missing or unrecognized discriminator.
    /// </summary>
    public static Type FindOrThrow(
        ref Utf8JsonReader reader,
        Type declaringType,
        string propertyName,
        IEnumerable<JsonDerivedType> derivedTypes)
    {
        ThrowIfNotObject(ref reader, declaringType);

        var derived = Find(reader, propertyName, derivedTypes, out var discriminator);
        if (derived is not null)
            return derived;

        var expected = string.Join(", ", derivedTypes
            .Select(d => d.TypeDiscriminator)
            .OfType<string>()
            .Select(d => $"'{d}'"));

        throw new JsonException(discriminator is null
            ? $"The JSON object for '{FormatName(declaringType)}' must specify a '{propertyName}' discriminator. Expected one of {expected}."
            : $"The '{propertyName}' discriminator '{discriminator}' is not recognized for '{FormatName(declaringType)}'. Expected one of {expected}.");
    }

    public static void ThrowIfNotObject(ref Utf8JsonReader reader, Type declaringType)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException(
                $"Expected a JSON object for '{FormatName(declaringType)}' but found {reader.TokenType}.");
    }

    public static string FormatName(Type type)
    {
        if (!type.IsGenericType)
            return type.Name;

        var name = type.Name[..type.Name.IndexOf('`')];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FormatName))}>";
    }
}
