using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace DarkPeak.Functional.Http;

/// <summary>
/// Provides extension methods for <see cref="HttpClient"/> that wrap HTTP operations
/// in <see cref="Result{T, TError}"/>, enabling railway-oriented programming for HTTP communication.
/// </summary>
/// <remarks>
/// <para>
/// These extensions eliminate the need for try/catch blocks around HTTP calls by capturing
/// both HTTP error responses and transport-level exceptions as typed <see cref="Error"/> values.
/// </para>
/// <para>
/// <strong>HTTP status code mapping:</strong> Non-success responses are mapped to the most
/// specific <see cref="Error"/> subtype based on the status code:
/// </para>
/// <list type="table">
///   <listheader>
///     <term>Status Code</term>
///     <description>Error Type</description>
///   </listheader>
///   <item><term>400 Bad Request</term><description><see cref="BadRequestError"/></description></item>
///   <item><term>401 Unauthorized</term><description><see cref="UnauthorizedError"/></description></item>
///   <item><term>403 Forbidden</term><description><see cref="ForbiddenError"/></description></item>
///   <item><term>404 Not Found</term><description><see cref="NotFoundError"/></description></item>
///   <item><term>409 Conflict</term><description><see cref="ConflictError"/></description></item>
///   <item><term>422 Unprocessable Entity</term><description><see cref="ValidationError"/></description></item>
///   <item><term>5xx Server Error</term><description><see cref="ExternalServiceError"/></description></item>
///   <item><term>Other</term><description><see cref="HttpError"/></description></item>
/// </list>
/// <para>
/// <strong>Error messages:</strong> <see cref="Error.Message"/> is the response body. When the body is empty,
/// whitespace or unreadable it is the reason phrase, then the standard text for the status code (for example
/// <c>Not Found</c>), so no mapped error has a blank message. <see cref="Error.Code"/> is the numeric status code.
/// <see cref="HttpError.ResponseBody"/>, <see cref="HttpError.ReasonPhrase"/> and
/// <see cref="ExternalServiceError.InnerMessage"/> keep the raw values from the response.
/// </para>
/// <para>
/// <strong>Transport errors:</strong> Network failures, DNS errors, and timeouts are captured
/// as <see cref="HttpRequestError"/> with the original exception details preserved.
/// </para>
/// <para>
/// <strong>JSON:</strong> When no <see cref="JsonSerializerOptions"/> are passed, request bodies are written and
/// response bodies are read with <see cref="JsonSerializerOptions.Web"/>, the defaults of
/// <c>ReadFromJsonAsync</c> and <c>JsonContent</c>: camelCase property names and case-insensitive reads.
/// Pass options to override them for both directions.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Simple GET request
/// var result = await httpClient.GetResultAsync&lt;Order&gt;("/api/orders/123");
/// var message = result.Match(
///     success: order => $"Order {order.Id} totals {order.Total:C}",
///     failure: error => $"Failed: {error.Message}"
/// );
///
/// // POST with chaining
/// var created = await httpClient
///     .PostResultAsync&lt;Order&gt;("/api/orders", newOrder)
///     .Map(order => order.Id);
///
/// // Custom request with SendResultAsync
/// var request = new HttpRequestMessage(HttpMethod.Patch, "/api/orders/123");
/// request.Content = JsonContent.Create(patch);
/// var patched = await httpClient.SendResultAsync&lt;Order&gt;(request);
/// </code>
/// </example>
public static class HttpClientExtensions
{
    /// <summary>
    /// Sends a GET request to the specified URI and deserializes the JSON response body
    /// as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetResultAsync&lt;WeatherForecast&gt;("/api/weather");
    /// result.Match(
    ///     success: forecast => Console.WriteLine($"Temperature: {forecast.TemperatureC}C"),
    ///     failure: error => Console.WriteLine($"Error: {error.Message}")
    /// );
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> GetResultAsync<T>(
        this HttpClient client,
        string requestUri,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.GetAsync(requestUri, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a GET request to the specified URI with custom request configuration and deserializes
    /// the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetResultAsync&lt;Order&gt;("/api/orders/123", request =>
    /// {
    ///     request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    ///     request.Headers.Add("X-Correlation-Id", correlationId);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> GetResultAsync<T>(
        this HttpClient client,
        string requestUri,
        Action<HttpRequestMessage> configure,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a POST request with a JSON-serialized body to the specified URI and deserializes
    /// the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="content">The object to serialize as JSON for the request body.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for serialization and deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var newOrder = new CreateOrderRequest { ProductId = "ABC", Quantity = 2 };
    /// var result = await httpClient.PostResultAsync&lt;Order&gt;("/api/orders", newOrder);
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> PostResultAsync<T>(
        this HttpClient client,
        string requestUri,
        object content,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.PostAsJsonAsync(requestUri, content, WithDefaults(options), cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a POST request with a JSON-serialized body and custom request configuration to the specified URI
    /// and deserializes the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="content">The object to serialize as JSON for the request body.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for serialization and deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.PostResultAsync&lt;Order&gt;("/api/orders", newOrder, request =>
    /// {
    ///     request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> PostResultAsync<T>(
        this HttpClient client,
        string requestUri,
        object content,
        Action<HttpRequestMessage> configure,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = JsonContent.Create(content, options: WithDefaults(options))
            };
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a PUT request with a JSON-serialized body to the specified URI and deserializes
    /// the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="content">The object to serialize as JSON for the request body.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for serialization and deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var updated = new UpdateOrderRequest { Quantity = 5 };
    /// var result = await httpClient.PutResultAsync&lt;Order&gt;("/api/orders/123", updated);
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> PutResultAsync<T>(
        this HttpClient client,
        string requestUri,
        object content,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.PutAsJsonAsync(requestUri, content, WithDefaults(options), cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a PUT request with a JSON-serialized body and custom request configuration to the specified URI
    /// and deserializes the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="content">The object to serialize as JSON for the request body.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for serialization and deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.PutResultAsync&lt;Order&gt;("/api/orders/123", updated, request =>
    /// {
    ///     request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> PutResultAsync<T>(
        this HttpClient client,
        string requestUri,
        object content,
        Action<HttpRequestMessage> configure,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, requestUri)
            {
                Content = JsonContent.Create(content, options: WithDefaults(options))
            };
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a PATCH request with a JSON-serialized body to the specified URI and deserializes
    /// the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="content">The object to serialize as JSON for the request body.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for serialization and deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var patch = new { Status = "Shipped" };
    /// var result = await httpClient.PatchResultAsync&lt;Order&gt;("/api/orders/123", patch);
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> PatchResultAsync<T>(
        this HttpClient client,
        string requestUri,
        object content,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var jsonContent = JsonContent.Create(content, options: WithDefaults(options));
            var response = await client.PatchAsync(requestUri, jsonContent, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a PATCH request with a JSON-serialized body and custom request configuration to the specified URI
    /// and deserializes the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="content">The object to serialize as JSON for the request body.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for serialization and deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.PatchResultAsync&lt;Order&gt;("/api/orders/123", patch, request =>
    /// {
    ///     request.Headers.Add("If-Match", etag);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> PatchResultAsync<T>(
        this HttpClient client,
        string requestUri,
        object content,
        Action<HttpRequestMessage> configure,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, requestUri)
            {
                Content = JsonContent.Create(content, options: WithDefaults(options))
            };
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a DELETE request to the specified URI, returning a <see cref="Result{T, TError}"/>
    /// that indicates success or failure without a response body.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing <see cref="Unit"/> on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.DeleteResultAsync("/api/orders/123");
    /// result.Match(
    ///     success: _ => Console.WriteLine("Deleted successfully"),
    ///     failure: error => Console.WriteLine($"Delete failed: {error.Message}")
    /// );
    /// </code>
    /// </example>
    public static async Task<Result<Unit, Error>> DeleteResultAsync(
        this HttpClient client,
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.DeleteAsync(requestUri, cancellationToken);
            return await HandleResponseNoBody(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a DELETE request with custom request configuration to the specified URI, returning a
    /// <see cref="Result{T, TError}"/> that indicates success or failure without a response body.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing <see cref="Unit"/> on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.DeleteResultAsync("/api/orders/123", request =>
    /// {
    ///     request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<Unit, Error>> DeleteResultAsync(
        this HttpClient client,
        string requestUri,
        Action<HttpRequestMessage> configure,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, requestUri);
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponseNoBody(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a DELETE request to the specified URI and deserializes the JSON response body
    /// as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.DeleteResultAsync&lt;DeletionConfirmation&gt;("/api/orders/123");
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> DeleteResultAsync<T>(
        this HttpClient client,
        string requestUri,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.DeleteAsync(requestUri, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a DELETE request with custom request configuration to the specified URI and deserializes
    /// the JSON response body as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.DeleteResultAsync&lt;DeletionConfirmation&gt;("/api/orders/123", request =>
    /// {
    ///     request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> DeleteResultAsync<T>(
        this HttpClient client,
        string requestUri,
        Action<HttpRequestMessage> configure,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, requestUri);
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends an arbitrary <see cref="HttpRequestMessage"/> and deserializes the JSON response body
    /// as the specified type, returning the result wrapped in a <see cref="Result{T, TError}"/>.
    /// Use this for custom HTTP methods, headers, or request configurations not covered by the
    /// convenience methods.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body to.</typeparam>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="request">The <see cref="HttpRequestMessage"/> to send.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> for deserialization. Defaults to <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing either the deserialized response body on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var request = new HttpRequestMessage(HttpMethod.Options, "/api/orders");
    /// request.Headers.Add("X-Custom-Header", "value");
    /// var result = await httpClient.SendResultAsync&lt;OptionsResponse&gt;(request);
    /// </code>
    /// </example>
    public static async Task<Result<T, Error>> SendResultAsync<T>(
        this HttpClient client,
        HttpRequestMessage request,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponse<T>(response, options, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends an arbitrary <see cref="HttpRequestMessage"/> without expecting a response body,
    /// returning a <see cref="Result{T, TError}"/> that indicates success or failure.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="request">The <see cref="HttpRequestMessage"/> to send.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing <see cref="Unit"/> on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var request = new HttpRequestMessage(HttpMethod.Head, "/api/health");
    /// var result = await httpClient.SendResultAsync(request);
    /// </code>
    /// </example>
    public static async Task<Result<Unit, Error>> SendResultAsync(
        this HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleResponseNoBody(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a GET request to the specified URI and returns the response body as a string,
    /// wrapped in a <see cref="Result{T, TError}"/>.
    /// Use this for non-JSON responses such as plain text, XML, or HTML.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the response body as a string on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetStringResultAsync("/api/health");
    /// result.Match(
    ///     success: body => Console.WriteLine(body),
    ///     failure: error => Console.WriteLine($"Error: {error.Message}")
    /// );
    /// </code>
    /// </example>
    public static async Task<Result<string, Error>> GetStringResultAsync(
        this HttpClient client,
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.GetAsync(requestUri, cancellationToken);
            return await HandleStringResponse(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a GET request with custom request configuration to the specified URI and returns the
    /// response body as a string, wrapped in a <see cref="Result{T, TError}"/>.
    /// Use this for non-JSON responses such as plain text, XML, or HTML that require custom headers.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the response body as a string on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetStringResultAsync("/api/health", request =>
    /// {
    ///     request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<string, Error>> GetStringResultAsync(
        this HttpClient client,
        string requestUri,
        Action<HttpRequestMessage> configure,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);
            return await HandleStringResponse(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a GET request to the specified URI and returns the response body as a <see cref="Stream"/>,
    /// wrapped in a <see cref="Result{T, TError}"/>.
    /// Use this for large responses or binary data where streaming is preferred over buffering.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the response body as a <see cref="Stream"/> on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <remarks>
    /// The caller is responsible for disposing the returned <see cref="Stream"/>.
    /// </remarks>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetStreamResultAsync("/api/reports/export");
    /// await result.MatchAsync(
    ///     success: async stream => { await stream.CopyToAsync(fileStream); },
    ///     failure: error => { Console.WriteLine($"Error: {error.Message}"); return Task.CompletedTask; }
    /// );
    /// </code>
    /// </example>
    public static async Task<Result<Stream, Error>> GetStreamResultAsync(
        this HttpClient client,
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                return Result.Success<Stream, Error>(stream);
            }

            return await CreateResponseError<Stream>(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a GET request with custom request configuration to the specified URI and returns the
    /// response body as a <see cref="Stream"/>, wrapped in a <see cref="Result{T, TError}"/>.
    /// Use this for large responses or binary data that require custom headers.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the response body as a <see cref="Stream"/> on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <remarks>
    /// The caller is responsible for disposing the returned <see cref="Stream"/>.
    /// </remarks>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetStreamResultAsync("/api/reports/export", request =>
    /// {
    ///     request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<Stream, Error>> GetStreamResultAsync(
        this HttpClient client,
        string requestUri,
        Action<HttpRequestMessage> configure,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            configure(request);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                return Result.Success<Stream, Error>(stream);
            }

            return await CreateResponseError<Stream>(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a GET request to the specified URI and returns the response body as a byte array,
    /// wrapped in a <see cref="Result{T, TError}"/>.
    /// Use this for binary data such as images, files, or other non-text content.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the response body as a byte array on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetBytesResultAsync("/api/images/logo.png");
    /// result.Match(
    ///     success: bytes => File.WriteAllBytes("logo.png", bytes),
    ///     failure: error => Console.WriteLine($"Error: {error.Message}")
    /// );
    /// </code>
    /// </example>
    public static async Task<Result<byte[], Error>> GetBytesResultAsync(
        this HttpClient client,
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.GetAsync(requestUri, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                return Result.Success<byte[], Error>(bytes);
            }

            return await CreateResponseError<byte[]>(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Sends a GET request with custom request configuration to the specified URI and returns the
    /// response body as a byte array, wrapped in a <see cref="Result{T, TError}"/>.
    /// Use this for binary data such as images or files that require custom headers.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> to send the request with.</param>
    /// <param name="requestUri">The URI the request is sent to.</param>
    /// <param name="configure">An action to configure the <see cref="HttpRequestMessage"/> before sending, such as adding headers or authentication.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="Result{T, TError}"/> containing the response body as a byte array on success,
    /// or a typed <see cref="Error"/> describing what went wrong.
    /// </returns>
    /// <example>
    /// <code>
    /// var result = await httpClient.GetBytesResultAsync("/api/images/logo.png", request =>
    /// {
    ///     request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    /// });
    /// </code>
    /// </example>
    public static async Task<Result<byte[], Error>> GetBytesResultAsync(
        this HttpClient client,
        string requestUri,
        Action<HttpRequestMessage> configure,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            configure(request);
            var response = await client.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                return Result.Success<byte[], Error>(bytes);
            }

            return await CreateResponseError<byte[]>(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return CreateRequestError(ex);
        }
    }

    /// <summary>
    /// Processes an <see cref="HttpResponseMessage"/> and reads the body as a string on success,
    /// or maps the status code to a typed error on failure.
    /// </summary>
    private static async Task<Result<string, Error>> HandleStringResponse(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return Result.Success<string, Error>(body);
        }

        return await CreateResponseError<string>(response, cancellationToken);
    }

    // The same web defaults as ReadFromJsonAsync and JsonContent: camelCase names, case-insensitive reads.
    private static JsonSerializerOptions WithDefaults(JsonSerializerOptions? options) => options ?? JsonSerializerOptions.Web;

    /// <summary>
    /// Processes an <see cref="HttpResponseMessage"/> and deserializes the body on success,
    /// or maps the status code to a typed error on failure.
    /// </summary>
    private static async Task<Result<T, Error>> HandleResponse<T>(
        HttpResponseMessage response,
        JsonSerializerOptions? options,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            var value = await response.Content.ReadFromJsonAsync<T>(WithDefaults(options), cancellationToken);
            return value is not null
                ? Result.Success<T, Error>(value)
                : Result.Failure<T, Error>(new HttpError
                {
                    Message = "Response body deserialized to null.",
                    StatusCode = response.StatusCode,
                    ReasonPhrase = response.ReasonPhrase
                });
        }

        return await CreateResponseError<T>(response, cancellationToken);
    }

    /// <summary>
    /// Processes an <see cref="HttpResponseMessage"/> for operations that do not return a body.
    /// Maps success to <see cref="Unit"/> or the status code to a typed error on failure.
    /// </summary>
    private static async Task<Result<Unit, Error>> HandleResponseNoBody(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return Result.Success<Unit, Error>(Unit.Value);
        }

        return await CreateResponseError<Unit>(response, cancellationToken);
    }

    /// <summary>
    /// Maps an HTTP error response to the most specific <see cref="Error"/> subtype
    /// based on the status code.
    /// </summary>
    private static async Task<Result<T, Error>> CreateResponseError<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var body = await ReadResponseBody(response, cancellationToken);
        var statusCode = response.StatusCode;
        var message = DescribeFailure(statusCode, response.ReasonPhrase, body);
        var code = ((int)statusCode).ToString(CultureInfo.InvariantCulture);

        Error error = statusCode switch
        {
            HttpStatusCode.BadRequest => new BadRequestError { Message = message, Code = code },
            HttpStatusCode.Unauthorized => new UnauthorizedError { Message = message, Code = code },
            HttpStatusCode.Forbidden => new ForbiddenError { Message = message, Code = code },
            HttpStatusCode.NotFound => new NotFoundError { Message = message, Code = code },
            HttpStatusCode.Conflict => new ConflictError { Message = message, Code = code },
            HttpStatusCode.UnprocessableEntity => new ValidationError { Message = message, Code = code },
            _ when (int)statusCode >= 500 => new ExternalServiceError
            {
                Message = message,
                Code = code,
                InnerMessage = body
            },
            _ => new HttpError
            {
                Message = message,
                StatusCode = statusCode,
                ReasonPhrase = response.ReasonPhrase,
                ResponseBody = body,
                Code = code
            }
        };

        return Result.Failure<T, Error>(error);
    }

    /// <summary>
    /// Chooses the message of an error response: the body, else the reason phrase, else the standard text for the
    /// status code, else the status code itself, so that a response with a blank body and reason still explains itself.
    /// </summary>
    private static string DescribeFailure(HttpStatusCode statusCode, string? reasonPhrase, string? body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            return body;
        }

        if (!string.IsNullOrWhiteSpace(reasonPhrase))
        {
            return reasonPhrase;
        }

        // A response whose reason phrase was never set reports the standard text for its status code.
        using var standard = new HttpResponseMessage(statusCode);
        return string.IsNullOrWhiteSpace(standard.ReasonPhrase)
            ? $"HTTP {(int)statusCode} with no response body or reason phrase."
            : standard.ReasonPhrase;
    }

    /// <summary>
    /// Creates an <see cref="HttpRequestError"/> from a transport-level exception.
    /// </summary>
    private static Error CreateRequestError(Exception ex) =>
        ex is FunctionalHttpPolicyException policyException
            ? policyException.Error
            : new HttpRequestError
            {
                Message = ex.Message,
                ExceptionType = ex.GetType().FullName
            };

    /// <summary>
    /// Safely reads the response body as a string, returning null if reading fails.
    /// </summary>
    private static async Task<string?> ReadResponseBody(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch
        {
            return null;
        }
    }
}
