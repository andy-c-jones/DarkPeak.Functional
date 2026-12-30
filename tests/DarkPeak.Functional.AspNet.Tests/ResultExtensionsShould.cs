using System.Text.Json;
using DarkPeak.Functional.AspNet;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace DarkPeak.Functional.AspNet.Tests;

/// <summary>
/// Tests for <see cref="ResultExtensions"/> verifying correct mapping of
/// <see cref="Result{T, TError}"/> to ASP.NET <see cref="IResult"/> responses.
/// </summary>
public class ResultExtensionsShould
{
    #region Test Helpers

    private record TestItem(int Id, string Name);

    public enum Conversion { Ok, Created, NoContent, OkAsync, CreatedAsync, NoContentAsync }

    private sealed record ExecutedResponse(int Status, string? RetryAfter, JsonElement? Body);

    private static async Task<IResult> Convert(Result<TestItem, Error> result, Conversion conversion) =>
        conversion switch
        {
            Conversion.Ok => result.ToIResult(),
            Conversion.Created => result.ToCreatedResult(item => $"/items/{item.Id}"),
            Conversion.NoContent => result.ToNoContentResult(),
            Conversion.OkAsync => await Task.FromResult(result).ToIResult(),
            Conversion.CreatedAsync => await Task.FromResult(result).ToCreatedResult(item => $"/items/{item.Id}"),
            Conversion.NoContentAsync => await Task.FromResult(result).ToNoContentResult(),
            _ => throw new ArgumentOutOfRangeException(nameof(conversion)),
        };

    // Runs the IResult against a real HttpContext, as the endpoint would, and reads what reached the response.
    private static async Task<ExecutedResponse> Execute(IResult result)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var body = new MemoryStream();
        context.Response.Body = body;

        await result.ExecuteAsync(context);

        var status = context.Response.StatusCode;
        var retryAfter = context.Response.Headers.RetryAfter.SingleOrDefault();
        if (body.Length == 0)
        {
            return new ExecutedResponse(status, retryAfter, Body: null);
        }

