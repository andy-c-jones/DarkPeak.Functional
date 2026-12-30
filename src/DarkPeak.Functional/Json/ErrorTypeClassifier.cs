using System.Text.Json;
using System.Text.Json.Serialization;

namespace DarkPeak.Functional.Json;

/// <summary>
/// Selects the <see cref="Error"/> subtype from the <c>$type</c> discriminator when reading JSON, and reads
/// errors whose discriminator is missing or not registered as <see cref="UnrecognizedError"/>.
/// </summary>
/// <remarks>
/// <para>
/// This classifier is applied through <see cref="JsonPolymorphicAttribute.TypeClassifier"/> on
/// <see cref="Error"/>; you do not need to register it. It sees the error types added with
/// <see cref="JsonSerializerOptionsExtensions.AddErrorType{TError}"/>.
/// </para>
/// <para>
/// Falling back instead of failing lets a reader accept errors from a newer version of a service, or
/// payloads stored before an error type was removed. The failure is still a failure, and the message,
/// code, metadata and remaining properties are kept.
/// </para>
/// </remarks>
public sealed class ErrorTypeClassifier : JsonTypeClassifierFactory
{
    /// <inheritdoc />
    public override bool CanClassify(JsonTypeClassifierContext context) =>
        context.Kind == JsonTypeClassifierKind.PolymorphicType &&
        context.DeclaringType.IsAssignableFrom(typeof(UnrecognizedError));

    /// <inheritdoc />
    public override JsonTypeClassifier CreateJsonClassifier(
        JsonTypeClassifierContext context, JsonSerializerOptions options)
    {
        var declaringType = context.DeclaringType;
        var propertyName = context.TypeDiscriminatorPropertyName ?? TypeDiscriminator.DefaultPropertyName;
        var derivedTypes = context.DerivedTypes.ToArray();

        return (ref Utf8JsonReader reader) =>
        {
            TypeDiscriminator.ThrowIfNotObject(ref reader, declaringType);
            return TypeDiscriminator.Find(reader, propertyName, derivedTypes, out _) ?? typeof(UnrecognizedError);
        };
    }
}
