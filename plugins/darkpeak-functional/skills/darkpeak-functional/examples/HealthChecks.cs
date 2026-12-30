using DarkPeak.Functional;
using DarkPeak.Functional.HealthChecks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Examples.HealthChecks;

public sealed record BreakerStatus(string State, int ConsecutiveFailures)
{
    public static BreakerStatus From(CircuitBreakerSnapshot snapshot) =>
        new(snapshot.State.ToString(), snapshot.ConsecutiveFailures);
}

public static class Resilience
{
    public static CircuitBreakerPolicy PaymentGateway() =>
        CircuitBreaker
            .WithFailureThreshold(5)
            .WithResetTimeout(TimeSpan.FromSeconds(30))
            .WithBreakWhen(error => error is ExternalServiceError or TimeoutError);

    public static BreakerStatus StatusOf(CircuitBreakerPolicy breaker) =>
        BreakerStatus.From(breaker.GetSnapshot());
}

public static class HealthRegistration
{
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
}
