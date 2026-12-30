using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace DarkPeak.Functional.Json;

/// <summary>
/// Extension methods for registering <see cref="Error"/> types with <see cref="JsonSerializerOptions"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Option{T}"/>, <see cref="Result{T, TError}"/>, <see cref="Either{TLeft, TRight}"/>,
/// <see cref="Validation{T, TError}"/> and the error types in this package serialize without any registration.
/// Error types defined elsewhere must be registered with a stable discriminator before they can be written
/// as an <see cref="Error"/>, and before a reader can recognize them.
/// </para>
/// <para>
/// Registration wraps <see cref="JsonSerializerOptions.TypeInfoResolver"/>, so call these methods after
/// configuring the resolver (for example after adding a source-generated <c>JsonSerializerContext</c>).
/// </para>
/// </remarks>
public static class JsonSerializerOptionsExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TError"/> as a JSON subtype of <see cref="Error"/> with the given discriminator.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The type is registered on <see cref="Error"/> and on every non-sealed type between <see cref="Error"/>
    /// and <typeparamref name="TError"/> (including <typeparamref name="TError"/> itself when it is not sealed),
    /// so <c>Result&lt;T, MyDomainError&gt;</c> works as well as <c>Result&lt;T, Error&gt;</c>. Do not also declare
    /// the same subtype with <c>[JsonDerivedType]</c>, which would register it twice.
    /// </para>
    /// <para>
    /// The discriminator is written to the wire and outlives the code that wrote it: choose a stable name and
    /// do not change it. Duplicate discriminators are reported by System.Text.Json when the options are first used.
    /// </para>
    /// <para>
    /// With a source-generated context, the context must include <c>[JsonSerializable(typeof(TError))]</c>.
    /// </para>
    /// </remarks>
    /// <typeparam name="TError">The concrete error type to register.</typeparam>
    /// <param name="options">The options to configure.</param>
    /// <param name="typeDiscriminator">The value written to the <c>$type</c> property for this error type.</param>
    /// <returns>The same options instance, for chaining.</returns>
    /// <exception cref="ArgumentException"><typeparamref name="TError"/> is abstract, or the discriminator is empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// The options are read-only, or no <see cref="JsonSerializerOptions.TypeInfoResolver"/> is configured while
    /// reflection-based serialization is disabled.
    /// </exception>
    /// <example>
    /// <code>
    /// var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    ///     .AddErrorType&lt;PaymentDeclinedError&gt;("paymentDeclined");
    /// </code>
    /// </example>
    public static JsonSerializerOptions AddErrorType<TError>(this JsonSerializerOptions options, string typeDiscriminator)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(typeDiscriminator);

        var errorType = typeof(TError);
        if (errorType.IsAbstract)
            throw new ArgumentException(
                $"'{errorType.Name}' is abstract. Register its concrete subtypes instead.", nameof(TError));

        options.TypeInfoResolver = GetResolver(options)
            .WithAddedModifier(typeInfo => AddDerivedType(typeInfo, errorType, typeDiscriminator));

        return options;
    }

    private static void AddDerivedType(JsonTypeInfo typeInfo, Type errorType, string typeDiscriminator)
    {
        var type = typeInfo.Type;
        if (type.IsSealed ||
            typeInfo.Kind != JsonTypeInfoKind.Object ||
            !typeof(Error).IsAssignableFrom(type) ||
            !type.IsAssignableFrom(errorType))
        {
            return;
        }

        if (typeInfo.PolymorphismOptions is null)
        {
            var polymorphism = new JsonPolymorphismOptions();
            typeInfo.PolymorphismOptions = polymorphism;
            typeInfo.TypeClassifier = (ref Utf8JsonReader reader) => TypeDiscriminator.FindOrThrow(
                ref reader, type, polymorphism.TypeDiscriminatorPropertyName, polymorphism.DerivedTypes);
        }

        typeInfo.PolymorphismOptions.DerivedTypes.Add(new JsonDerivedType(errorType, typeDiscriminator));
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The reflection-based resolver is only created when the application enables reflection-based serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "The reflection-based resolver is only created when the application enables reflection-based serialization.")]
    private static IJsonTypeInfoResolver GetResolver(JsonSerializerOptions options) =>
        options.TypeInfoResolver
        ?? (JsonSerializer.IsReflectionEnabledByDefault
            ? new DefaultJsonTypeInfoResolver()
            : throw new InvalidOperationException(
                "Reflection-based serialization is disabled. Set JsonSerializerOptions.TypeInfoResolver, for example to a source-generated JsonSerializerContext, before registering error types."));
}
