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
