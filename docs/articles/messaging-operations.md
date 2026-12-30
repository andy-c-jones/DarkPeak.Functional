# Messaging: health checks and operations endpoints

Two small packages sit on top of the consumer control in [messaging](messaging.md). They work with every transport because they read `IConsumerControl` and the dead-letter transport and never talk to a broker themselves.

```bash
dotnet add package DarkPeak.Functional.Messaging.HealthChecks   # references Microsoft.Extensions.Diagnostics.HealthChecks
dotnet add package DarkPeak.Functional.Messaging.AspNet         # references the ASP.NET Core shared framework
```

## Health checks

```csharp
services
    .AddHealthChecks()
    .AddMessagingHealthCheck("messaging", tags: ["ready"])
    .AddConsumerHealthCheck("orders", failureStatus: HealthStatus.Degraded, tags: ["ready"]);
```

`AddMessagingHealthCheck` reports the worst status of every consumer. `AddConsumerHealthCheck` checks one consumer by name (the queue name unless `Name` was set); an unknown name fails the check. With no consumers registered, the aggregate is healthy.

| Consumer state | Status |
|---|---|
| Running | Healthy |
| Paused by an open circuit | Degraded: it resumes by itself |
| Paused by an operator (or stop-the-line) | Healthy, or Degraded with `ManualPauseIsDegraded = true` |
| Recovering (reconnecting) | Degraded, and the failure status after `RecoveringTolerance` (2 minutes) |
| Faulted or stopped | The failure status (`Unhealthy` unless you pass another) |

The check reads the state the transport keeps from its own connection and error callbacks, so it is cheap and publishes no probe message and reads no queue. The data contains the queue, the state, since when, `pausedManually`, `pausedByCircuitUntil` and the **type name** of the last transport error. It never includes the error message, because a health endpoint is often readable without credentials and a message can contain an address. `ConsumerHealthOptions` (`RecoveringTolerance`, `ManualPauseIsDegraded`) tunes the mapping, and `ConsumerHealth.Map` is the pure function behind it.

See [health checks](health-checks.md) for the tags and readiness conventions used by the other checks.

## Operations endpoints

```csharp
services
    .AddAuthorization(options => options.AddPolicy("MessagingOperators", policy => policy.RequireRole("operations")))
    .AddMessagingOperations("MessagingOperators");

app.MapMessagingOperations("/ops/messaging");
```

There is no overload without an authorization policy: the endpoints are **protected by default and cannot be anonymous**. Under the prefix (default `/messaging`):

| Endpoint | Does |
|---|---|
| `GET /consumers`, `GET /consumers/{name}` | Name, queue, state, `pausedManually`, `pausedByCircuitUntil`, last error type |
| `POST /consumers/{name}/pause`, `.../resume` | Pauses or resumes, and returns the new status. A pause or resume that the transport refuses is a 500, not a success, and leaves the state as it was, so the call can be repeated; the request's cancellation reaches the transport |
| `GET /consumers/{name}/dead-letters?max=` | Peeks at the dead letters of the consumer's queue: message id, type, attempt, reason, error type, error message (cut to 200 characters), time and `bodyBytes`. **Never the body or the headers**, which may contain personal data |
| `POST /consumers/{name}/dead-letters/replay` | Body `{ "max": 100, "dryRun": false, "type": "order.placed", "reason": "..." }`, all fields optional. `max` is clamped to 1 to 1000. Returns the `ReplayReport`. Needs `AddDeadLetterReplay()` |

How the protection works:

- Dead letters are reachable **only through a registered consumer's queue**, so an operator cannot read or move the messages of an arbitrary queue.
- The host refuses to start if the policy provider is missing, the policy is not defined, `MapMessagingOperations` was never called, any endpoint is anonymous (including through `AllowAnonymous()` on the group), or an endpoint does not require the policy. Each request also checks again and answers 500 if an endpoint turned anonymous after mapping.
- Failures are reported by status code only (404 for an unknown consumer, 400 for bad input, 500 otherwise); an error message can carry a connection string or a queue address.
- `MapMessagingOperations` returns a `RouteGroupBuilder`, so you can add rate limiting or other conventions. Do not add `AllowAnonymous`.

A policy that every authenticated user satisfies is a decision, not a default: use a role or claim that only operators have.

> **What is verified where.** The mapping, the startup checks, the status codes and the authorization behavior are tested against a real Kestrel server (a loopback port, with a header-based test authentication scheme) on a developer machine; no browser or external identity provider is involved. The health checks are tested with the in-memory transport and with fake consumer states. Neither has been run against a real broker.
