# Dependency Injection

`DarkPeak.Functional.DependencyInjection` registers named resilience policies as keyed singletons, binds and validates policy settings with `IOptions`, and registers explicit memoized delegates. Integration-specific setup remains in its owning package: `DarkPeak.Functional.Http`, `DarkPeak.Functional.Redis` and `DarkPeak.Functional.HealthChecks`.

## Named policies

Register settings from code:

```csharp
services.AddDarkPeakFunctional(options =>
{
    options.AddRetryPolicy("outbound", retry =>
    {
        retry.MaxAttempts = 3;
        retry.Backoff = new BackoffPolicyOptions
        {
            Strategy = BackoffStrategy.Exponential,
            InitialDelay = TimeSpan.FromMilliseconds(200),
            MaxDelay = TimeSpan.FromSeconds(5),
        };
    });
    options.AddCircuitBreaker("payments", breaker =>
    {
        breaker.FailureThreshold = 5;
        breaker.ResetTimeout = TimeSpan.FromMinutes(1);
    });
    options.AddResiliencePolicy("payment-client", policy =>
    {
        policy.RetryPolicy = "outbound";
        policy.CircuitBreaker = "payments";
    });
});
```

Or bind the `DarkPeakFunctional` section from `IConfiguration`:

```json
{
  "DarkPeakFunctional": {
    "RetryPolicies": {
      "outbound": {
        "MaxAttempts": 3,
        "Backoff": {
          "Strategy": "Exponential",
          "InitialDelay": "00:00:00.2000000",
          "Multiplier": 2,
          "MaxDelay": "00:00:05"
        }
      }
    },
    "CircuitBreakers": {
      "payments": {
        "FailureThreshold": 5,
        "ResetTimeout": "00:01:00"
      }
    },
    "ResiliencePolicies": {
      "payment-client": {
        "RetryPolicy": "outbound",
        "CircuitBreaker": "payments"
      }
    }
  }
}
```

```csharp
services.AddDarkPeakFunctional(configuration);
```

Both overloads expose the resulting settings through `IOptions<DarkPeakFunctionalOptions>`, run validation at host startup, and eagerly build every registered policy before the host starts. Invalid values or references to an unregistered policy fail startup with an options validation or registration error, not on the first request. The `IConfiguration` overload accepts a section name as its optional second argument.

Policies are resolved by key, for example `GetRequiredKeyedService<CircuitBreakerPolicy>("payments")` and `GetRequiredKeyedService<ResiliencePolicy<Error>>("payment-client")`. Each named breaker is a singleton within its service provider; every composite that names that breaker uses the same state tracker. A named rate-limit policy is also a singleton and is disposed with the service provider.

The options types describe bindable settings. They cover retry attempts and backoff (including an optional per-attempt timeout), circuit breaker thresholds, overall timeouts, bulkhead limits, fixed/sliding/token-bucket rate limits with optional FIFO queueing, and composite policy references. They intentionally do not bind delegates such as retry predicates, error factories, or callbacks.

## HTTP clients

The Http package adds `AddFunctionalHttpClient<TClient>` and `AddFunctionalHttpClient<TService, TImplementation>`. Configure `HttpClient` with the returned `IHttpClientBuilder`, then name the policies to apply:

```csharp
services.AddFunctionalHttpClient<IOrderGateway, OrderGatewayClient>(
        "orders",
        retryPolicyName: "outbound",
        circuitBreakerName: "payments")
    .ConfigureHttpClient(client => client.BaseAddress = new Uri("https://orders.example"));
```

The handler uses the named singleton policies. It retries only bodyless `GET`, `HEAD` and `OPTIONS` requests, because retrying a request with a body or a non-idempotent method can duplicate work. It retries transport failures and 5xx responses; exhausted 5xx responses are returned unchanged for the existing `HttpClientExtensions` status mapping. The circuit breaker protects all methods and counts transport failures and 5xx responses; non-5xx responses are returned to the caller without counting as breaker failures. Missing policy names fail when the host starts.

## Redis cache

`AddFunctionalRedisCache` is in the Redis package and takes either code-based configuration or `IConfiguration` (default section `DarkPeakFunctional:Redis`). It registers a shared `IConnectionMultiplexer` and open-generic `ICacheProvider<TKey, TValue>` for `Memoize` and `MemoizeResult`.

```csharp
services.AddFunctionalRedisCache(options =>
{
    options.ConnectionString = configuration.GetConnectionString("Redis")!;
    options.KeyPrefix = "store:";
    options.DefaultTtl = TimeSpan.FromMinutes(30);
});
```

