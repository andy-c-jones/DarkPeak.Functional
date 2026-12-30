using System.Diagnostics.CodeAnalysis;
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Mediator;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Unit = DarkPeak.Functional.Unit;

namespace Examples.Mediator;

public sealed record Order(Guid Id, string Product, int Quantity);

public interface IOrderStore
{
    Task<Result<Order, Error>> AddAsync(Order order, CancellationToken cancellationToken);

    Task<Result<Order, Error>> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<Result<Unit, Error>> CancelAsync(Guid id, CancellationToken cancellationToken);
}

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

public sealed class GetOrderHandler(IOrderStore store) : IQueryHandler<GetOrder, Result<Order, Error>>
{
    public ValueTask<Result<Order, Error>> Handle(GetOrder query, CancellationToken cancellationToken) =>
        new(store.FindAsync(query.Id, cancellationToken));
}

public sealed class CancelOrderHandler(IOrderStore store) : ICommandHandler<CancelOrder, Result<Unit, Error>>
{
    public ValueTask<Result<Unit, Error>> Handle(CancelOrder command, CancellationToken cancellationToken) =>
        new(store.CancelAsync(command.Id, cancellationToken));
}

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

public interface IOrderWindow
{
    bool IsOpen { get; }
}

// A custom behavior for every Result<T, Error> message: constrain TResponse to IFailable and build the failure
// with TResponse.Fail, so no cast and no knowledge of T is needed. The container skips it for other messages.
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
