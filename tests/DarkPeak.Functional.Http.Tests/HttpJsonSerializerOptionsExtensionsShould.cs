using System.Net;
using System.Text.Json;

namespace DarkPeak.Functional.Http.Tests;

/// <summary>
/// Tests for JSON registration of the HTTP error types.
/// </summary>
public class HttpJsonSerializerOptionsExtensionsShould
{
    [Test]
    public async Task Round_trip_http_errors_as_their_own_types()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddHttpErrorTypes();
        var httpError = Result.Failure<int, Error>(new HttpError { Message = "Teapot", StatusCode = (HttpStatusCode)418, ReasonPhrase = "I'm a teapot" });
        var requestError = Result.Failure<int, Error>(new HttpRequestError { Message = "DNS failure", ExceptionType = "System.Net.Http.HttpRequestException" });

        var httpJson = JsonSerializer.Serialize(httpError, options);
        var requestJson = JsonSerializer.Serialize(requestError, options);

        await Assert.That(httpJson).Contains("\"error\":{\"$type\":\"http\",\"statusCode\":418,");
        await Assert.That(requestJson).Contains("\"error\":{\"$type\":\"httpRequest\",");
        await Assert.That(JsonSerializer.Deserialize<Result<int, Error>>(httpJson, options)).IsEqualTo(httpError);
        await Assert.That(JsonSerializer.Deserialize<Result<int, Error>>(requestJson, options)).IsEqualTo(requestError);
    }
}
