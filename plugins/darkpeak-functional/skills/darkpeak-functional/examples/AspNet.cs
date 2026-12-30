using DarkPeak.Functional;
using DarkPeak.Functional.AspNet;
using DarkPeak.Functional.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Examples.AspNet;

public sealed record CreateOrderRequest(string? Product, int Quantity);

public sealed record NewOrder(string Product, int Quantity);

public sealed record Order(Guid Id, string Product, int Quantity);

public interface IOrderService
{
    Task<Result<Order, Error>> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<Result<Order, Error>> CreateAsync(NewOrder order, CancellationToken cancellationToken);

    Task<Result<Unit, Error>> DeleteAsync(Guid id, CancellationToken cancellationToken);
}

public static class OrderValidation
{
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

    private static Validation<string, ValidationError> RequireProduct(string? product) =>
        string.IsNullOrWhiteSpace(product)
            ? Validation.Invalid<string, ValidationError>(FieldError("product", "Product is required"))
            : Validation.Valid<string, ValidationError>(product);

    private static Validation<int, ValidationError> RequireQuantity(int quantity) =>
        quantity <= 0
            ? Validation.Invalid<int, ValidationError>(FieldError("quantity", "Quantity must be greater than zero"))
            : Validation.Valid<int, ValidationError>(quantity);

    private static ValidationError FieldError(string field, string message) =>
        new() { Message = message, Code = field };
}

public static class OrderEndpoints
{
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

    // For endpoints that shape the response themselves instead of calling ToIResult.
    public static IResult ToProblem(Error error) => error switch
    {
        ValidationError validation => Results.Problem(validation.ToValidationProblemDetails()),
        Error other => Results.Problem(other.ToProblemDetails()),
    };
}
