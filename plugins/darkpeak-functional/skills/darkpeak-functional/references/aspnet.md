# ASP.NET integration

Use when a minimal API or controller endpoint returns `Result<T, Error>` and you need HTTP responses or RFC 9457 problem details. Replaces hand-written status-code switches.

Add: `dotnet add package DarkPeak.Functional.AspNet`

Namespace: `DarkPeak.Functional.AspNet` (the class is also named `ResultExtensions`; it does not clash with the core `ResultExtensions` in `DarkPeak.Functional.Extensions` because the namespaces differ). The methods take only `Result<T, Error>`, not `Result<T, TSpecificError>`.

| Need | API | Notes |
|---|---|---|
| 200 OK or error response | `ToIResult()` | Success becomes `Results.Ok(value)` |
| 201 Created | `ToCreatedResult(value => location)` | `Func<T, string>` builds the `Location` header |
| 204 No Content | `ToNoContentResult()` | Discards the success value; use with `Result<Unit, Error>` |
| From a `Task<Result<T, Error>>` | same three methods | Task overloads return `Task<IResult>`; no `await` needed in the handler |
| Error to problem details | `ToProblemDetails()` | `ProblemDetails`; `Code` goes to `Extensions["errorCode"]`, `Metadata` entries are copied into `Extensions` |
| Validation error with fields | `ToValidationProblemDetails()` | `HttpValidationProblemDetails` (422) that keeps the `Errors` dictionary |

Error to response (`ToIResult`, and the status inside `ToProblemDetails`):

| Error | Status |
|---|---|
| `ValidationError` | 422, validation problem with the `Errors` dictionary |
| `BadRequestError` | 400 |
| `UnauthorizedError` | 401 (empty body) |
| `ForbiddenError` | 403 |
| `NotFoundError` | 404 |
| `ConflictError` | 409 |
| `RateLimitError` | 429; the executing `IResult` sends a nonnegative `RetryAfter` hint rounded up to seconds as `Retry-After`. `ToProblemDetails` alone cannot set headers |
| `CircuitBreakerOpenError` | 503; `Retry-After` from a nonnegative `RetryAfter` as for 429 (none while a half-open circuit waits for its probe) |
| `BulkheadRejectedError` | 503, no `Retry-After` (the error carries no delay) |
| `ExternalServiceError` | 502 |
| `TimeoutError` | 504 |
| `InternalError` and any other `Error` | 500 |

```csharp
public static IEndpointRouteBuilder MapOrders(this IEndpointRouteBuilder routes)
{
    routes.MapGet("/orders/{id:guid}", (Guid id, IOrderService orders, CancellationToken cancellationToken) =>
        orders.GetAsync(id, cancellationToken).ToIResult());

    routes.MapPost("/orders", (CreateOrderRequest request, IOrderService orders, CancellationToken cancellationToken) =>
        OrderValidation.Validate(request)
            .BindAsync(order => orders.CreateAsync(order, cancellationToken))
            .ToCreatedResult(order => $"/orders/{order.Id}"));

    routes.MapDelete("/orders/{id:guid}", (Guid id, IOrderService orders, CancellationToken cancellationToken) =>
        orders.DeleteAsync(id, cancellationToken).ToNoContentResult());

    return routes;
}
```

```csharp
// ZipWith accumulates every field error; Validation.ToResult would keep only the first.
public static Result<NewOrder, Error> Validate(CreateOrderRequest request) =>
    RequireProduct(request.Product)
        .ZipWith(RequireQuantity(request.Quantity), (product, quantity) => new NewOrder(product, quantity))
        .Match<Result<NewOrder, Error>>(
            valid => valid,
            errors => new ValidationError
            {
                Message = "One or more validation errors occurred.",
                Errors = errors
                    .GroupBy(error => error.Code ?? "request")
                    .ToDictionary(group => group.Key, group => group.Select(error => error.Message).ToArray()),
            });
```

```csharp
public static IResult ToProblem(Error error) => error switch
{
    ValidationError validation => Results.Problem(validation.ToValidationProblemDetails()),
    Error other => Results.Problem(other.ToProblemDetails()),
};
```

## Do not hand-roll

- A status-code `switch` over the error in every endpoint; use `ToIResult()`.
- `Results.Created(...)` / `Results.NoContent()` after an `if (result.IsSuccess)`; use `ToCreatedResult` / `ToNoContentResult`.
- Building `ProblemDetails` or `ValidationProblem` dictionaries by hand from an `Error`.
- `await` followed by `.ToIResult()` in a handler; call the Task overload on the un-awaited task.

## Gotchas

- `ToIResult` maps `ExternalServiceError` to 502, `TimeoutError` to 504 and the load-shedding errors (`CircuitBreakerOpenError`, `BulkheadRejectedError`) to 503. Do not write a switch to turn them into 503 yourself, and do not expect 500 for them.
- A plain `ToProblemDetails()` on a `ValidationError` does not carry the per-field `Errors`; use `ToValidationProblemDetails()` (or `ToIResult()`, which does).
- `UnauthorizedError` returns a bare 401 with no problem body.
- `Validation<T, ValidationError>.ToResult()` keeps only the first error. To report every field, fold the errors into one `ValidationError.Errors` dictionary as shown above.
- Outside the Web SDK (no implicit ASP.NET usings) add `using Microsoft.AspNetCore.Builder;`, `Microsoft.AspNetCore.Http;` and `Microsoft.AspNetCore.Routing;` for `MapGet`, `Results` and `IEndpointRouteBuilder`.

API index: `ResultExtensions`, `ProblemDetailsExtensions`, `ToIResult`, `ToCreatedResult`, `ToNoContentResult`, `ToProblemDetails`, `ToValidationProblemDetails`
