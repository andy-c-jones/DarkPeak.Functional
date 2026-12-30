using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DarkPeak.Functional.Messaging.HealthChecks;

/// <summary>How consumer states map to health statuses.</summary>
public sealed record ConsumerHealthOptions
{
    /// <summary>
    /// Gets how long a consumer may spend reconnecting before it counts as failing rather than degraded, 2 minutes by default. A broker
    /// restart is routine and a client library reconnects by itself, so a short outage is only a warning.
    /// </summary>
    public TimeSpan RecoveringTolerance { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets a value indicating whether a consumer that an operator paused is degraded, <c>false</c> by default: a pause that somebody
    /// asked for is the system working as intended.
    /// </summary>
    public bool ManualPauseIsDegraded { get; init; }
}

/// <summary>
/// Maps the state of consumers to health statuses. It reads <see cref="IConsumerControl"/> only, so it works with every transport. The state
/// comes from the transport's own error and reconnect callbacks, not from a probe message, so the check is cheap and never touches the broker.
/// </summary>
public static class ConsumerHealth
{
    /// <summary>
    /// Maps one consumer's status. Running is healthy. A consumer that an open circuit pauses is degraded, because it resumes by itself.
    /// A consumer an operator paused is healthy unless <see cref="ConsumerHealthOptions.ManualPauseIsDegraded"/> is set. A consumer that is
    /// reconnecting is degraded until <see cref="ConsumerHealthOptions.RecoveringTolerance"/> has passed. A faulted or stopped consumer fails.
    /// </summary>
    /// <param name="status">The consumer's status.</param>
    /// <param name="options">The mapping options.</param>
    /// <param name="now">The current time.</param>
    /// <param name="failure">The status a failing consumer maps to, normally <see cref="HealthStatus.Unhealthy"/>.</param>
    /// <returns>The health check result, with the state in its data.</returns>
    public static HealthCheckResult Map(ConsumerStatus status, ConsumerHealthOptions options, DateTimeOffset now, HealthStatus failure)
    {
        var data = new Dictionary<string, object>
        {
            ["queue"] = status.Queue,
            ["state"] = status.State.ToString(),
            ["since"] = status.Since,
            ["pausedManually"] = status.PausedManually,
        };

        if (status.PausedByCircuitUntil is { } until)
            data["pausedByCircuitUntil"] = until;

        if (status.LastError is { } lastError)
            data["lastErrorType"] = lastError.GetType().Name;

        // The error message is left out of the result: a health endpoint is often readable without credentials.
        return status.State switch
        {
            ConsumerState.Running => new HealthCheckResult(HealthStatus.Healthy, "Consuming.", data: data),
            ConsumerState.Paused when status.PausedByCircuitUntil is not null =>
                new HealthCheckResult(HealthStatus.Degraded, "Paused while a circuit is open.", data: data),
            ConsumerState.Paused when status.PausedManually =>
                new HealthCheckResult(options.ManualPauseIsDegraded ? HealthStatus.Degraded : HealthStatus.Healthy, "Paused by an operator.", data: data),
            ConsumerState.Paused => new HealthCheckResult(HealthStatus.Degraded, "Paused.", data: data),
            ConsumerState.Recovering when now - status.Since > options.RecoveringTolerance =>
                new HealthCheckResult(failure, "Reconnecting for too long.", data: data),
            ConsumerState.Recovering => new HealthCheckResult(HealthStatus.Degraded, "Reconnecting.", data: data),
            ConsumerState.Faulted => new HealthCheckResult(failure, "The consumer stopped after an error.", data: data),
            _ => new HealthCheckResult(failure, "The consumer is not running.", data: data),
        };
    }
}

/// <summary>The health of one consumer, by the name it was registered with.</summary>
/// <param name="control">The consumer control.</param>
/// <param name="consumer">The consumer's name (the queue name unless the consumer was given one).</param>
/// <param name="options">The mapping options.</param>
/// <param name="time">The clock.</param>
public sealed class ConsumerHealthCheck(IConsumerControl control, string consumer, ConsumerHealthOptions options, TimeProvider time) : IHealthCheck
{
    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(control.Status(consumer) switch
        {
            Success<ConsumerStatus, Error>(var status) => ConsumerHealth.Map(status, options, time.GetUtcNow(), context.Registration.FailureStatus),
            _ => new HealthCheckResult(context.Registration.FailureStatus, $"No consumer named {consumer} is registered."),
        });
}

/// <summary>The health of every consumer: the worst status of any, with each consumer's state in the data.</summary>
/// <param name="control">The consumer control.</param>
/// <param name="options">The mapping options.</param>
/// <param name="time">The clock.</param>
public sealed class MessagingHealthCheck(IConsumerControl control, ConsumerHealthOptions options, TimeProvider time) : IHealthCheck
{
    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var results = control.Consumers
            .Order()
            .Select(name => (Name: name, Result: control.Status(name) switch
            {
                Success<ConsumerStatus, Error>(var status) => ConsumerHealth.Map(status, options, now, context.Registration.FailureStatus),
                _ => new HealthCheckResult(context.Registration.FailureStatus, $"No consumer named {name} is registered."),
            }))
            .ToList();

        if (results.Count == 0)
            return Task.FromResult(HealthCheckResult.Healthy("No consumers are registered."));

        // HealthStatus orders Unhealthy < Degraded < Healthy, so the minimum is the worst.
        var worst = results.Min(item => item.Result.Status);
        var data = results.ToDictionary(item => item.Name, object (item) => $"{item.Result.Status}: {item.Result.Data["state"]}");
        var unhealthy = results.Count(item => item.Result.Status != HealthStatus.Healthy);
        return Task.FromResult(new HealthCheckResult(
            worst,
            worst == HealthStatus.Healthy ? $"{results.Count} consumers are running." : $"{unhealthy} of {results.Count} consumers need attention.",
            data: data));
    }
}
