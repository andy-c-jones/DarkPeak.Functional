# Health checks

Use when you expose readiness or liveness endpoints for resilience policies or cache providers from DarkPeak.Functional. Adds `IHealthCheck` implementations and `IHealthChecksBuilder` extensions.

Add: `dotnet add package DarkPeak.Functional.HealthChecks`

| Need | API | Notes |
|---|---|---|
| Report a circuit breaker | `AddCircuitBreakerHealthCheck(name, breaker, tags)` | `tags` is `IEnumerable<string>? = null`. Closed is Healthy, HalfOpen is Degraded, Open is Unhealthy |
| Probe a cache | `AddCacheProviderHealthCheck<TKey, TValue>(name, cache, probeKey, tags)` | Calls `cache.GetAsync(probeKey)`; a miss (`None`) still means Healthy |
| Use without the builder | `CircuitBreakerHealthCheck`, `CacheProviderHealthCheck<TKey, TValue>` | `IHealthCheck` classes; constructors take `(CircuitBreakerPolicy)` and `(ICacheProvider<TKey, TValue>, TKey probeKey)` |
| Read breaker state yourself | `CircuitBreakerPolicy.GetSnapshot()` | `CircuitBreakerSnapshot` (core): `State`, `ConsecutiveFailures`, `LastFailureTime`, `ResetTimeout` |
| Split readiness and liveness | `tags: ["ready"]` plus `HealthCheckOptions.Predicate` | Filter with `check.Tags.Contains("ready")` in `MapHealthChecks` |

Both `Add*` methods register with `failureStatus: HealthStatus.Unhealthy` and return the `IHealthChecksBuilder`, so they chain; use `.Services` at the end to get back to the `IServiceCollection`.

Circuit breaker health data: `state` (string) and `failureCount` always; `resetTime` (ISO 8601 string, `LastFailureTime + ResetTimeout`) only when the breaker is Open and a failure time is known.

```csharp
public static CircuitBreakerPolicy PaymentGateway() =>
    CircuitBreaker
        .WithFailureThreshold(5)
        .WithResetTimeout(TimeSpan.FromSeconds(30))
        .WithBreakWhen(error => error is ExternalServiceError or TimeoutError);

public static BreakerStatus StatusOf(CircuitBreakerPolicy breaker) =>
    BreakerStatus.From(breaker.GetSnapshot());
```

```csharp
// The "ready" tag separates readiness probes from liveness probes.
public static IServiceCollection AddResilienceHealthChecks(
    this IServiceCollection services,
    CircuitBreakerPolicy paymentBreaker,
    ICacheProvider<string, string> cache) =>
    services
        .AddHealthChecks()
        .AddCircuitBreakerHealthCheck("payment-gateway", paymentBreaker, tags: ["ready"])
        .AddCacheProviderHealthCheck("redis-cache", cache, "__health", tags: ["ready"])
        .Services;

public static IEndpointRouteBuilder MapProbes(this IEndpointRouteBuilder routes)
{
    routes.MapHealthChecks(
        "/health/live",
        new HealthCheckOptions { Predicate = check => !check.Tags.Contains("ready") });

    routes.MapHealthChecks(
        "/health/ready",
        new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

    return routes;
}
```

## Do not hand-roll

- A custom `IHealthCheck` that reads breaker state and maps it to a status; use `AddCircuitBreakerHealthCheck`.
- A custom `IHealthCheck` that pings the cache in try/catch; use `AddCacheProviderHealthCheck`.
- A hand-built `/health` JSON endpoint; use `MapHealthChecks` with a `Predicate` over tags.
- A `switch` over `CircuitBreakerState` to build a status string; use `snapshot.State.ToString()`.

## Gotchas

- `AddHealthChecks()` (from `Microsoft.Extensions.DependencyInjection`) returns the `IHealthChecksBuilder` these extensions hang off. `MapHealthChecks` and `HealthCheckOptions` need `using Microsoft.AspNetCore.Builder;`, `Microsoft.AspNetCore.Diagnostics.HealthChecks;` and `Microsoft.AspNetCore.Routing;`.
- The cache probe treats any exception as Unhealthy, except `OperationCanceledException`, which propagates. `ICacheProvider.GetAsync` takes no token, so the probe ignores the health check's `CancellationToken`.
- The probe key is passed to `GetAsync` as-is. It does not need to exist, but it goes through the provider's key formatting (for `RedisCacheProvider`, the prefix is added).
- `GetSnapshot()` reads state without calling the breaker, and reports HalfOpen once `ResetTimeout` has elapsed since the last failure, even before any call arrives. The health check never resets or probes the breaker.
- Both checks take the policy or provider instance you register; pass the same singleton the application uses, not a new one.

API index: `CircuitBreakerHealthCheck`, `CacheProviderHealthCheck`, `HealthChecksBuilderExtensions`, `AddCircuitBreakerHealthCheck`, `AddCacheProviderHealthCheck`, `CheckHealthAsync`
