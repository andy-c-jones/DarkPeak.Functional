using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DarkPeak.Functional;
using DarkPeak.Functional.Http;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace DarkPeak.Functional.Http.Tests;

/// <summary>
/// Tests for <see cref="HttpClientExtensions"/> covering all HTTP methods,
/// status code mappings, transport errors, and edge cases.
/// </summary>
public class HttpClientExtensionsShould
{
    #region Test Helpers

    private record TestPayload(int Id, string Name);

    private static HttpClient CreateClient(HttpStatusCode statusCode, string? content = null,
        string contentType = "application/json")
    {
        var handler = new FakeHttpMessageHandler(statusCode, content, contentType);
        return new HttpClient(handler) { BaseAddress = new Uri("https://api.example.com") };
    }

    private static (HttpClient Client, FakeHttpMessageHandler Handler) CreateClientWithHandler(
        HttpStatusCode statusCode, string? content = null, string contentType = "application/json")
    {
        var handler = new FakeHttpMessageHandler(statusCode, content, contentType);
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.example.com") };
        return (client, handler);
    }

    private static HttpClient CreateThrowingClient(Exception exception)
    {
        var handler = new ThrowingHttpMessageHandler(exception);
        return new HttpClient(handler) { BaseAddress = new Uri("https://api.example.com") };
    }

    #endregion

    #region Blank Error Responses

    private static HttpClient CreateBlankClient(HttpStatusCode statusCode, string? body, string? reasonPhrase, bool setReason = true) =>
        new(new StubResponseHandler(() =>
        {
            var response = new HttpResponseMessage(statusCode);
            if (setReason)
            {
                response.ReasonPhrase = reasonPhrase;
            }

            if (body is not null)
            {
                response.Content = new StringContent(body);
            }

            return response;
        }))
        { BaseAddress = new Uri("https://api.example.com") };

