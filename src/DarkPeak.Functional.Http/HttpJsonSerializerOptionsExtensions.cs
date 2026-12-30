using System.Text.Json;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.Http;

/// <summary>
/// Extension methods for registering the HTTP error types with <see cref="JsonSerializerOptions"/>.
/// </summary>
public static class HttpJsonSerializerOptionsExtensions
{
    /// <summary>
    /// Registers <see cref="HttpError"/> (discriminator <c>http</c>) and <see cref="HttpRequestError"/>
    /// (discriminator <c>httpRequest</c>) as JSON subtypes of <see cref="Error"/>, so results carrying them
    /// can be serialized and read back as their own types.
    /// </summary>
    /// <param name="options">The options to configure.</param>
    /// <returns>The same options instance, for chaining.</returns>
    /// <example>
    /// <code>
    /// var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddHttpErrorTypes();
    /// var json = JsonSerializer.Serialize(result, options);
    /// </code>
    /// </example>
    public static JsonSerializerOptions AddHttpErrorTypes(this JsonSerializerOptions options) =>
        options
            .AddErrorType<HttpError>("http")
            .AddErrorType<HttpRequestError>("httpRequest");
}