An empty connection string or non-positive `DefaultTtl` fails host startup. The connection is created when first resolved. `DefaultTtl` is used only when the memoizer passes no expiration; a TTL configured on `MemoizeOptions` takes precedence. The caller still owns Redis availability, credentials and network readiness.

## Memoized functions without proxies

Use the DependencyInjection package's explicit registration methods to register a keyed singleton delegate. The factory can resolve singleton dependencies from the root provider. No runtime proxy or method interception is used:

```csharp
services.AddMemoizedFunction<int, Product>(
    "product-by-id",
    provider =>
    {
        var catalog = provider.GetRequiredService<IProductCatalog>();
        return id => catalog.FindAsync(id);
    },
    options => options.WithExpiration(TimeSpan.FromMinutes(5)));
```

Resolve it by key as `Func<int, Task<Product>>`. `AddMemoizedResultFunction<TKey, TValue>` registers `Func<TKey, Task<Result<TValue, Error>>>` and caches successful results only. The registered function and its dependencies are singletons; do not capture scoped services. Use a scoped memoization design at the application edge when the function depends on request-scoped state.

When a service abstraction should be decorated instead, register its implementation first and provide a typed factory. The last unkeyed registration is retained under a private keyed registration with its original lifetime; the decorator is registered under the normal service type and lifetime. The factory is explicit and can use existing memoization APIs without runtime proxies:

```csharp
services.AddMemoizedDecorator<IProductCatalog, MemoizedProductCatalog>(
    (_, inner) => new MemoizedProductCatalog(inner));
```

The package also provides overloads where the memoization options callback receives the `IServiceProvider`. This lets the delegate resolve an `ICacheProvider<TKey, TValue>` registered by `AddFunctionalRedisCache` and pass it to `MemoizeOptions.WithCacheProvider`, while retaining the explicit keyed function registration.

## Health checks and messaging

`AddDarkPeakFunctionalChecks()` in the HealthChecks package adds one aggregate check for all named circuit breakers. Its status is the worst breaker status (Closed = Healthy, HalfOpen = Degraded, Open = Unhealthy), and its data includes each named breaker state and failure count. Existing `AddCircuitBreakerHealthCheck` remains available for an individually supplied policy.

Messaging consumers and outbox dispatchers can set `ResiliencePolicyName` instead of passing a `ResiliencePolicy<Error>` instance. The runtime resolves that keyed policy when the host starts. Setting both the policy instance and its name is rejected.

## Package boundaries

| Package | Registration surface | Added dependency |
|---|---|---|
| `DarkPeak.Functional.DependencyInjection` | Named policies, options validation, memoized functions | `Microsoft.Extensions.Options.ConfigurationExtensions` 11.x |
| `DarkPeak.Functional.Http` | Typed clients and named resilience handlers | `Microsoft.Extensions.Http` 11.x |
| `DarkPeak.Functional.Redis` | Redis connection and generic cache providers | Options/configuration extensions 11.x; existing Redis SDK |
| `DarkPeak.Functional.HealthChecks` | Aggregate named breaker checks | DependencyInjection package |
| `DarkPeak.Functional.Messaging` | Resolve named policies for consumers and outbox | DependencyInjection package |

Core remains independent of the DI, Options, HTTP and Redis packages. The new registration package does not introduce proxies or reflection-based method interception.

## API index

`DarkPeak.Functional.DependencyInjection`: `DarkPeakFunctionalOptions`, `RetryPolicyOptions`, `BackoffPolicyOptions`, `BackoffStrategy`, `CircuitBreakerPolicyOptions`, `TimeoutPolicyOptions`, `BulkheadPolicyOptions`, `RateLimitPolicyOptions`, `RateLimitStrategy`, `ResiliencePolicyOptions`, `AddDarkPeakFunctional`, `AddMemoizedFunction`, `AddMemoizedResultFunction`, `AddMemoizedDecorator`, `AddRetryPolicy`, `AddCircuitBreaker`, `AddTimeoutPolicy`, `AddBulkheadPolicy`, `AddRateLimitPolicy`, `AddResiliencePolicy`.

Integration APIs: `AddFunctionalHttpClient`, `WithFunctionalResilience`, `FunctionalRedisCacheOptions`, `AddFunctionalRedisCache`, `AddDarkPeakFunctionalChecks`, `ResiliencePolicyName`.
