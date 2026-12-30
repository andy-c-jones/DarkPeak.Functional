using DarkPeak.Functional;
using DarkPeak.Functional.Messaging;
using DarkPeak.Functional.Messaging.AspNet;
using DarkPeak.Functional.Messaging.HealthChecks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Examples.MessagingOperations;

public static class MessagingOperationsSetup
{
    // One aggregate check, plus a check for the consumer that matters most. Running is healthy, an open circuit and a
    // consumer that is recovering are degraded, and a faulted or stopped consumer is a failure.
    public static IServiceCollection AddMessagingHealth(this IServiceCollection services)
    {
        services
            .AddHealthChecks()
            .AddMessagingHealthCheck("messaging", tags: ["ready"])
            .AddConsumerHealthCheck("orders", failureStatus: HealthStatus.Degraded, tags: ["ready"]);
        return services;
    }

    // The endpoints are protected by an authorization policy that you define. There is no overload without one,
    // and the host refuses to start if the policy is undefined, the endpoints were never mapped, or one is anonymous.
    public static IServiceCollection AddMessagingOperationsEndpoints(this IServiceCollection services) =>
        services
            .AddAuthorization(options => options.AddPolicy("MessagingOperators", policy => policy.RequireRole("operations")))
            .AddMessagingOperations("MessagingOperators");

    // Consumers: GET /ops/messaging/consumers and /consumers/{name}, POST /consumers/{name}/pause and /resume.
    // Dead letters: GET /consumers/{name}/dead-letters (no payloads or headers) and POST .../dead-letters/replay.
    public static WebApplication MapMessagingEndpoints(this WebApplication app)
    {
        app.MapMessagingOperations("/ops/messaging");
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
        return app;
    }

    // Pausing and resuming in code, for example from a deployment hook, is the same call the endpoints make.
    public static async Task<Result<ConsumerStatus, Error>> PauseAndReportAsync(
        IConsumerControl control, string consumer, CancellationToken cancellationToken) =>
        (await control.PauseAsync(consumer, cancellationToken)).Bind(_ => control.Status(consumer));
}
