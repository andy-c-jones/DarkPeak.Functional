using System.Text.Json;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.EntityFramework;

/// <summary>
/// Extension methods for registering the Entity Framework Core error types with <see cref="JsonSerializerOptions"/>.
/// </summary>
public static class EntityFrameworkJsonSerializerOptionsExtensions
{
    /// <summary>
    /// Registers <see cref="EntityFrameworkError"/> (discriminator <c>entityFramework</c>),
    /// <see cref="ConcurrencyError"/> (<c>concurrency</c>) and <see cref="SaveChangesError"/> (<c>saveChanges</c>)
    /// as JSON subtypes of <see cref="Error"/> and of <see cref="EntityFrameworkError"/>, so results carrying them
    /// can be serialized and read back as their own types.
    /// </summary>
    /// <param name="options">The options to configure.</param>
    /// <returns>The same options instance, for chaining.</returns>
    /// <example>
    /// <code>
    /// var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddEntityFrameworkErrorTypes();
    /// </code>
    /// </example>
    public static JsonSerializerOptions AddEntityFrameworkErrorTypes(this JsonSerializerOptions options) =>
        options
            .AddErrorType<EntityFrameworkError>("entityFramework")
            .AddErrorType<ConcurrencyError>("concurrency")
            .AddErrorType<SaveChangesError>("saveChanges");
}