        using var json = JsonDocument.Parse(body.ToArray());
        return new ExecutedResponse(status, retryAfter, json.RootElement.Clone());
    }

    #endregion

    #region Executed Error Responses

    [Test]
    [Arguments(Conversion.Ok)]
    [Arguments(Conversion.Created)]
    [Arguments(Conversion.NoContent)]
    [Arguments(Conversion.OkAsync)]
    [Arguments(Conversion.CreatedAsync)]
    [Arguments(Conversion.NoContentAsync)]
    public async Task Execute_open_circuit_as_503_with_retry_after(Conversion conversion)
    {
        var error = new CircuitBreakerOpenError
        {
            Message = "Inventory circuit is open",
            Code = "CIRCUIT_OPEN",
            RetryAfter = TimeSpan.FromMilliseconds(29_001),
        };

        var response = await Execute(await Convert(Result.Failure<TestItem, Error>(error), conversion));

        await Assert.That(response.Status).IsEqualTo(StatusCodes.Status503ServiceUnavailable);
        await Assert.That(response.RetryAfter).IsEqualTo("30");
        var body = response.Body!.Value;
        await Assert.That(body.GetProperty("status").GetInt32()).IsEqualTo(503);
        await Assert.That(body.GetProperty("title").GetString()).IsEqualTo("Service Unavailable");
        await Assert.That(body.GetProperty("detail").GetString()).IsEqualTo("Inventory circuit is open");
        await Assert.That(body.GetProperty("errorCode").GetString()).IsEqualTo("CIRCUIT_OPEN");
    }

    [Test]
    [Arguments(1201, "2")]
    [Arguments(0, "0")]
    [Arguments(-1, null)]
    [Arguments(null, null)]
    public async Task Execute_open_circuit_with_retry_after_only_for_a_known_delay(int? milliseconds, string? expected)
    {
        // A half-open circuit that is waiting for its probe rejects with no RetryAfter.
        var error = new CircuitBreakerOpenError
        {
            Message = "Inventory circuit is open",
            RetryAfter = milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null,
        };

        var response = await Execute(Result.Failure<TestItem, Error>(error).ToIResult());

        await Assert.That(response.Status).IsEqualTo(StatusCodes.Status503ServiceUnavailable);
        await Assert.That(response.RetryAfter).IsEqualTo(expected);
    }

    [Test]
    [Arguments(Conversion.Ok)]
    [Arguments(Conversion.Created)]
    [Arguments(Conversion.NoContent)]
    [Arguments(Conversion.OkAsync)]
    [Arguments(Conversion.CreatedAsync)]
    [Arguments(Conversion.NoContentAsync)]
    public async Task Execute_bulkhead_rejection_as_503_without_retry_after(Conversion conversion)
    {
        var error = new BulkheadRejectedError { Message = "Inventory is at capacity", MaxConcurrency = 4, MaxQueueSize = 0 };

        var response = await Execute(await Convert(Result.Failure<TestItem, Error>(error), conversion));

        await Assert.That(response.Status).IsEqualTo(StatusCodes.Status503ServiceUnavailable);
        await Assert.That(response.RetryAfter).IsNull();
        var body = response.Body!.Value;
        await Assert.That(body.GetProperty("status").GetInt32()).IsEqualTo(503);
        await Assert.That(body.GetProperty("title").GetString()).IsEqualTo("Service Unavailable");
        await Assert.That(body.GetProperty("detail").GetString()).IsEqualTo("Inventory is at capacity");
    }

    [Test]
    public async Task Execute_every_error_with_the_status_ToProblemDetails_reports()
    {
        (Error Error, int Status)[] cases =
        [
            (new ValidationError { Message = "invalid" }, 422),
            (new BadRequestError { Message = "bad" }, 400),
            (new NotFoundError { Message = "missing" }, 404),
            (new ForbiddenError { Message = "forbidden" }, 403),
            (new ConflictError { Message = "conflict" }, 409),
            (new RateLimitError { Message = "limited", RetryAfter = TimeSpan.FromSeconds(1) }, 429),
            (new ExternalServiceError { Message = "upstream" }, 502),
            (new CircuitBreakerOpenError { Message = "open" }, 503),
            (new BulkheadRejectedError { Message = "full" }, 503),
            (new TimeoutError { Message = "slow" }, 504),
            (new InternalError { Message = "bug" }, 500),
            (new CustomTestError { Message = "custom" }, 500),
        ];

        foreach (var (error, status) in cases)
        {
            var response = await Execute(Result.Failure<TestItem, Error>(error).ToIResult());

            await Assert.That(response.Status).IsEqualTo(status);
            await Assert.That(error.ToProblemDetails().Status).IsEqualTo(status);
            await Assert.That(response.Body!.Value.GetProperty("status").GetInt32()).IsEqualTo(status);
        }

        var unauthorized = await Execute(Result.Failure<TestItem, Error>(new UnauthorizedError { Message = "who" }).ToIResult());
        await Assert.That(unauthorized.Status).IsEqualTo(401);
        await Assert.That(unauthorized.Body).IsNull();
    }

    #endregion

    #region ToIResult Success Tests

    [Test]
    public async Task ToIResult_returns_Ok_on_success()
    {
        Result<TestItem, Error> result = new Success<TestItem, Error>(new TestItem(1, "Widget"));

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<Ok<TestItem>>();
        var ok = (Ok<TestItem>)httpResult;
        await Assert.That(ok.Value!.Id).IsEqualTo(1);
        await Assert.That(ok.Value!.Name).IsEqualTo("Widget");
    }

    [Test]
    public async Task ToIResult_async_returns_Ok_on_success()
    {
        var resultTask = Task.FromResult<Result<TestItem, Error>>(
            new Success<TestItem, Error>(new TestItem(1, "Widget")));

        var httpResult = await resultTask.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<Ok<TestItem>>();
    }

    #endregion

    #region ToIResult Error Mapping Tests

    [Test]
    [Arguments(1201, "2")]
    [Arguments(1000, "1")]
    [Arguments(0, "0")]
    [Arguments(-1, null)]
    [Arguments(null, null)]
    public async Task Execute_rate_limit_problem_with_optional_retry_after(int? milliseconds, string? expected)
    {
        var error = new RateLimitError
        {
            Message = "Too many calls",
            Code = "RATE_LIMITED",
            RetryAfter = milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null
        };
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var body = new MemoryStream();
        context.Response.Body = body;
        var result = Result.Failure<int, Error>(error).ToIResult();

        await result.ExecuteAsync(context);

        await Assert.That(context.Response.StatusCode).IsEqualTo(429);
        await Assert.That(context.Response.Headers.RetryAfter.SingleOrDefault()).IsEqualTo(expected);
        using var json = JsonDocument.Parse(body.ToArray());
        await Assert.That(json.RootElement.GetProperty("status").GetInt32()).IsEqualTo(429);
        await Assert.That(json.RootElement.GetProperty("title").GetString()).IsEqualTo("Too Many Requests");
        await Assert.That(json.RootElement.GetProperty("errorCode").GetString()).IsEqualTo("RATE_LIMITED");
    }

    [Test]
    public async Task ToIResult_returns_ValidationProblem_on_ValidationError()
    {
        var errors = new Dictionary<string, string[]>
        {
            ["Name"] = ["Name is required"],
            ["Email"] = ["Email is invalid"]
        };
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new ValidationError { Message = "Validation failed", Errors = errors });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
    }

    [Test]
    public async Task ToIResult_returns_BadRequest_on_BadRequestError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new BadRequestError { Message = "Invalid input", Parameter = "id" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status400BadRequest);
        await Assert.That(problem.ProblemDetails.Detail).IsEqualTo("Invalid input");
    }

    [Test]
    public async Task ToIResult_returns_NotFound_on_NotFoundError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new NotFoundError { Message = "Item not found", ResourceType = "TestItem", ResourceId = "1" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status404NotFound);
    }

    [Test]
    public async Task ToIResult_returns_Unauthorized_on_UnauthorizedError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new UnauthorizedError { Message = "Invalid credentials" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<UnauthorizedHttpResult>();
    }

    [Test]
    public async Task ToIResult_returns_Forbidden_on_ForbiddenError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new ForbiddenError { Message = "Access denied", Resource = "admin" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status403Forbidden);
    }

    [Test]
    public async Task ToIResult_returns_Conflict_on_ConflictError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new ConflictError { Message = "Duplicate resource", ConflictingResource = "item-1" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status409Conflict);
    }

    [Test]
    public async Task ToIResult_returns_BadGateway_on_ExternalServiceError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new ExternalServiceError { Message = "Upstream failed", ServiceName = "PaymentGateway" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status502BadGateway);
    }

    [Test]
    public async Task ToIResult_returns_GatewayTimeout_on_TimeoutError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new TimeoutError { Message = "Inventory call timed out", Timeout = TimeSpan.FromSeconds(5) });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status504GatewayTimeout);
        await Assert.That(problem.ProblemDetails.Title).IsEqualTo("Gateway Timeout");
        await Assert.That(problem.ProblemDetails.Detail).IsEqualTo("Inventory call timed out");
    }

    [Test]
    public async Task ToCreatedResult_and_ToNoContentResult_return_GatewayTimeout_on_TimeoutError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(new TimeoutError { Message = "timed out" });

        var created = (ProblemHttpResult)result.ToCreatedResult(item => $"/items/{item.Id}");
        var noContent = (ProblemHttpResult)result.ToNoContentResult();

        await Assert.That(created.StatusCode).IsEqualTo(StatusCodes.Status504GatewayTimeout);
        await Assert.That(noContent.StatusCode).IsEqualTo(StatusCodes.Status504GatewayTimeout);
    }

    [Test]
    public async Task ToIResult_returns_InternalServerError_on_InternalError()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new InternalError { Message = "Unexpected error", ExceptionType = "NullReferenceException" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status500InternalServerError);
    }

    [Test]
    public async Task ToIResult_returns_InternalServerError_on_unknown_error_type()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new CustomTestError { Message = "Something custom" });

        var httpResult = result.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status500InternalServerError);
    }

    #endregion

    #region ToCreatedResult Tests

    [Test]
    public async Task ToCreatedResult_returns_Created_on_success()
    {
        Result<TestItem, Error> result = new Success<TestItem, Error>(new TestItem(42, "NewItem"));

        var httpResult = result.ToCreatedResult(item => $"/api/items/{item.Id}");

        await Assert.That(httpResult).IsAssignableTo<Created<TestItem>>();
        var created = (Created<TestItem>)httpResult;
        await Assert.That(created.Location).IsEqualTo("/api/items/42");
        await Assert.That(created.Value!.Name).IsEqualTo("NewItem");
    }

    [Test]
    public async Task ToCreatedResult_returns_error_on_failure()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new BadRequestError { Message = "Invalid" });

        var httpResult = result.ToCreatedResult(item => $"/api/items/{item.Id}");

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task ToCreatedResult_async_returns_Created_on_success()
    {
        var resultTask = Task.FromResult<Result<TestItem, Error>>(
            new Success<TestItem, Error>(new TestItem(42, "NewItem")));

        var httpResult = await resultTask.ToCreatedResult(item => $"/api/items/{item.Id}");

        await Assert.That(httpResult).IsAssignableTo<Created<TestItem>>();
    }

    #endregion

    #region ToNoContentResult Tests

    [Test]
    public async Task ToNoContentResult_returns_NoContent_on_success()
    {
        Result<TestItem, Error> result = new Success<TestItem, Error>(new TestItem(1, "Deleted"));

        var httpResult = result.ToNoContentResult();

        await Assert.That(httpResult).IsAssignableTo<NoContent>();
    }

    [Test]
    public async Task ToNoContentResult_returns_error_on_failure()
    {
        Result<TestItem, Error> result = new Failure<TestItem, Error>(
            new NotFoundError { Message = "Not found" });

        var httpResult = result.ToNoContentResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status404NotFound);
    }

    [Test]
    public async Task ToNoContentResult_async_returns_NoContent_on_success()
    {
        var resultTask = Task.FromResult<Result<TestItem, Error>>(
            new Success<TestItem, Error>(new TestItem(1, "Deleted")));

        var httpResult = await resultTask.ToNoContentResult();

        await Assert.That(httpResult).IsAssignableTo<NoContent>();
    }

    #endregion

    #region Async Error Mapping Tests

    [Test]
    public async Task ToIResult_async_returns_error_on_failure()
    {
        var resultTask = Task.FromResult<Result<TestItem, Error>>(
            new Failure<TestItem, Error>(new NotFoundError { Message = "Not found" }));

        var httpResult = await resultTask.ToIResult();

        await Assert.That(httpResult).IsAssignableTo<ProblemHttpResult>();
        var problem = (ProblemHttpResult)httpResult;
        await Assert.That(problem.StatusCode).IsEqualTo(StatusCodes.Status404NotFound);
    }

    #endregion
}

/// <summary>
/// A custom error type for testing that unknown error types fall through to 500.
/// </summary>
internal sealed record CustomTestError : Error;
