# Mediator integration

Use when building CQRS with the source-generated [Mediator](https://github.com/martinothamar/Mediator) library and every handler returns `Result<T, Error>`. Adds short message interfaces, typed `SendResult`, and pipeline behaviors for validation and exception handling.

Add: `dotnet add package DarkPeak.Functional.Mediator`

This package references only `Mediator.Abstractions`. The application also needs the Mediator source generator (NuGet id `Mediator.SourceGenerator`), which provides `AddMediator()`.

| Need | API | Notes |
|---|---|---|
| Command returning a value | `IResultCommand<T>` | `ICommand<Result<T, Error>>`; handler is `ICommandHandler<TCommand, Result<T, Error>>` |
| Command with no value | `IResultCommand` | `ICommand<Result<Unit, Error>>` (`DarkPeak.Functional.Unit`) |
| Query | `IResultQuery<T>` | `IQuery<Result<T, Error>>`; handler is `IQueryHandler<TQuery, Result<T, Error>>` |
| Generic request | `IResultRequest<T>` / `IResultRequest` | `IRequest<Result<T, Error>>` / `IRequest<Result<Unit, Error>>` |
| Send | `SendResult(message, ct)` on `ISender` | Overloads for all five interfaces; returns `ValueTask<Result<T, Error>>` (`Result<Unit, Error>` for the non-generic ones) |
| Self-validating message | `IValidate` | `bool IsValid([NotNullWhen(false)] out ValidationError? error)` |
| Validate before the handler | `ResultValidationBehavior<TMessage, T>` | Applies to messages implementing `IValidate`; an invalid message returns `Failure(error)` without calling the handler |
| Exceptions to failures | `ResultExceptionHandler<TMessage, T>` | Any exception becomes `Failure(InternalError)` with `Message` and `ExceptionType` taken from the exception |
| Register behaviors | Per message: `services.AddSingleton<IPipelineBehavior<TMessage, Result<T, Error>>, ResultExceptionHandler<TMessage, T>>()`, then the same with `ResultValidationBehavior<TMessage, T>` for messages that implement `IValidate` | Registration order is pipeline order: exception handler first (outermost), validation second (innermost). Verified with a real `ServiceProvider`: a validator that throws becomes a `Failure(InternalError)` only in this order. Do not call `AddDarkPeakMediatorBehaviors()` (see Gotchas) |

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

public static class OrderRegistration
{
    // Register the behaviors per message, exception handler first so that it is the outermost one.
    // AddDarkPeakMediatorBehaviors() registers open generics that throw at the first Send.
    public static IServiceCollection AddOrderBehaviors(this IServiceCollection services) =>
        services
            .AddSingleton<IPipelineBehavior<PlaceOrder, Result<Order, Error>>, ResultExceptionHandler<PlaceOrder, Order>>()
            .AddSingleton<IPipelineBehavior<PlaceOrder, Result<Order, Error>>, ResultValidationBehavior<PlaceOrder, Order>>()
            .AddSingleton<IPipelineBehavior<GetOrder, Result<Order, Error>>, ResultExceptionHandler<GetOrder, Order>>()
            .AddSingleton<IPipelineBehavior<CancelOrder, Result<Unit, Error>>, ResultExceptionHandler<CancelOrder, Unit>>();
}
```

## Do not hand-roll

- Writing `ICommand<Result<Order, Error>>` by hand; implement `IResultCommand<Order>`.
- Calling `sender.Send(...)` and unwrapping or casting the result; use `SendResult`.
- Validation `if` blocks at the top of every handler; implement `IValidate` and register `ResultValidationBehavior` for that message.
- try/catch in every handler to turn exceptions into failures; register `ResultExceptionHandler` for each message.
- A custom pipeline behavior that wraps results; the two shipped behaviors already do it.

## Gotchas

- `AddDarkPeakMediatorBehaviors()` is broken in the current release: it registers open-generic `IPipelineBehavior<,>` against `ResultExceptionHandler<,>` and `ResultValidationBehavior<,>`, but those classes implement `IPipelineBehavior<TMessage, Result<T, Error>>`, and the container closes open generics by position. `BuildServiceProvider` (even with `ValidateOnBuild`) and resolving `ISender` succeed, and the first `ISender.Send` throws `ArgumentException: Implementation type 'ResultExceptionHandler`2[...]' can't be converted to service type 'IPipelineBehavior`2[...]'`. A library fix is planned; until it ships, never call it and register per message as above. Passing the open generics through `AddMediator(options => options.PipelineBehaviors = ...)` fails the same way.
- `Unit` is ambiguous when both `DarkPeak.Functional` and `Mediator` are imported (both define `Unit`). Add `using Unit = DarkPeak.Functional.Unit;`.
- `SendResult` returns `ValueTask`; call `.AsTask()` before using the Task-chaining extensions (`Map`, `Bind`, `BindAsync`, `Match`, `Join`).
- Registering the behaviors does not add Mediator itself. Call the generated `AddMediator()` yourself.
- Order matters: register `ResultExceptionHandler` before `ResultValidationBehavior` for a message. In the reverse order an exception thrown from `IsValid` escapes as an exception instead of becoming a `Failure`.
- `ResultExceptionHandler` turns the exception into `InternalError` (`Message` = exception message, `ExceptionType` = exception type name) and drops the stack trace. Return expected failures from the handler as `Failure` values instead of throwing.
- `ResultValidationBehavior<TMessage, T>` is constrained to `TMessage : IValidate`, so it does not compile for a message that lacks `IValidate`; implement `IValidate` on every message that needs validation.
- Inside a namespace that itself ends in `.Mediator`, put `using Mediator;` above the namespace declaration so the name resolves to the library.

API index: `IResultCommand`, `IResultQuery`, `IResultRequest`, `IValidate`, `ResultValidationBehavior`, `ResultExceptionHandler`, `SenderExtensions`, `ServiceCollectionExtensions`, `SendResult`, `AddDarkPeakMediatorBehaviors`, `IsValid`, `Handle`
