using System.Net.Http.Headers;
using System.Text.Json;
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Http;
using HttpRequestError = DarkPeak.Functional.Http.HttpRequestError;

namespace Examples.Http;

public sealed record Product(string Id, string Name, decimal Price);

public sealed record NewProduct(string Name, decimal Price);

public sealed record Stock(string ProductId, int Available);

public sealed record Listing(Product Product, Stock Stock);

public sealed class CatalogClient(HttpClient http)
{
    // The helpers fall back to JsonSerializerOptions.Default, which is case-sensitive: camelCase JSON then
    // deserializes into records full of default values without any error. Pass web options explicitly.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<Result<Product, Error>> GetProductAsync(string id, CancellationToken cancellationToken) =>
        http.GetResultAsync<Product>($"/products/{id}", Json, cancellationToken);

    public Task<Result<Stock, Error>> GetStockAsync(string id, CancellationToken cancellationToken) =>
        http.GetResultAsync<Stock>($"/stock/{id}", Json, cancellationToken);

    // The configure callback sets per-request headers; SendResultAsync has no configure overload.
    public Task<Result<Product, Error>> CreateProductAsync(
        NewProduct product, string token, CancellationToken cancellationToken) =>
        http.PostResultAsync<Product>(
            "/products",
            product,
            request => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token),
            Json,
            cancellationToken);

    public Task<Result<Unit, Error>> DeleteProductAsync(string id, CancellationToken cancellationToken) =>
        http.DeleteResultAsync($"/products/{id}", cancellationToken);

    public Task<Result<byte[], Error>> DownloadImageAsync(string id, CancellationToken cancellationToken) =>
        http.GetBytesResultAsync($"/products/{id}/image", cancellationToken);

    // Join runs both requests concurrently and returns the first failure in argument order.
    public Task<Result<Listing, Error>> GetListingAsync(string id, CancellationToken cancellationToken) =>
        GetProductAsync(id, cancellationToken)
            .Join(GetStockAsync(id, cancellationToken))
            .Map(pair => new Listing(pair.Item1, pair.Item2));
}

public static class CatalogMessages
{
    public static string Describe(Error error) => error switch
    {
        NotFoundError => "No such product",
        UnauthorizedError or ForbiddenError => "Not allowed to use the catalog",
        ExternalServiceError or HttpRequestError => "The catalog is unavailable",
        HttpError http => $"Unexpected status {(int)http.StatusCode}",
        Error other => other.Message,
    };

    public static Task<string> RenderAsync(CatalogClient client, string id, CancellationToken cancellationToken) =>
        client.GetListingAsync(id, cancellationToken)
            .Match(
                listing => $"{listing.Product.Name}: {listing.Stock.Available} in stock",
                Describe);
}
