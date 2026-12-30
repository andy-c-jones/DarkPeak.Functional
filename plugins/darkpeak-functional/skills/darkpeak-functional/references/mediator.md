# Mediator integration

Use when building CQRS with the source-generated [Mediator](https://github.com/martinothamar/Mediator) library and every handler returns `Result<T, Error>`. Adds short message interfaces, typed `SendResult`, and pipeline behaviors for validation, exception handling and telemetry (a span, a duration histogram and logs).

Add: `dotnet add package DarkPeak.Functional.Mediator`

This package references only `Mediator.Abstractions`. The application also needs the Mediator source generator (NuGet id `Mediator.SourceGenerator`), which provides `AddMediator()`. The package neither references nor needs `DarkPeak.Functional.Logging` or OpenTelemetry.

| Need | API | Notes |
|---|---|---|
| Command returning a value | `IResultCommand<T>` | `ICommand<Result<T, Error>>`; handler is `ICommandHandler<TCommand, Result<T, Error>>` |
| Command with no value | `IResultCommand` | `ICommand<Result<Unit, Error>>` (`DarkPeak.Functional.Unit`) |
| Query | `IResultQuery<T>` | `IQuery<Result<T, Error>>`; handler is `IQueryHandler<TQuery, Result<T, Error>>` |
| Generic request | `IResultRequest<T>` / `IResultRequest` | `IRequest<Result<T, Error>>` / `IRequest<Result<Unit, Error>>` |
| Send | `SendResult(message, ct)` on `ISender` | Overloads for all five interfaces; returns `ValueTask<Result<T, Error>>` (`Result<Unit, Error>` for the non-generic ones) |
| Self-validating message | `IValidate` | `bool IsValid([NotNullWhen(false)] out ValidationError? error)` |
| Validate before the handler | `ResultValidationBehavior<TMessage, TResponse>` | Applies to messages implementing `IValidate`; an invalid message returns `Failure(error)` without calling the handler. `TResponse` is the whole `Result<T, Error>` |
| Exceptions to failures | `ResultExceptionHandler<TMessage, TResponse>` | Any exception becomes `Failure(InternalError)` with `Message` and `ExceptionType` taken from the exception; the stack trace is dropped. Except the caller's cancellation: an `OperationCanceledException` while the request's token is cancelled is rethrown unchanged (one with an uncancelled token is still converted) |
| Trace, measure and log requests | `ResultTelemetryBehavior<TMessage, TResponse>` | A `mediator.request` span, the `darkpeak.functional.mediator.request.duration` histogram and logs (category `DarkPeak.Functional.Mediator`, event IDs 101 to 105). Uses the `ILoggerFactory` from the container when there is one. See Telemetry below |
| Register behaviors | `services.AddDarkPeakMediatorTelemetry()` then `services.AddDarkPeakMediatorBehaviors()`, after `AddMediator()` | Each call registers an open generic. The container closes it for every message that returns `Result<T, Error>` and skips every other message, so no per-message registration is needed. Registration order is pipeline order, outermost first: telemetry, then exception handler, then validation |
| Custom behavior for every result | `TResponse : IFailable<TResponse, Error>` and `TResponse.Fail(error)` | `IFailable<TSelf, TError>` (core, implemented by `Result<T, TError>`) lets one open-generic behavior short-circuit with a failure without knowing `T`. `TryGetError` reads a failure without throwing |

Handlers have the shape `ValueTask<Result<T, Error>> Handle(TMessage message, CancellationToken cancellationToken)`. Wrap a `Task` with `new ValueTask<...>(task)`.

```csharp
public sealed record PlaceOrder(string Product, int Quantity) : IResultCommand<Order>, IValidate
{
    public bool IsValid([NotNullWhen(false)] out ValidationError? error)
    {
        var problems = new[]
            {
                (Field: "product", Message: "Product is required", Failed: string.IsNullOrWhiteSpace(Product)),
                (Field: "quantity", Message: "Quantity must be greater than zero", Failed: Quantity <= 0),
            }
            .Where(check => check.Failed)
            .ToArray();

        error = problems.Length == 0
            ? null
            : new ValidationError
            {
                Message = "Invalid order",
                Errors = problems.ToDictionary(problem => problem.Field, problem => new[] { problem.Message }),
            };

        return error is null;
    }
}

public sealed record GetOrder(Guid Id) : IResultQuery<Order>;

public sealed record CancelOrder(Guid Id) : IResultCommand;

public sealed class PlaceOrderHandler(IOrderStore store) : ICommandHandler<PlaceOrder, Result<Order, Error>>
{
    public ValueTask<Result<Order, Error>> Handle(PlaceOrder command, CancellationToken cancellationToken) =>
        new(store.AddAsync(new Order(Guid.NewGuid(), command.Product, command.Quantity), cancellationToken));
}
```

```csharp
public sealed class OrderService(ISender sender)
{
    public ValueTask<Result<Order, Error>> PlaceAsync(string product, int quantity, CancellationToken cancellationToken) =>
        sender.SendResult(new PlaceOrder(product, quantity), cancellationToken);

    public ValueTask<Result<Order, Error>> GetAsync(Guid id, CancellationToken cancellationToken) =>
        sender.SendResult(new GetOrder(id), cancellationToken);

    // ValueTask has no chaining extensions; AsTask() gives access to the Task-based ones.
    public Task<Result<Order, Error>> PlaceThenGetAsync(PlaceOrder command, CancellationToken cancellationToken) =>
        sender.SendResult(command, cancellationToken)
            .AsTask()
            .BindAsync(order => GetAsync(order.Id, cancellationToken).AsTask());

    public Task<Result<Unit, Error>> CancelAsync(Guid id, CancellationToken cancellationToken) =>
        sender.SendResult(new CancelOrder(id), cancellationToken).AsTask();
}
```

Registration, with the real example code. Call `AddMediator()` first, then these:

```csharp
public static class OrderRegistration
{
    // Call AddMediator() first. Each behavior is one open-generic registration that the container closes for every
    // message returning Result<T, Error> and skips for every other message. Behaviors run in registration order,
    // outermost first, so telemetry is registered first to span the exception handler and validation.
    public static IServiceCollection AddOrderPipeline(this IServiceCollection services) =>
        services
            .AddDarkPeakMediatorTelemetry()
            .AddDarkPeakMediatorBehaviors();

    // With the exception handler outside the telemetry behavior, telemetry sees the exception itself (and logs its
    // stack trace) before the handler turns it into Failure(InternalError) for the caller.
    public static IServiceCollection AddOrderPipelineWithStackTraces(this IServiceCollection services) =>
        services
            .AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultExceptionHandler<,>))
            .AddDarkPeakMediatorTelemetry()
            .AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultValidationBehavior<,>));

    // Custom behaviors register the same way; this one sits outside everything else.
    public static IServiceCollection AddOrderWindow(this IServiceCollection services) =>
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(RejectWhenClosed<,>));

    // The behaviors can also be registered for a single message. The second type argument is the whole Result.
    public static IServiceCollection AddPlaceOrderBehaviors(this IServiceCollection services) =>
        services
            .AddSingleton<IPipelineBehavior<PlaceOrder, Result<Order, Error>>, ResultExceptionHandler<PlaceOrder, Result<Order, Error>>>()
            .AddSingleton<IPipelineBehavior<PlaceOrder, Result<Order, Error>>, ResultValidationBehavior<PlaceOrder, Result<Order, Error>>>();
}
```

A custom behavior that applies to every `Result<T, Error>` message:

```csharp
public sealed class RejectWhenClosed<TMessage, TResponse>(IOrderWindow window) : IPipelineBehavior<TMessage, TResponse>
    where TMessage : notnull, IMessage
    where TResponse : IFailable<TResponse, Error>
{
    public ValueTask<TResponse> Handle(
        TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken) =>
        window.IsOpen
            ? next(message, cancellationToken)
            : new ValueTask<TResponse>(TResponse.Fail(new ForbiddenError { Message = "Ordering is closed" }));
}
```

## Telemetry

`ResultTelemetryBehavior` adds, for every message that returns `Result<T, Error>`:

| Signal | Name | Detail |
|---|---|---|
| Span | `mediator.request` | Attribute `darkpeak.functional.mediator.message.type` (message type name). A failed result sets the status to `Error` and `error.type` to the `Error` subtype name, for example `ValidationError` |
| Histogram | `darkpeak.functional.mediator.request.duration` | Unit `s`; tags message type and, for a failure, `error.type` |
| Logs | category `DarkPeak.Functional.Mediator` | 101 started (Debug), 102 succeeded (Debug), 103 failed (Warning, with the error type and message), 104 threw (Error, with the exception), 105 cancelled (Debug) |

It uses the shared meter and activity source named `DarkPeak.Functional`, so `WithDarkPeakFunctional()` from `DarkPeak.Functional.OpenTelemetry` subscribes to it (see [observability](observability.md)).

What it sees depends on where `ResultExceptionHandler` sits, because the handler turns an exception into `Failure(InternalError)` and does not log:

- Telemetry registered before the handler (the default above): a throwing handler arrives as `Failure(InternalError)`. The span has `error.type` = `InternalError` and the log is the Warning 103 carrying the exception message, but no exception object or stack trace. An invalid message arrives as `Failure(ValidationError)`.
- No handler inside the telemetry behavior (not registered, or registered outside it as in `AddOrderPipelineWithStackTraces`): the exception reaches the behavior. The span gets `error.type` = the exception type name, the log is the Error 104 with the exception attached, and the exception is rethrown unchanged for any outer handler.
- A cancelled request (`OperationCanceledException` with a cancelled token) is not an error in either case, because the exception handler lets the caller's cancellation through: the span status stays unset, `error.type` is `OperationCanceledException`, it logs 105 at Debug, and the exception is rethrown to the caller.

With no span listener, no enabled histogram and no logger enabled at Warning, the behavior passes straight to the next step and allocates nothing. A logger enabled at Warning keeps it on the measured path so failures can be logged. Measured in a scratch console with nothing listening: handler alone 3.8 ns, idle behavior 5.0 ns, behavior with a Warning logger 10.1 ns, all 0 bytes per call.

## Do not hand-roll

- Writing `ICommand<Result<Order, Error>>` by hand; implement `IResultCommand<Order>`.
- Calling `sender.Send(...)` and unwrapping or casting the result; use `SendResult`.
- Validation `if` blocks at the top of every handler; implement `IValidate` and let `ResultValidationBehavior` run.
- try/catch in every handler to turn exceptions into failures; `ResultExceptionHandler` does it.
- Stopwatches, `ActivitySource` spans or log lines around every `Send`; `ResultTelemetryBehavior` does it once.
- A custom pipeline behavior that casts or reflects over `Result<,>`; constrain `TResponse : IFailable<TResponse, Error>` and call `TResponse.Fail(error)`.

## Gotchas

- Register the helpers after `AddMediator()`; registration order is pipeline order, outermost first. `AddDarkPeakMediatorBehaviors()` puts the exception handler outside validation, so an exception thrown from `IsValid` still becomes `Failure(InternalError)`; registering `ResultValidationBehavior<,>` yourself outside the exception handler lets it escape. Call `AddDarkPeakMediatorTelemetry()` first so it is outermost and sees every outcome. Called after `AddDarkPeakMediatorBehaviors()` it is innermost: it records a handler exception as thrown (`error.type` is the exception type) and never sees an invalid message, because validation answers it first.
- The behaviors apply only to `Result<T, Error>`. A message that returns anything else, or a `Result<T, TError>` with a narrower `TError`, is skipped by the container, not an error.
- `ResultExceptionHandler<TMessage, TResponse>` and `ResultValidationBehavior<TMessage, TResponse>` take the whole response type (`Result<Order, Error>`) as the second type argument, not the success type. Only the per-message form needs you to spell it out.
- `Unit` is ambiguous when both `DarkPeak.Functional` and `Mediator` are imported (both define `Unit`). Add `using Unit = DarkPeak.Functional.Unit;`.
- `SendResult` returns `ValueTask`; call `.AsTask()` before using the Task-chaining extensions (`Map`, `Bind`, `BindAsync`, `Match`, `Join`).
- `ResultExceptionHandler` drops the stack trace. Return expected failures from the handler as `Failure` values instead of throwing.
- `ResultValidationBehavior<TMessage, TResponse>` is constrained to `TMessage : IValidate`; implement `IValidate` on every message that needs validation. Messages without it skip the behavior.
- Inside a namespace that itself ends in `.Mediator`, put `using Mediator;` above the namespace declaration so the name resolves to the library.

API index: `IResultCommand`, `IResultQuery`, `IResultRequest`, `IValidate`, `ResultValidationBehavior`, `ResultExceptionHandler`, `ResultTelemetryBehavior`, `SenderExtensions`, `ServiceCollectionExtensions`, `SendResult`, `AddDarkPeakMediatorBehaviors`, `AddDarkPeakMediatorTelemetry`, `IFailable`, `Fail`, `TryGetError`, `IsValid`, `Handle`