    [Test]
    [Arguments(400, "Bad Request")]
    [Arguments(401, "Unauthorized")]
    [Arguments(403, "Forbidden")]
    [Arguments(404, "Not Found")]
    [Arguments(409, "Conflict")]
    [Arguments(422, "Unprocessable Entity")]
    [Arguments(410, "Gone")]
    [Arguments(429, "Too Many Requests")]
    [Arguments(500, "Internal Server Error")]
    [Arguments(503, "Service Unavailable")]
    public async Task Describe_every_mapped_status_when_body_and_reason_are_blank(int status, string expected)
    {
        foreach (var (body, reason) in new[] { ("", ""), (" \r\n\t", "  "), ((string?)null, "") })
        {
            using var client = CreateBlankClient((HttpStatusCode)status, body, reason);

            var result = await client.GetResultAsync<TestPayload>("/api/items/1");

            var error = result.Match(_ => null!, e => e);
            await Assert.That(error.Message).IsEqualTo(expected);
            await Assert.That(error.Code).IsEqualTo(status.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Test]
    public async Task Use_the_reason_phrase_when_the_body_is_blank()
    {
        using var client = CreateBlankClient(HttpStatusCode.NotFound, " ", "Order Missing");

        var result = await client.GetResultAsync<TestPayload>("/api/orders/7");

        await Assert.That(result is Failure<TestPayload, Error>(NotFoundError { Message: "Order Missing" })).IsTrue();
    }

    [Test]
    public async Task Keep_the_raw_body_and_reason_phrase_when_the_message_falls_back()
    {
        using var gone = CreateBlankClient(HttpStatusCode.Gone, " \n", "");
        using var unavailable = CreateBlankClient(HttpStatusCode.ServiceUnavailable, " \n", "");

        var goneError = (await gone.GetResultAsync<TestPayload>("/api/items/1")).Match(_ => null!, e => e);
        var unavailableError = (await unavailable.GetResultAsync<TestPayload>("/api/items/1")).Match(_ => null!, e => e);

        await Assert.That(goneError is HttpError { Message: "Gone", ResponseBody: " \n", ReasonPhrase: "" }).IsTrue();
        await Assert.That(unavailableError is ExternalServiceError { Message: "Service Unavailable", InnerMessage: " \n" }).IsTrue();
    }

    [Test]
    public async Task Describe_a_status_without_standard_text_by_its_code()
    {
        using var teapot = CreateBlankClient((HttpStatusCode)418, "", reasonPhrase: null, setReason: false);
        using var custom = CreateBlankClient((HttpStatusCode)599, "", "");

        var teapotError = (await teapot.GetResultAsync<TestPayload>("/brew")).Match(_ => null!, e => e);
        var customError = (await custom.GetResultAsync<TestPayload>("/brew")).Match(_ => null!, e => e);

        await Assert.That(teapotError is HttpError
        {
            Message: "HTTP 418 with no response body or reason phrase.",
            ReasonPhrase: null,
            ResponseBody: "",
        }).IsTrue();
        await Assert.That(customError is ExternalServiceError
        {
            Message: "HTTP 599 with no response body or reason phrase.",
            InnerMessage: "",
        }).IsTrue();
    }

    [Test]
    public async Task Describe_a_blank_404_from_every_entry_point()
    {
        using var client = CreateBlankClient(HttpStatusCode.NotFound, "", "");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/items/1");

        Error[] errors =
        [
            (await client.GetStringResultAsync("/api/items/1")).Match(_ => null!, e => e),
            (await client.GetBytesResultAsync("/api/items/1")).Match(_ => null!, e => e),
            (await client.GetStreamResultAsync("/api/items/1")).Match(_ => null!, e => e),
            (await client.DeleteResultAsync("/api/items/1")).Match(_ => null!, e => e),
            (await client.PostResultAsync<TestPayload>("/api/items", new TestPayload(1, "Widget"))).Match(_ => null!, e => e),
            (await client.SendResultAsync(request)).Match(_ => null!, e => e),
        ];

        foreach (var error in errors)
        {
            await Assert.That(error is NotFoundError { Message: "Not Found", Code: "404" }).IsTrue();
        }
    }

    #endregion

    #region GetResultAsync Tests

    [Test]
    public async Task Keep_remote_429_as_an_HttpError_with_the_response_body()
    {
        using var client = CreateClient(HttpStatusCode.TooManyRequests, "remote quota");
        var result = await client.GetResultAsync<TestPayload>("/api/items/1");
        await Assert.That(result is Failure<TestPayload, Error>(HttpError
        {
            StatusCode: HttpStatusCode.TooManyRequests, ResponseBody: "remote quota"
        })).IsTrue();
    }

    [Test]
    public async Task GetResultAsync_returns_success_on_200()
    {
        var json = """{"Id":1,"Name":"Widget"}""";
        using var client = CreateClient(HttpStatusCode.OK, json);

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Id).IsEqualTo(1);
        await Assert.That(value.Name).IsEqualTo("Widget");
    }

    [Test]
    public async Task GetResultAsync_returns_failure_on_null_deserialization()
    {
        using var client = CreateClient(HttpStatusCode.OK, "null");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpError>();
        await Assert.That(error.Message).Contains("null");
    }

    [Test]
    public async Task GetResultAsync_returns_NotFoundError_on_404()
    {
        using var client = CreateClient(HttpStatusCode.NotFound, "Resource not found");

        var result = await client.GetResultAsync<TestPayload>("/api/items/999");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<NotFoundError>();
        await Assert.That(error.Message).Contains("Resource not found");
    }

    [Test]
    public async Task GetResultAsync_returns_UnauthorizedError_on_401()
    {
        using var client = CreateClient(HttpStatusCode.Unauthorized, "Invalid token");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<UnauthorizedError>();
    }

    [Test]
    public async Task GetResultAsync_returns_ForbiddenError_on_403()
    {
        using var client = CreateClient(HttpStatusCode.Forbidden, "Access denied");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ForbiddenError>();
    }

    [Test]
    public async Task GetResultAsync_returns_BadRequestError_on_400()
    {
        using var client = CreateClient(HttpStatusCode.BadRequest, "Invalid parameters");

        var result = await client.GetResultAsync<TestPayload>("/api/items");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<BadRequestError>();
    }

    [Test]
    public async Task GetResultAsync_returns_ConflictError_on_409()
    {
        using var client = CreateClient(HttpStatusCode.Conflict, "Resource already exists");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ConflictError>();
    }

    [Test]
    public async Task GetResultAsync_returns_ValidationError_on_422()
    {
        using var client = CreateClient(HttpStatusCode.UnprocessableEntity, "Validation failed");

        var result = await client.GetResultAsync<TestPayload>("/api/items");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ValidationError>();
    }

    [Test]
    public async Task GetResultAsync_returns_ExternalServiceError_on_500()
    {
        using var client = CreateClient(HttpStatusCode.InternalServerError, "Server error");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ExternalServiceError>();
    }

    [Test]
    public async Task GetResultAsync_returns_ExternalServiceError_on_503()
    {
        using var client = CreateClient(HttpStatusCode.ServiceUnavailable, "Service unavailable");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ExternalServiceError>();
    }

    [Test]
    public async Task GetResultAsync_returns_HttpError_on_unmapped_status()
    {
        using var client = CreateClient(HttpStatusCode.Gone, "Resource gone");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpError>();
        var httpError = (HttpError)error;
        await Assert.That(httpError.StatusCode).IsEqualTo(HttpStatusCode.Gone);
        await Assert.That(httpError.ResponseBody).Contains("Resource gone");
    }

    [Test]
    public async Task GetResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Connection refused"));

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
        await Assert.That(error.Message).Contains("Connection refused");
    }

