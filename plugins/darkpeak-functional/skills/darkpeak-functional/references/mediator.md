# Mediator integration

Use when building CQRS with the source-generated [Mediator](https://github.com/martinothamar/Mediator) library and every handler returns `Result<T, Error>`. Adds short message interfaces, typed `SendResult`, and pipeline behaviors for validation and exception handling.

Add: `dotnet add package DarkPeak.Functional.Mediator`

This package references only `Mediator.Abstractions`. The application also needs the Mediator source generator (NuGet id `Mediator.SourceGenerator`), which provides `AddMediator()`; `AddDarkPeakMediatorBehaviors()` does not call it.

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
| Register behaviors | `services.AddDarkPeakMediatorBehaviors()` | Registers both as open-generic singleton `IPipelineBehavior<,>`: exception handler first (outermost), validation after (innermost) |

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
    public static IServiceCollection AddOrderBehaviors(this IServiceCollection services) =>
        services.AddDarkPeakMediatorBehaviors();
}
```

## Do not hand-roll

- Writing `ICommand<Result<Order, Error>>` by hand; implement `IResultCommand<Order>`.
- Calling `sender.Send(...)` and unwrapping or casting the result; use `SendResult`.
- Validation `if` blocks at the top of every handler; implement `IValidate` and register the behaviors.
- try/catch in every handler to turn exceptions into failures; register `AddDarkPeakMediatorBehaviors()`.
- A custom pipeline behavior that wraps results; the two shipped behaviors already do it.

## Gotchas

- `Unit` is ambiguous when both `DarkPeak.Functional` and `Mediator` are imported (both define `Unit`). Add `using Unit = DarkPeak.Functional.Unit;`.
- `SendResult` returns `ValueTask`; call `.AsTask()` before using the Task-chaining extensions (`Map`, `Bind`, `BindAsync`, `Match`, `Join`).
- `AddDarkPeakMediatorBehaviors()` registers the behaviors only. Call the generated `AddMediator()` yourself.
- `ResultExceptionHandler` turns the exception into `InternalError` (`Message` = exception message, `ExceptionType` = exception type name) and drops the stack trace. Return expected failures from the handler as `Failure` values instead of throwing.
- `ResultValidationBehavior` is constrained to `TMessage : IValidate`; implement `IValidate` on every message that needs validation.
- Inside a namespace that itself ends in `.Mediator`, put `using Mediator;` above the namespace declaration so the name resolves to the library.

API index: `IResultCommand`, `IResultQuery`, `IResultRequest`, `IValidate`, `ResultValidationBehavior`, `ResultExceptionHandler`, `SenderExtensions`, `ServiceCollectionExtensions`, `SendResult`, `AddDarkPeakMediatorBehaviors`, `IsValid`, `Handle`
