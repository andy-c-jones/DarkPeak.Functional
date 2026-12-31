using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DarkPeak.Functional.DependencyInjection;

internal sealed class PolicyRegistryStartupCheck(
    IServiceProvider services,
    IOptions<DarkPeakFunctionalOptions> options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        settings.RetryPolicies.Keys.ToList().ForEach(name => services.GetRequiredKeyedService<RetryPolicy>(name));
        settings.CircuitBreakers.Keys.ToList().ForEach(name => services.GetRequiredKeyedService<CircuitBreakerPolicy>(name));
        settings.TimeoutPolicies.Keys.ToList().ForEach(name => services.GetRequiredKeyedService<TimeoutPolicy>(name));
        settings.BulkheadPolicies.Keys.ToList().ForEach(name => services.GetRequiredKeyedService<BulkheadPolicy>(name));
        settings.RateLimitPolicies.Keys.ToList().ForEach(name => services.GetRequiredKeyedService<RateLimitPolicy>(name));
        settings.ResiliencePolicies.Keys.ToList().ForEach(name => services.GetRequiredKeyedService<ResiliencePolicy<Error>>(name));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
