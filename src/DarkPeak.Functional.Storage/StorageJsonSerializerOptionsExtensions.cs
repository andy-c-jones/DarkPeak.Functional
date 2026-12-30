using System.Text.Json;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// Extension methods for registering the storage error types with <see cref="JsonSerializerOptions"/>.
/// </summary>
public static class StorageJsonSerializerOptionsExtensions
{
    /// <summary>
    /// Registers <see cref="StorageError"/> (discriminator <c>storage</c>) as a JSON subtype of <see cref="Error"/>,
    /// so results carrying it can be serialized and read back as their own type.
    /// </summary>
    /// <param name="options">The options to configure.</param>
    /// <returns>The same options instance, for chaining.</returns>
    /// <example>
    /// <code>
    /// var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddStorageErrorTypes();
    /// </code>
    /// </example>
    public static JsonSerializerOptions AddStorageErrorTypes(this JsonSerializerOptions options) =>
        options.AddErrorType<StorageError>("storage");
}
