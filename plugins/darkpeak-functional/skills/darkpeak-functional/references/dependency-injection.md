# Dependency injection and named policies

Use the DependencyInjection package to register named core resilience policies as keyed singletons, bind settings with `IOptions`, validate them when the host starts, and register explicit memoized delegates. Integration registration stays in the corresponding package: Http, Redis and HealthChecks.

Add `DarkPeak.Functional.DependencyInjection` when the application uses Microsoft DI and needs named policies or memoized registrations. It depends on the core package and `Microsoft.Extensions.Options.ConfigurationExtensions`; core remains free of DI and Options dependencies.

| Need | API | Notes |
|---|---|---|
| Register named policies | `AddDarkPeakFunctional(Action<DarkPeakFunctionalOptions>)` | Registers retry, circuit breaker, timeout, bulkhead, rate-limit and composite policies as keyed singletons. |
| Bind settings | `AddDarkPeakFunctional(IConfiguration, sectionName = "DarkPeakFunctional")` | Uses options binding and validates settings and composite references at host startup. |
| Configure one policy | `AddRetryPolicy`, `AddCircuitBreaker`, `AddTimeoutPolicy`, `AddBulkheadPolicy`, `AddRateLimitPolicy`, `AddResiliencePolicy` | Add named options fluently to `DarkPeakFunctionalOptions`. |
| Resolve named policies | `GetRequiredKeyedService<T>(name)` | Each registered policy is one singleton per name and service provider. Composite policies reuse their named policy instances, so breaker and rate-limit state is shared. |
| Register an HTTP typed client | `AddFunctionalHttpClient<TClient>` or `AddFunctionalHttpClient<TService, TImplementation>` | In `DarkPeak.Functional.Http`. Optionally pass `retryPolicyName` and `circuitBreakerName`. |
| Register Redis cache providers | `AddFunctionalRedisCache` | In `DarkPeak.Functional.Redis`; accepts an options callback or configuration section. Registers one multiplexer and an open-generic `ICacheProvider<TKey, TValue>`. |
| Check named breakers | `AddDarkPeakFunctionalChecks` | In `DarkPeak.Functional.HealthChecks`; adds one aggregate health check reporting the worst breaker state. |
| Register a memoized delegate | `AddMemoizedFunction<TKey, TValue>` | Keyed singleton `Func<TKey, Task<TValue>>`, using `Memoize.FuncAsync`. |
| Cache only successful results | `AddMemoizedResultFunction<TKey, TValue>` | Keyed singleton `Func<TKey, Task<Result<TValue, Error>>>`, using `MemoizeResult.FuncAsync`. |
| Decorate a registered service | `AddMemoizedDecorator<TService, TDecorator>` | Wraps the last unkeyed registration with a typed factory and preserves its lifetime; no runtime proxy. |

```csharp
    public static IServiceCollection ConfigurePolicies(IServiceCollection services)
    {
        services.AddDarkPeakFunctional(options =>
        {
            options.AddRetryPolicy("outbound", retry => retry.MaxAttempts = 3);
            options.AddCircuitBreaker("payments", breaker => breaker.FailureThreshold = 5);
            options.AddResiliencePolicy("payment-client", policy =>
            {
                policy.RetryPolicy = "outbound";
                policy.CircuitBreaker = "payments";
            });
        });

        return services;
    }
```

```csharp
    public static IServiceCollection BindPolicies(IServiceCollection services, IConfiguration configuration) =>
        services.AddDarkPeakFunctional(configuration);
```

```csharp
    public static IServiceCollection AddOrderClient(IServiceCollection services)
    {
        services.AddFunctionalHttpClient<IOrderGateway, OrderGatewayClient>(
                "orders",
                retryPolicyName: "outbound",
                circuitBreakerName: "payments")
            .ConfigureHttpClient(client => client.BaseAddress = new Uri("https://orders.example"));
        return services;
    }
```

The HTTP handler retries only bodyless GET, HEAD and OPTIONS requests. It retries transport failures and 5xx responses; exhausted 5xx responses preserve the last response for existing `HttpClientExtensions` error mapping. The breaker wraps every method and counts transport failures and 5xx responses. Retry and breaker policy names are resolved at host startup.

```csharp
    public static IServiceCollection AddRedis(IServiceCollection services, IConfiguration configuration) =>
        services.AddFunctionalRedisCache(configuration);
```

