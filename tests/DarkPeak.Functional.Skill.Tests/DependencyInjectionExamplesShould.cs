using DarkPeak.Functional;
using DarkPeak.Functional.DependencyInjection;
using Examples.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Skill.Tests;

public sealed class DependencyInjectionExamplesShould
{
    [Test]
    public async Task Resolve_example_registrations_through_a_validated_container()
    {
        var services = new ServiceCollection()
            .AddSingleton<IProductCatalog, TestProductCatalog>();
        DependencyInjectionExamples.ConfigurePolicies(services);
        DependencyInjectionExamples.AddOrderClient(services);
        DependencyInjectionExamples.AddMemoizedProductLookup(services);
        DependencyInjectionExamples.AddMemoizedProductResultLookup(services);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        var breaker = provider.GetRequiredKeyedService<CircuitBreakerPolicy>("payments");
        var composite = provider.GetRequiredKeyedService<ResiliencePolicy<Error>>("payment-client");
        var client = provider.GetRequiredService<IOrderGateway>();
        var product = await provider.GetRequiredKeyedService<Func<int, Task<Product>>>("product-by-id")(42);
        var result = await provider.GetRequiredKeyedService<Func<int, Task<Result<Product, Error>>>>("product-result-by-id")(42);

        await Assert.That(breaker).IsNotNull();
        await Assert.That(composite).IsNotNull();
        await Assert.That(client).IsTypeOf<OrderGatewayClient>();
        await Assert.That(product).IsEqualTo(new Product(42, "Product 42"));
        await Assert.That(result is Success<Product, Error>(var value) && value == new Product(42, "Product 42")).IsTrue();
    }

    [Test]
    public async Task Apply_the_explicit_memoized_decorator_to_a_registered_service()
    {
        var catalog = new TestProductCatalog();
        var services = new ServiceCollection().AddSingleton<IProductCatalog>(catalog);
        DependencyInjectionExamples.AddMemoizedProductCatalogDecorator(services);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        var decorated = provider.GetRequiredService<IProductCatalog>();

        await decorated.FindAsync(42);
        await decorated.FindAsync(42);

        await Assert.That(decorated).IsTypeOf<MemoizedProductCatalog>();
        await Assert.That(catalog.FindCalls).IsEqualTo(1);
    }

    private sealed class TestProductCatalog : IProductCatalog
    {
        public int FindCalls { get; private set; }

        public Task<Product> FindAsync(int id) =>
            CountedFindAsync(id);

        private Task<Product> CountedFindAsync(int id)
        {
            FindCalls++;
            return Task.FromResult(new Product(id, $"Product {id}"));
        }

        public Task<Result<Product, Error>> FindResultAsync(int id) =>
            Task.FromResult(Result.Success<Product, Error>(new Product(id, $"Product {id}")));
    }
}
