using System.Text.Json;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.Dapper;

/// <summary>
/// Extension methods for registering the Dapper error types with <see cref="JsonSerializerOptions"/>.
/// </summary>
public static class DapperJsonSerializerOptionsExtensions
{
    /// <summary>
    /// Registers <see cref="DatabaseError"/> (discriminator <c>database</c>) as a JSON subtype of
    /// <see cref="Error"/>, so results carrying it can be serialized and read back as their own type.
    /// </summary>
    /// <param name="options">The options to configure.</param>
    /// <returns>The same options instance, for chaining.</returns>
    /// <example>
    /// <code>
    /// var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddDapperErrorTypes();
    /// </code>
    /// </example>
    public static JsonSerializerOptions AddDapperErrorTypes(this JsonSerializerOptions options) =>
        options.AddErrorType<DatabaseError>("database");
}
