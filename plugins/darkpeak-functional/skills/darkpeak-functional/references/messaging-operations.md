# Messaging: health checks and operations endpoints

Use when messaging consumers need a readiness signal, or operators need to pause and resume a consumer and look at, and replay, dead letters over HTTP. Both packages work with every transport, because they read `IConsumerControl` and the dead-letter transport, never a broker.

Add: `dotnet add package DarkPeak.Functional.Messaging.HealthChecks` (references `Microsoft.Extensions.Diagnostics.HealthChecks`) and `dotnet add package DarkPeak.Functional.Messaging.AspNet` (references the ASP.NET Core shared framework), next to `DarkPeak.Functional.Messaging` ([messaging](messaging.md)).

| Need | API | Notes |
|---|---|---|
| One check for every consumer | `AddMessagingHealthCheck(name = "messaging", failureStatus, tags, configure)` | The worst status of any consumer; the data lists each consumer as `"Healthy: Running"` |
| A check per consumer | `AddConsumerHealthCheck(consumer, name, failureStatus, tags, configure)` | By the consumer's name (the queue name unless `Name` was set). An unknown name fails the check |
| Tune the mapping | `ConsumerHealthOptions` | `RecoveringTolerance` (2 minutes), `ManualPauseIsDegraded` (false) |
| Map a status yourself | `ConsumerHealth.Map(status, options, now, failure)` | Pure. `ConsumerHealthCheck` and `MessagingHealthCheck` are the `IHealthCheck` implementations |
| Operations endpoints | `services.AddMessagingOperations("PolicyName")`, `app.MapMessagingOperations("/ops/messaging")` | There is no overload without an authorization policy |

## Health mapping

| Consumer state | Status |
|---|---|
| Running | Healthy |
| Paused by an open circuit | Degraded: it resumes by itself |
| Paused by an operator (or stop-the-line) | Healthy, or Degraded with `ManualPauseIsDegraded` |
| Recovering (reconnecting) | Degraded, and the failure status after `RecoveringTolerance` |
| Faulted or stopped | The failure status (`Unhealthy` unless `failureStatus` says otherwise) |

The state comes from the transport's own error and reconnect callbacks, so the check is cheap and never publishes a probe message. The data carries the queue, state, since, `pausedManually`, `pausedByCircuitUntil` and the error type name of the last transport error, never its message: a health endpoint is often readable without credentials. With no consumers registered the aggregate check is healthy.

```csharp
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
```

## Operations endpoints

Under the prefix you map (default `/messaging`):

| Endpoint | Does |
|---|---|
| `GET /consumers`, `GET /consumers/{name}` | Name, queue, state, `pausedManually`, `pausedByCircuitUntil`, last error type |
| `POST /consumers/{name}/pause`, `.../resume` | Pauses or resumes, returns the new status |
| `GET /consumers/{name}/dead-letters?max=` | Peeks at the dead letters of the consumer's queue: message id, type, attempt, reason, error type, error message (cut to 200 characters), time, `bodyBytes`. **Never the body or the headers**, which may hold personal data |
| `POST /consumers/{name}/dead-letters/replay` | Body `{ "max": 100, "dryRun": false, "type": "order.placed", "reason": "..." }`, all optional. `max` is clamped to 1 to 1000. Returns the `ReplayReport`. Needs `AddDeadLetterReplay()` |

Authorization is not optional: every endpoint requires the policy you name, and dead letters are reachable only through a registered consumer, so an operator cannot touch an arbitrary queue. The host refuses to start when the policy is not defined, when `MapMessagingOperations` was never called, or when any endpoint is anonymous (the group's `AllowAnonymous()` included), and each request re-checks for anonymous metadata. Failures are reported by status code only (404 for an unknown consumer, 400 for bad input, 500 otherwise): an error message can carry a connection string or a queue address. The method returns the `RouteGroupBuilder`, so you can add rate limiting or other conventions; do not add `AllowAnonymous`.

## Do not hand-roll

- A custom `IHealthCheck` that peeks at a queue, publishes a probe or reads broker metrics to guess whether a consumer is alive.
- Admin endpoints that take a queue name from the URL and read or move messages: reach dead letters through a consumer, behind a policy.
- A mutable "paused" flag, or stopping the hosted service, to pause a consumer: use `IConsumerControl`.

## Gotchas

- Register `AddAuthorization` and the policy yourself, and call `UseAuthentication` and `UseAuthorization` as usual. A policy that every authenticated user satisfies is a decision, not a default: use a role or claim that only operators have.
- A paused consumer is healthy when an operator paused it, because a pause somebody asked for is the system working as intended. Set `ManualPauseIsDegraded` to alert on it.
- Dead-letter listing and replay need a transport with the dead-letter capability (every transport package has it); replay also needs `AddDeadLetterReplay()`.

API index: `ConsumerHealthOptions`, `ConsumerHealth`, `Map`, `ConsumerHealthCheck`, `MessagingHealthCheck`, `MessagingHealthChecksBuilderExtensions`, `AddMessagingHealthCheck`, `AddConsumerHealthCheck`, `MessagingOperationsExtensions`, `AddMessagingOperations`, `MapMessagingOperations`, `MessagingOperationsEndpoint`, `ConsumerDto`, `DeadLetterDto`, `ReplayRequest`
