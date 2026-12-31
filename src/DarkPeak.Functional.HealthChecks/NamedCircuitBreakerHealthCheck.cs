using DarkPeak.Functional.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace DarkPeak.Functional.HealthChecks;

internal sealed class NamedCircuitBreakerHealthCheck(
    IServiceProvider services,
    IOptions<DarkPeakFunctionalOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var breakers = options.Value.CircuitBreakers.Keys
            .Order(StringComparer.Ordinal)
            .Select(name => (Name: name, Snapshot: services.GetRequiredKeyedService<CircuitBreakerPolicy>(name).GetSnapshot()))
            .ToArray();
        var status = breakers.Select(breaker => breaker.Snapshot.State switch
        {
            CircuitBreakerState.Closed => HealthStatus.Healthy,
            CircuitBreakerState.HalfOpen => HealthStatus.Degraded,
            CircuitBreakerState.Open => HealthStatus.Unhealthy,
            _ => HealthStatus.Unhealthy
        }).DefaultIfEmpty(HealthStatus.Healthy).Min();
        var data = breakers.SelectMany(breaker => new[]
        {
            new KeyValuePair<string, object>($"circuitBreaker.{breaker.Name}.state", breaker.Snapshot.State.ToString()),
            new KeyValuePair<string, object>($"circuitBreaker.{breaker.Name}.failureCount", breaker.Snapshot.ConsecutiveFailures)
        }).ToDictionary(pair => pair.Key, pair => pair.Value);
        var description = breakers.Length == 0
            ? "No named circuit breakers are registered."
            : $"{breakers.Length} named circuit breaker(s) checked.";
        return Task.FromResult(new HealthCheckResult(status, description, data: data));
    }
}
