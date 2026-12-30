using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DarkPeak.Functional.Messaging.HealthChecks;

/// <summary>Registers the messaging health checks.</summary>
public static class MessagingHealthChecksBuilderExtensions
{
    /// <summary>
    /// Adds one health check for all consumers: the worst status of any of them. It needs <c>AddDarkPeakMessaging</c>, which registers the
    /// consumer control. Use <see cref="AddConsumerHealthCheck"/> as well to tell consumers apart, for example for a readiness probe per queue.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="name">The check's name, <c>messaging</c> by default.</param>
    /// <param name="failureStatus">The status a failing consumer maps to; <see cref="HealthStatus.Unhealthy"/> when <c>null</c>.</param>
    /// <param name="tags">Tags to filter the check by, for example <c>ready</c>.</param>
    /// <param name="configure">Changes the mapping options.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IHealthChecksBuilder AddMessagingHealthCheck(
        this IHealthChecksBuilder builder,
        string name = "messaging",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        Func<ConsumerHealthOptions, ConsumerHealthOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var options = configure?.Invoke(new ConsumerHealthOptions()) ?? new ConsumerHealthOptions();
        return builder.Add(new HealthCheckRegistration(
            name,
            services => new MessagingHealthCheck(services.GetRequiredService<IConsumerControl>(), options, services.GetService<TimeProvider>() ?? TimeProvider.System),
            failureStatus,
            tags));
    }

    /// <summary>Adds a health check for one consumer, named <c>messaging.{consumer}</c> unless <paramref name="name"/> says otherwise.</summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="consumer">The consumer's name: the queue name unless the consumer was given a name.</param>
    /// <param name="name">The check's name.</param>
    /// <param name="failureStatus">The status a failing consumer maps to; <see cref="HealthStatus.Unhealthy"/> when <c>null</c>.</param>
    /// <param name="tags">Tags to filter the check by.</param>
    /// <param name="configure">Changes the mapping options.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IHealthChecksBuilder AddConsumerHealthCheck(
        this IHealthChecksBuilder builder,
        string consumer,
        string? name = null,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        Func<ConsumerHealthOptions, ConsumerHealthOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var options = configure?.Invoke(new ConsumerHealthOptions()) ?? new ConsumerHealthOptions();
        return builder.Add(new HealthCheckRegistration(
            name ?? $"messaging.{consumer}",
            services => new ConsumerHealthCheck(services.GetRequiredService<IConsumerControl>(), consumer, options, services.GetService<TimeProvider>() ?? TimeProvider.System),
            failureStatus,
            tags));
    }
}