The Redis configuration default section is `DarkPeakFunctional:Redis`. `ConnectionString` is required; `KeyPrefix` defaults to empty and `DefaultTtl` is optional. Startup validates options before the shared multiplexer is first resolved. An explicit expiration in `MemoizeOptions` takes precedence over the Redis default TTL.

```csharp
    public static IServiceCollection AddMemoizedProductLookup(IServiceCollection services) =>
        services.AddMemoizedFunction<int, Product>(
            "product-by-id",
            provider =>
            {
                var catalog = provider.GetRequiredService<IProductCatalog>();
                return id => catalog.FindAsync(id);
            },
            options => options.WithExpiration(TimeSpan.FromMinutes(5)));
```

```csharp
    public static IServiceCollection AddMemoizedProductLookupWithProvider(IServiceCollection services) =>
        services.AddMemoizedFunction<int, Product>(
            "product-by-id-redis",
            provider =>
            {
                var catalog = provider.GetRequiredService<IProductCatalog>();
                return id => catalog.FindAsync(id);
            },
            (provider, options) => options
                .WithCacheProvider(provider.GetRequiredService<ICacheProvider<int, Product>>())
                .WithExpiration(TimeSpan.FromMinutes(5)));
```

```csharp
    public static IServiceCollection AddMemoizedProductResultLookup(IServiceCollection services) =>
        services.AddMemoizedResultFunction<int, Product>(
            "product-result-by-id",
            provider =>
            {
                var catalog = provider.GetRequiredService<IProductCatalog>();
                return id => catalog.FindResultAsync(id);
            });
```

```csharp
    public static IServiceCollection AddMemoizedProductCatalogDecorator(IServiceCollection services) =>
        services.AddMemoizedDecorator<IProductCatalog, MemoizedProductCatalog>(
            (_, inner) => new MemoizedProductCatalog(inner));
```

## Do not hand-roll

- Named mutable policy registries and keyed-singleton setup; use `AddDarkPeakFunctional`.
- Runtime proxies or reflection emit for method caching; explicitly register the function to memoize.
- Retries inside an HTTP handler; use `AddFunctionalHttpClient` with a named retry policy.
- A second Redis multiplexer or custom generic `ICacheProvider` adapter; use `AddFunctionalRedisCache`.

## Gotchas

- Policies are built once and shared by name per service provider. Never create a stateful circuit breaker per request.
- Settings are bindable; callbacks and custom error predicates are not. Configure callbacks in code around the existing policy APIs when needed.
- Memoized registrations are singleton delegates. Their factories must not capture scoped services; use a scoped design when request-scoped state is part of the key or function.
- `AddMemoizedDecorator` wraps only the last unkeyed registration for the service type, and that registration must already exist. Its typed factory receives the original service; keep the decorator lifetime compatible with the original lifetime.
- `AddMemoizedFunction` caches every successful returned value and exception behavior is the existing `Memoize` behavior. Use `AddMemoizedResultFunction` when only successful `Result` values should be cached.
- Redis connection validation is startup-time, but actual network connection occurs when `IConnectionMultiplexer` is resolved.
- `AddDarkPeakFunctionalChecks` reports Healthy for no registered breakers and otherwise reports the worst state: Closed = Healthy, HalfOpen = Degraded, Open = Unhealthy.
- Messaging consumers and outbox dispatchers can set `ResiliencePolicyName`; it is mutually exclusive with the direct `Resilience` instance.

API index: `DarkPeakFunctionalOptions`, `RetryPolicyOptions`, `BackoffPolicyOptions`, `BackoffStrategy`, `CircuitBreakerPolicyOptions`, `TimeoutPolicyOptions`, `BulkheadPolicyOptions`, `RateLimitPolicyOptions`, `RateLimitStrategy`, `ResiliencePolicyOptions`, `DarkPeakFunctionalServiceCollectionExtensions`, `FunctionalHttpClientServiceCollectionExtensions`, `FunctionalRedisCacheOptions`, `FunctionalRedisCacheServiceCollectionExtensions`, `AddDarkPeakFunctional`, `AddRetryPolicy`, `AddCircuitBreaker`, `AddTimeoutPolicy`, `AddBulkheadPolicy`, `AddRateLimitPolicy`, `AddResiliencePolicy`, `AddMemoizedFunction`, `AddMemoizedResultFunction`, `AddMemoizedDecorator`, `AddFunctionalHttpClient`, `WithFunctionalResilience`, `AddFunctionalRedisCache`, `AddDarkPeakFunctionalChecks`, `ResiliencePolicyName`.