    [Test]
    public async Task GetResultAsync_returns_HttpRequestError_on_timeout()
    {
        using var client = CreateThrowingClient(new TaskCanceledException("Request timed out"));

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
        await Assert.That(error.Message).Contains("timed out");
    }

    [Test]
    public async Task GetResultAsync_uses_custom_json_options()
    {
        var json = """{"id":1,"name":"Widget"}""";
        using var client = CreateClient(HttpStatusCode.OK, json);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var result = await client.GetResultAsync<TestPayload>("/api/items/1", options);

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Name).IsEqualTo("Widget");
    }

    [Test]
    public async Task Read_camelCase_json_with_web_defaults_when_no_options_are_given()
    {
        using var client = CreateClient(HttpStatusCode.OK, """{"id":7,"name":"Widget"}""");

        var result = await client.GetResultAsync<TestPayload>("/api/items/7");

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(new TestPayload(7, "Widget"));
    }

    [Test]
    public async Task Write_camelCase_json_from_every_body_method_when_no_options_are_given()
    {
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, """{"id":1,"name":"Saved"}""");
        using var _ = client;
        var payload = new TestPayload(1, "New");
        var bodies = new List<string?>();

        await client.PostResultAsync<TestPayload>("/api/items", payload);
        bodies.Add(handler.LastRequestBody);
        await client.PutResultAsync<TestPayload>("/api/items/1", payload);
        bodies.Add(handler.LastRequestBody);
        await client.PatchResultAsync<TestPayload>("/api/items/1", payload);
        bodies.Add(handler.LastRequestBody);
        await client.PostResultAsync<TestPayload>("/api/items", payload, request => request.Headers.Add("X-Test", "1"));
        bodies.Add(handler.LastRequestBody);

        await Assert.That(bodies).IsEquivalentTo(Enumerable.Repeat<string?>("""{"id":1,"name":"New"}""", 4));
    }

    [Test]
    public async Task Read_with_the_given_options_instead_of_the_web_defaults()
    {
        using var client = CreateClient(HttpStatusCode.OK, """{"id":7,"name":"Widget"}""");

        var result = await client.GetResultAsync<TestPayload>("/api/items/7", JsonSerializerOptions.Default);

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(new TestPayload(0, null!));
    }

    #endregion

    #region PostResultAsync Tests

    [Test]
    public async Task PostResultAsync_returns_success_on_201()
    {
        var json = """{"Id":1,"Name":"Created"}""";
        using var client = CreateClient(HttpStatusCode.Created, json);
        var payload = new TestPayload(0, "New");

        var result = await client.PostResultAsync<TestPayload>("/api/items", payload);

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Id).IsEqualTo(1);
    }

    [Test]
    public async Task PostResultAsync_returns_failure_on_400()
    {
        using var client = CreateClient(HttpStatusCode.BadRequest, "Invalid payload");
        var payload = new TestPayload(0, "Bad");

        var result = await client.PostResultAsync<TestPayload>("/api/items", payload);

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<BadRequestError>();
    }

    [Test]
    public async Task PostResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("DNS resolution failed"));

        var result = await client.PostResultAsync<TestPayload>("/api/items", new TestPayload(0, "X"));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    #endregion

    #region PutResultAsync Tests

    [Test]
    public async Task PutResultAsync_returns_success_on_200()
    {
        var json = """{"Id":1,"Name":"Updated"}""";
        using var client = CreateClient(HttpStatusCode.OK, json);
        var payload = new TestPayload(1, "Updated");

        var result = await client.PutResultAsync<TestPayload>("/api/items/1", payload);

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Name).IsEqualTo("Updated");
    }

    [Test]
    public async Task PutResultAsync_returns_failure_on_404()
    {
        using var client = CreateClient(HttpStatusCode.NotFound, "Item not found");

        var result = await client.PutResultAsync<TestPayload>("/api/items/999", new TestPayload(999, "X"));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<NotFoundError>();
    }

    [Test]
    public async Task PutResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Connection reset"));

        var result = await client.PutResultAsync<TestPayload>("/api/items/1", new TestPayload(1, "X"));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    #endregion

    #region PatchResultAsync Tests

    [Test]
    public async Task PatchResultAsync_returns_success_on_200()
    {
        var json = """{"Id":1,"Name":"Patched"}""";
        using var client = CreateClient(HttpStatusCode.OK, json);

        var result = await client.PatchResultAsync<TestPayload>("/api/items/1", new { Name = "Patched" });

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Name).IsEqualTo("Patched");
    }

    [Test]
    public async Task PatchResultAsync_returns_failure_on_422()
    {
        using var client = CreateClient(HttpStatusCode.UnprocessableEntity, "Invalid patch");

        var result = await client.PatchResultAsync<TestPayload>("/api/items/1", new { Name = "" });

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ValidationError>();
    }

    [Test]
    public async Task PatchResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Timeout"));

        var result = await client.PatchResultAsync<TestPayload>("/api/items/1", new { Name = "X" });

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    #endregion

    #region DeleteResultAsync Tests

    [Test]
    public async Task DeleteResultAsync_returns_success_on_204()
    {
        using var client = CreateClient(HttpStatusCode.NoContent);

        var result = await client.DeleteResultAsync("/api/items/1");

        await Assert.That(result.IsSuccess).IsTrue();
    }

    [Test]
    public async Task DeleteResultAsync_returns_success_on_200()
    {
        using var client = CreateClient(HttpStatusCode.OK);

        var result = await client.DeleteResultAsync("/api/items/1");

        await Assert.That(result.IsSuccess).IsTrue();
    }

    [Test]
    public async Task DeleteResultAsync_returns_failure_on_404()
    {
        using var client = CreateClient(HttpStatusCode.NotFound, "Not found");

        var result = await client.DeleteResultAsync("/api/items/999");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<NotFoundError>();
    }

    [Test]
    public async Task DeleteResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Connection refused"));

        var result = await client.DeleteResultAsync("/api/items/1");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    [Test]
    public async Task DeleteResultAsync_generic_returns_success_with_body()
    {
        var json = """{"Id":1,"Name":"Deleted"}""";
        using var client = CreateClient(HttpStatusCode.OK, json);

        var result = await client.DeleteResultAsync<TestPayload>("/api/items/1");

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Name).IsEqualTo("Deleted");
    }

    [Test]
    public async Task DeleteResultAsync_generic_returns_failure_on_404()
    {
        using var client = CreateClient(HttpStatusCode.NotFound, "Not found");

        var result = await client.DeleteResultAsync<TestPayload>("/api/items/999");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<NotFoundError>();
    }

    #endregion

    #region SendResultAsync Tests

    [Test]
    public async Task SendResultAsync_returns_success_for_custom_request()
    {
        var json = """{"Id":1,"Name":"Custom"}""";
        using var client = CreateClient(HttpStatusCode.OK, json);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/items/1");

        var result = await client.SendResultAsync<TestPayload>(request);

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Name).IsEqualTo("Custom");
    }

    [Test]
    public async Task SendResultAsync_returns_failure_for_error_response()
    {
        using var client = CreateClient(HttpStatusCode.InternalServerError, "Server failed");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/items/1");

        var result = await client.SendResultAsync<TestPayload>(request);

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ExternalServiceError>();
    }

    [Test]
    public async Task SendResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Network error"));
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/items/1");

        var result = await client.SendResultAsync<TestPayload>(request);

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    [Test]
    public async Task SendResultAsync_no_body_returns_success_on_200()
    {
        using var client = CreateClient(HttpStatusCode.OK);
        var request = new HttpRequestMessage(HttpMethod.Head, "/api/health");

        var result = await client.SendResultAsync(request);

        await Assert.That(result.IsSuccess).IsTrue();
    }

    [Test]
    public async Task SendResultAsync_no_body_returns_failure_on_error()
    {
        using var client = CreateClient(HttpStatusCode.ServiceUnavailable, "Unavailable");
        var request = new HttpRequestMessage(HttpMethod.Head, "/api/health");

        var result = await client.SendResultAsync(request);

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ExternalServiceError>();
    }

    [Test]
    public async Task SendResultAsync_no_body_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("DNS failed"));
        var request = new HttpRequestMessage(HttpMethod.Head, "/api/health");

        var result = await client.SendResultAsync(request);

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    #endregion

    #region Error Code Mapping Tests

    [Test]
    public async Task Error_code_contains_numeric_status_code()
    {
        using var client = CreateClient(HttpStatusCode.NotFound, "Not found");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        var error = result.Match(_ => null!, e => e);
        await Assert.That(error.Code).IsEqualTo("404");
    }

    [Test]
    public async Task HttpRequestError_preserves_exception_type()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Connection refused"));

        var result = await client.GetResultAsync<TestPayload>("/api/items/1");

        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
        var requestError = (HttpRequestError)error;
        await Assert.That(requestError.ExceptionType).IsEqualTo(typeof(HttpRequestException).FullName);
    }

    #endregion

    #region GetStringResultAsync Tests

    [Test]
    public async Task GetStringResultAsync_returns_success_on_200()
    {
        using var client = CreateClient(HttpStatusCode.OK, "Hello, World!", "text/plain");

        var result = await client.GetStringResultAsync("/api/health");

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value).IsEqualTo("Hello, World!");
    }

    [Test]
    public async Task GetStringResultAsync_returns_failure_on_404()
    {
        using var client = CreateClient(HttpStatusCode.NotFound, "Not found");

        var result = await client.GetStringResultAsync("/api/missing");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<NotFoundError>();
    }

    [Test]
    public async Task GetStringResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Connection refused"));

        var result = await client.GetStringResultAsync("/api/health");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    #endregion

    #region GetStreamResultAsync Tests

    [Test]
    public async Task GetStreamResultAsync_returns_success_on_200()
    {
        using var client = CreateClient(HttpStatusCode.OK, "stream content", "application/octet-stream");

        var result = await client.GetStreamResultAsync("/api/export");

        await Assert.That(result.IsSuccess).IsTrue();
        var stream = result.Match(v => v, _ => null!);
        using var reader = new StreamReader(stream);
        var content = await reader.ReadToEndAsync();
        await Assert.That(content).IsEqualTo("stream content");
    }

    [Test]
    public async Task GetStreamResultAsync_returns_failure_on_500()
    {
        using var client = CreateClient(HttpStatusCode.InternalServerError, "Server error");

        var result = await client.GetStreamResultAsync("/api/export");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ExternalServiceError>();
    }

    [Test]
    public async Task GetStreamResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("DNS failed"));

        var result = await client.GetStreamResultAsync("/api/export");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    #endregion

    #region GetBytesResultAsync Tests

    [Test]
    public async Task GetBytesResultAsync_returns_success_on_200()
    {
        using var client = CreateClient(HttpStatusCode.OK, "binary data", "application/octet-stream");

        var result = await client.GetBytesResultAsync("/api/images/logo.png");

        await Assert.That(result.IsSuccess).IsTrue();
        var bytes = result.Match(v => v, _ => null!);
        await Assert.That(bytes.Length).IsGreaterThan(0);
    }

    [Test]
    public async Task GetBytesResultAsync_returns_failure_on_404()
    {
        using var client = CreateClient(HttpStatusCode.NotFound, "Not found");

        var result = await client.GetBytesResultAsync("/api/images/missing.png");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<NotFoundError>();
    }

    [Test]
    public async Task GetBytesResultAsync_returns_HttpRequestError_on_network_failure()
    {
        using var client = CreateThrowingClient(new HttpRequestException("Timeout"));

        var result = await client.GetBytesResultAsync("/api/images/logo.png");

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<HttpRequestError>();
    }

    #endregion

    #region Configure Overload Tests

    [Test]
    public async Task GetResultAsync_with_configure_applies_headers()
    {
        var json = """{"Id":1,"Name":"Widget"}""";
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, json);

        var result = await client.GetResultAsync<TestPayload>("/api/items/1", request =>
        {
            request.Headers.Add("X-Custom", "test-value");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(handler.LastRequest!.Headers.GetValues("X-Custom").First()).IsEqualTo("test-value");
        client.Dispose();
    }

    [Test]
    public async Task GetResultAsync_with_configure_returns_failure_on_error()
    {
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.Unauthorized, "Unauthorized");

        var result = await client.GetResultAsync<TestPayload>("/api/items/1", request =>
        {
            request.Headers.Add("Authorization", "Bearer expired-token");
        });

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<UnauthorizedError>();
        await Assert.That(handler.LastRequest!.Headers.GetValues("Authorization").First()).IsEqualTo("Bearer expired-token");
        client.Dispose();
    }

    [Test]
    public async Task PostResultAsync_with_configure_applies_headers()
    {
        var json = """{"Id":1,"Name":"Created"}""";
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.Created, json);

        var result = await client.PostResultAsync<TestPayload>("/api/items", new TestPayload(0, "New"), request =>
        {
            request.Headers.Add("X-Idempotency-Key", "abc-123");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(handler.LastRequest!.Headers.GetValues("X-Idempotency-Key").First()).IsEqualTo("abc-123");
        client.Dispose();
    }

    [Test]
    public async Task PutResultAsync_with_configure_applies_headers()
    {
        var json = """{"Id":1,"Name":"Updated"}""";
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, json);

        var result = await client.PutResultAsync<TestPayload>("/api/items/1", new TestPayload(1, "Updated"), request =>
        {
            request.Headers.Add("If-Match", "\"etag-value\"");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(handler.LastRequest!.Headers.GetValues("If-Match").First()).IsEqualTo("\"etag-value\"");
        client.Dispose();
    }

    [Test]
    public async Task PatchResultAsync_with_configure_applies_headers()
    {
        var json = """{"Id":1,"Name":"Patched"}""";
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, json);

        var result = await client.PatchResultAsync<TestPayload>("/api/items/1", new { Name = "Patched" }, request =>
        {
            request.Headers.Add("If-Match", "\"etag-value\"");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(handler.LastRequest!.Headers.GetValues("If-Match").First()).IsEqualTo("\"etag-value\"");
        client.Dispose();
    }

    [Test]
    public async Task DeleteResultAsync_with_configure_applies_headers()
    {
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.NoContent);

        var result = await client.DeleteResultAsync("/api/items/1", request =>
        {
            request.Headers.Add("X-Reason", "cleanup");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(handler.LastRequest!.Headers.GetValues("X-Reason").First()).IsEqualTo("cleanup");
        client.Dispose();
    }

    [Test]
    public async Task DeleteResultAsync_generic_with_configure_applies_headers()
    {
        var json = """{"Id":1,"Name":"Deleted"}""";
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, json);

        var result = await client.DeleteResultAsync<TestPayload>("/api/items/1", request =>
        {
            request.Headers.Add("X-Audit", "user-42");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value.Name).IsEqualTo("Deleted");
        await Assert.That(handler.LastRequest!.Headers.GetValues("X-Audit").First()).IsEqualTo("user-42");
        client.Dispose();
    }

    [Test]
    public async Task GetStringResultAsync_with_configure_applies_headers()
    {
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, "Hello, World!", "text/plain");

        var result = await client.GetStringResultAsync("/api/health", request =>
        {
            request.Headers.Add("Accept", "text/plain");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        var value = result.Match(v => v, _ => null!);
        await Assert.That(value).IsEqualTo("Hello, World!");
        await Assert.That(handler.LastRequest!.Headers.GetValues("Accept").First()).IsEqualTo("text/plain");
        client.Dispose();
    }

    [Test]
    public async Task GetStreamResultAsync_with_configure_applies_headers()
    {
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, "stream content", "application/octet-stream");

        var result = await client.GetStreamResultAsync("/api/export", request =>
        {
            request.Headers.Add("X-Download-Token", "token-xyz");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        var stream = result.Match(v => v, _ => null!);
        using var reader = new StreamReader(stream);
        var content = await reader.ReadToEndAsync();
        await Assert.That(content).IsEqualTo("stream content");
        await Assert.That(handler.LastRequest!.Headers.GetValues("X-Download-Token").First()).IsEqualTo("token-xyz");
        client.Dispose();
    }

    [Test]
    public async Task GetBytesResultAsync_with_configure_applies_headers()
    {
        var (client, handler) = CreateClientWithHandler(HttpStatusCode.OK, "binary data", "application/octet-stream");

        var result = await client.GetBytesResultAsync("/api/images/logo.png", request =>
        {
            request.Headers.Add("X-Api-Key", "key-abc");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        var bytes = result.Match(v => v, _ => null!);
        await Assert.That(bytes.Length).IsGreaterThan(0);
        await Assert.That(handler.LastRequest!.Headers.GetValues("X-Api-Key").First()).IsEqualTo("key-abc");
        client.Dispose();
    }

    #endregion

}

/// <summary>
/// A fake <see cref="HttpMessageHandler"/> that returns a predetermined response
/// for testing HTTP client extensions without making real network calls.
/// </summary>
internal class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly HttpStatusCode _statusCode;
    private readonly string? _content;
    private readonly string _contentType;

    /// <summary>
    /// Gets the last <see cref="HttpRequestMessage"/> that was sent through this handler.
    /// </summary>
    public HttpRequestMessage? LastRequest { get; private set; }

    /// <summary>
    /// Gets the body of the last request, read when it was sent.
    /// </summary>
    public string? LastRequestBody { get; private set; }

    public FakeHttpMessageHandler(HttpStatusCode statusCode, string? content = null,
        string contentType = "application/json")
    {
        _statusCode = statusCode;
        _content = content;
        _contentType = contentType;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var response = new HttpResponseMessage(_statusCode);

        if (_content is not null)
        {
            response.Content = new StringContent(_content, System.Text.Encoding.UTF8, _contentType);
        }

        return response;
    }
}

/// <summary>
/// A fake <see cref="HttpMessageHandler"/> that returns the response a test builds, for shaping
/// reason phrases and bodies that <see cref="FakeHttpMessageHandler"/> cannot.
/// </summary>
internal sealed class StubResponseHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(respond());
}

/// <summary>
/// A fake <see cref="HttpMessageHandler"/> that throws a specified exception,
/// simulating network failures and timeouts for testing.
/// </summary>
internal class ThrowingHttpMessageHandler : HttpMessageHandler
{
    private readonly Exception _exception;

    public ThrowingHttpMessageHandler(Exception exception)
    {
        _exception = exception;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw _exception;
}
