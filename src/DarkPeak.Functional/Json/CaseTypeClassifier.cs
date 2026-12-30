using System.Text.Json;
using System.Text.Json.Serialization;

namespace DarkPeak.Functional.Json;

/// <summary>
/// Selects the case record of <see cref="Result{T, TError}"/>, <see cref="Either{TLeft, TRight}"/> and
/// <see cref="Validation{T, TError}"/> from the <c>$type</c> discriminator when reading JSON.
/// </summary>
/// <remarks>
/// <para>
/// This classifier is applied through <see cref="JsonPolymorphicAttribute.TypeClassifier"/> on the
/// library's types; you do not need to register it.
/// </para>
/// <para>
/// A payload without a discriminator, with an unrecognized discriminator, or that is not a JSON object
/// is reported as a <see cref="JsonException"/>, so callers can handle every malformed payload the same way.
/// </para>
/// </remarks>
public sealed class CaseTypeClassifier : JsonTypeClassifierFactory
{
    /// <inheritdoc />
    public override bool CanClassify(JsonTypeClassifierContext context) =>
        context.Kind == JsonTypeClassifierKind.PolymorphicType;

    /// <inheritdoc />
    public override JsonTypeClassifier CreateJsonClassifier(
        JsonTypeClassifierContext context, JsonSerializerOptions options)
    {
        var declaringType = context.DeclaringType;
        var propertyName = context.TypeDiscriminatorPropertyName ?? TypeDiscriminator.DefaultPropertyName;
        var derivedTypes = context.DerivedTypes.ToArray();

        return (ref Utf8JsonReader reader) =>
            TypeDiscriminator.FindOrThrow(ref reader, declaringType, propertyName, derivedTypes);
    }
}
