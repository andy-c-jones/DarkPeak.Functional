# Mediator

The `DarkPeak.Functional.Mediator` package integrates DarkPeak.Functional with [Mediator](https://github.com/martinothamar/Mediator) — the source-generated CQRS library by Martin Othamar. This is **not** MediatR; Mediator uses source generators for zero-reflection, high-performance dispatch. This package provides convenience interfaces, pipeline behaviors, and extensions for using `Result<T, Error>` throughout the Mediator pipeline.

## Installation

```bash
dotnet add package DarkPeak.Functional.Mediator
```

You also need the Mediator source generator itself:

```bash
dotnet add package Mediator.SourceGenerator
```

## Basic Usage

Define a command, implement a handler, and send it through the pipeline:

```csharp
using DarkPeak.Functional;
using DarkPeak.Functional.Mediator;
using Mediator;

// Define a command
public record CreateOrder(string Product, int Quantity) : IResultCommand<Order>;

// Implement the handler
public sealed class CreateOrderHandler : ICommandHandler<CreateOrder, Result<Order, Error>>
{
    public ValueTask<Result<Order, Error>> Handle(
        CreateOrder command, CancellationToken cancellationToken)
    {
        var order = new Order(Guid.NewGuid(), command.Product, command.Quantity);
        return new ValueTask<Result<Order, Error>>(Result.Success<Order, Error>(order));
    }
}

// Send it
var result = await sender.SendResult(new CreateOrder("Widget", 5));

result.Match(
    success: order => Console.WriteLine($"Created order {order.Id}"),
    failure: error => Console.WriteLine($"Failed: {error.Message}"));
```

## Marker Interfaces

The marker interfaces eliminate the need to write `ICommand<Result<T, Error>>` everywhere:

| Interface | Extends | Use Case |
|-----------|---------|----------|
| `IResultCommand<T>` | `ICommand<Result<T, Error>>` | Commands returning a value |
| `IResultCommand` | `ICommand<Result<Unit, Error>>` | Commands with no return value |
| `IResultQuery<T>` | `IQuery<Result<T, Error>>` | Queries |
| `IResultRequest<T>` | `IRequest<Result<T, Error>>` | Generic requests returning a value |
| `IResultRequest` | `IRequest<Result<Unit, Error>>` | Generic requests with no return value |

```csharp
// Without marker interfaces
public record GetUser(Guid Id) : IQuery<Result<User, Error>>;

// With marker interfaces
public record GetUser(Guid Id) : IResultQuery<User>;
```

Use `IResultCommand` / `IResultCommand<T>` for write operations, `IResultQuery<T>` for read operations, and `IResultRequest` / `IResultRequest<T>` when the distinction doesn't apply.

## Validation

Implement `IValidate` on a message to enable automatic validation before the handler runs:

```csharp
using System.Diagnostics.CodeAnalysis;
using DarkPeak.Functional;
using DarkPeak.Functional.Mediator;

public record CreateOrder(string Product, int Quantity) : IResultCommand<Order>, IValidate
{
    public bool IsValid([NotNullWhen(false)] out ValidationError? error)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(Product))
            errors["product"] = ["Product is required"];

        if (Quantity <= 0)
            errors["quantity"] = ["Quantity must be greater than zero"];

        if (errors.Count > 0)
        {
            error = new ValidationError
            {
                Message = "Invalid order",
                Errors = errors
            };
            return false;
        }

        error = null;
        return true;
    }
}
```

`ResultValidationBehavior` runs in the pipeline before the handler. If `IsValid` returns `false`, the pipeline short-circuits and returns a `Failure` containing the `ValidationError` — the handler is never invoked.

## Exception Handling

`ResultExceptionHandler` catches any unhandled exception thrown during message handling and converts it to a `Failure<T, Error>` containing an `InternalError`:

```csharp
// If a handler throws...
public sealed class CreateOrderHandler : ICommandHandler<CreateOrder, Result<Order, Error>>
{
    public ValueTask<Result<Order, Error>> Handle(
        CreateOrder command, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("Database connection lost");
    }
}

// ...the caller receives a Result, not an exception
var result = await sender.SendResult(new CreateOrder("Widget", 5));

result.Match(
    success: order => Console.WriteLine($"Created {order.Id}"),
    failure: error => Console.WriteLine($"Error: {error.Message}"));
    // Error: Database connection lost
```

The `InternalError` includes the exception `Message` and `ExceptionType` (e.g. `"InvalidOperationException"`). Apart from cancellation, no exception leaks out of the pipeline: every response is a `Result<T, Error>`.

The caller's own cancellation is not converted. When the handler throws an `OperationCanceledException` (or a `TaskCanceledException`) while the request's cancellation token is cancelled, for example because the client disconnected, the exception propagates to the caller unchanged, as cancellation does elsewhere in .NET. An `OperationCanceledException` thrown while the token is not cancelled, such as a timeout inside the handler, is still converted to an `InternalError` like any other exception.

## Registration

Register the Mediator source generator and DarkPeak pipeline behaviors together:

```csharp
using DarkPeak.Functional.Mediator;
using Mediator;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMediator();                      // Mediator source generator
builder.Services.AddDarkPeakMediatorBehaviors();     // Exception handler + validation

var app = builder.Build();
```

`AddDarkPeakMediatorBehaviors` registers behaviors in the correct order:

1. **`ResultExceptionHandler`** — outermost, catches unhandled exceptions (the caller's cancellation propagates)
2. **`ResultValidationBehavior`** — innermost, short-circuits invalid messages

Both are open generic registrations over the message and its response type, constrained to `Result<T, Error>` through the core `IFailable<TSelf, TError>` interface. The container closes them for every message that returns a `Result<T, Error>` (the validation behavior also needs the message to implement `IValidate`) and skips every other message. Messages that return something else, or a `Result<T, TError>` with an error type other than `Error`, can live in the same application and are left alone. No per-message registration and no assembly scanning is needed.

## Telemetry and Logging

`ResultTelemetryBehavior` traces, measures and logs every message that returns a `Result<T, Error>`. Behaviors run in the order they are registered, outermost first, so register the telemetry **before** `AddDarkPeakMediatorBehaviors()` and it wraps the exception handler and the validation behavior:

```csharp
builder.Services.AddMediator();
builder.Services.AddDarkPeakMediatorTelemetry();      // outermost: sees what the others do
builder.Services.AddDarkPeakMediatorBehaviors();      // exception handler, then validation
```

It uses the same meter and activity source name as the rest of the library, so `WithDarkPeakFunctional()` from [`DarkPeak.Functional.OpenTelemetry`](telemetry.md#with-the-opentelemetry-package) (or `AddMeter` and `AddSource` by name) covers it. Logs go to the `ILoggerFactory` registered in the container, if there is one; the behavior works without one, and the Mediator package does not depend on `DarkPeak.Functional.Logging`.

| Signal | Name | Notes |
|--------|------|-------|
| Span | `mediator.request` | Attribute `darkpeak.functional.mediator.message.type` (the message type name). A failed result sets the status to `Error` and `error.type` to the `Error` subtype name. |
| Histogram | `darkpeak.functional.mediator.request.duration` | Unit `s`. Tags: `darkpeak.functional.mediator.message.type`, `error.type` (failed results, exceptions and cancellations). |
| Logs | Category `DarkPeak.Functional.Mediator` | 101 `RequestStarted` (Debug), 102 `RequestSucceeded` (Debug), 103 `RequestFailed` (Warning, with `ErrorType` and `ErrorMessage`), 104 `RequestThrew` (Error, with the exception), 105 `RequestCancelled` (Debug) |

The message type tag is the type's simple name and the tags are otherwise fixed, so cardinality stays low. Error messages are never put on the span, only in the log.

### What it sees depends on where the exception handler sits

`ResultExceptionHandler` turns an exception into a `Failure` carrying an `InternalError`, and it does not log. So what the telemetry behavior records for a throwing handler depends on whether the exception handler is inside or outside it. Cancellation is the same in both cases, because the exception handler lets it through:

| Registration | Invalid message | Handler throws | Caller cancels |
|--------------|-----------------|----------------|----------------|
| Telemetry first, then `AddDarkPeakMediatorBehaviors()` (exception handler inside) | A failed result. The span has status `Error` and `error.type` = `ValidationError`; the log is a Warning. | A failed result holding an `InternalError`. The span has `error.type` = `InternalError`; the log is a Warning that carries the exception message but no exception and no stack trace, because the handler swallowed it. | The `OperationCanceledException` passes through the exception handler and reaches the behavior, which records it as cancelled (below) and rethrows it to the caller. |
| No exception handler inside the telemetry behavior (not registered, or registered outside it) | The same failed result. | The exception reaches the behavior. The span has status `Error` and `error.type` = the exception type name; the log is an Error with the exception attached; the exception is rethrown unchanged (an outer exception handler then converts it for the caller). | The same: recorded as cancelled and rethrown. An outer exception handler lets it through too. |

So the exception is not invisible with the default registration: it shows up as an `InternalError` failure with the exception type and message in the `InternalError`. What is lost is the stack trace. To keep the stack trace in the logs and still return a `Result`, put the exception handler outside the telemetry behavior and register the three behaviors yourself:

```csharp
builder.Services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultExceptionHandler<,>));
builder.Services.AddDarkPeakMediatorTelemetry();
builder.Services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultValidationBehavior<,>));
```

A request that is cancelled (an `OperationCanceledException` while the cancellation token is cancelled) is not an error, with either registration: the span status stays unset, `error.type` is `OperationCanceledException`, the duration is recorded with that `error.type`, it is logged at Debug (105), and the exception is rethrown to the caller. An `OperationCanceledException` thrown while the token was not cancelled is an ordinary exception: with the exception handler inside, the behavior sees a `Failure` holding an `InternalError` (Warning 103); without it, the behavior records the exception as an error (Error 104) and rethrows it.

When nothing listens to the span or the histogram and no logger is enabled at the Warning level, the behavior passes the message straight to the next step. A logger that is enabled at Warning keeps it on the measured path so failures can be logged, which still allocates nothing on a successful request without listeners. See [Telemetry](telemetry.md#cost-when-nothing-is-listening) for the measurements.

## Sending Messages

`SenderExtensions` provides typed `SendResult` overloads on `ISender`:

```csharp
using DarkPeak.Functional;
using DarkPeak.Functional.Mediator;
using Mediator;

public class OrderEndpoints
{
    private readonly ISender _sender;

    public OrderEndpoints(ISender sender) => _sender = sender;

    public async Task HandleAsync(Guid orderId)
    {
        // Command with return value
        Result<Order, Error> created = await _sender.SendResult(new CreateOrder("Widget", 5));

        // Command with no return value
        Result<Unit, Error> archived = await _sender.SendResult(new ArchiveOrder(orderId));

        // Query
        Result<Order, Error> found = await _sender.SendResult(new GetOrderById(orderId));

        // With cancellation token
        using var cts = new CancellationTokenSource();
        var result = await _sender.SendResult(new GetOrderById(orderId), cts.Token);
    }
}
```

## Full Example

A complete minimal API with a validated command, handler, DI setup, and endpoint:

```csharp
using System.Diagnostics.CodeAnalysis;
using DarkPeak.Functional;
using DarkPeak.Functional.AspNet;
using DarkPeak.Functional.Mediator;
using Mediator;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMediator();
builder.Services.AddDarkPeakMediatorBehaviors();

var app = builder.Build();

app.MapPost("/orders", async (CreateOrderRequest request, ISender sender) =>
    (await sender.SendResult(
        new CreateOrder(request.Product, request.Quantity)))
        .ToCreatedResult(order => $"/orders/{order.Id}"));

app.Run();
```

### Messages

```csharp
public record CreateOrderRequest(string Product, int Quantity);

public record CreateOrder(string Product, int Quantity) : IResultCommand<Order>, IValidate
{
    public bool IsValid([NotNullWhen(false)] out ValidationError? error)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(Product))
            errors["product"] = ["Product is required"];

        if (Quantity <= 0)
            errors["quantity"] = ["Quantity must be greater than zero"];

        if (errors.Count > 0)
        {
            error = new ValidationError
            {
                Message = "Invalid order",
                Errors = errors
            };
            return false;
        }

        error = null;
        return true;
    }
}

public record Order(Guid Id, string Product, int Quantity);
```

### Handler

```csharp
public sealed class CreateOrderHandler : ICommandHandler<CreateOrder, Result<Order, Error>>
{
    public ValueTask<Result<Order, Error>> Handle(
        CreateOrder command, CancellationToken cancellationToken)
    {
        var order = new Order(Guid.NewGuid(), command.Product, command.Quantity);
        return new ValueTask<Result<Order, Error>>(Result.Success<Order, Error>(order));
    }
}
```

### HTTP Responses

**Success — 201 Created:**

```http
POST /orders
Content-Type: application/json

{ "product": "Widget", "quantity": 5 }
```

```http
HTTP/1.1 201 Created
Location: /orders/3fa85f64-5717-4562-b3fc-2c963f66afa6

{
  "id": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "product": "Widget",
  "quantity": 5
}
```

**Validation Failure — 422 Unprocessable Entity:**

```http
POST /orders
Content-Type: application/json

{ "product": "", "quantity": -1 }
```

```http
HTTP/1.1 422 Unprocessable Entity

{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "errors": {
    "product": ["Product is required"],
    "quantity": ["Quantity must be greater than zero"]
  }
}
```

**Unhandled Exception — 500 Internal Server Error:**

If the handler throws, `ResultExceptionHandler` converts it to an `InternalError`, which the AspNet extensions map to a `500` ProblemDetails response.

## API Reference

| Type | Kind | Description |
|------|------|-------------|
| `IResultCommand<T>` | Interface | Command returning `Result<T, Error>` |
| `IResultCommand` | Interface | Command returning `Result<Unit, Error>` |
| `IResultQuery<T>` | Interface | Query returning `Result<T, Error>` |
| `IResultRequest<T>` | Interface | Request returning `Result<T, Error>` |
| `IResultRequest` | Interface | Request returning `Result<Unit, Error>` |
| `IValidate` | Interface | Self-validating message contract with `IsValid(out ValidationError?)` |
| `ResultValidationBehavior<TMessage, TResponse>` | Pipeline Behavior | Auto-validates messages implementing `IValidate` before handler execution; `TResponse` is a `Result<T, Error>` |
| `ResultExceptionHandler<TMessage, TResponse>` | Exception Handler | Converts unhandled exceptions to `Failure` with `InternalError`, except the caller's cancellation, which propagates; `TResponse` is a `Result<T, Error>` |
| `ResultTelemetryBehavior<TMessage, TResponse>` | Pipeline Behavior | Adds a `mediator.request` span, a duration histogram and logging to messages that return a `Result<T, Error>` |
| `ServiceCollectionExtensions.AddDarkPeakMediatorBehaviors()` | Extension Method | Registers both pipeline behaviors in correct order |
| `ServiceCollectionExtensions.AddDarkPeakMediatorTelemetry()` | Extension Method | Registers the telemetry behavior; call it before `AddDarkPeakMediatorBehaviors()` so it is outermost |
| `IFailable<TSelf, TError>` (core, namespace `DarkPeak.Functional`) | Interface | Implemented by `Result<T, TError>`; lets the behaviors above be open generic and apply only to results |
| `SenderExtensions.SendResult()` | Extension Method | Typed overloads on `ISender` for sending `IResultCommand`, `IResultQuery`, and `IResultRequest` |
