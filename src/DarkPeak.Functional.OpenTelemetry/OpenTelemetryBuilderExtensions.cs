using global::OpenTelemetry;
using global::OpenTelemetry.Metrics;
using global::OpenTelemetry.Trace;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.OpenTelemetry;

/// <summary>
/// Extension methods that subscribe an OpenTelemetry pipeline to the metrics and traces emitted by DarkPeak.Functional.
/// </summary>
/// <remarks>
/// <para>
/// DarkPeak.Functional records telemetry with the <c>System.Diagnostics.Metrics</c> and <c>System.Diagnostics</c>
/// APIs and has no dependency on OpenTelemetry. Nothing is recorded until something subscribes to the meter and the
/// activity source named by <see cref="FunctionalTelemetry"/>. These methods do that subscription, so the application
/// does not have to call <c>AddMeter</c> and <c>AddSource</c> with the names itself.
/// </para>
/// <para>
/// The meter and the activity source both cover resilience policies, pipelines, memoized functions and the Mediator
/// behavior, so one call enables all of them. Logs need no subscription: the Logging package writes to
/// <c>ILogger</c>, which OpenTelemetry already exports.
/// </para>
/// </remarks>
public static class OpenTelemetryBuilderExtensions
{
    /// <summary>
    /// Subscribes the metrics and tracing pipelines of an OpenTelemetry builder to DarkPeak.Functional.
    /// </summary>
    /// <param name="builder">The builder returned by <c>services.AddOpenTelemetry()</c>.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <remarks>
    /// The subscriptions are added when the application builds its providers, so this works whether or not it is
    /// followed by <c>WithMetrics</c> or <c>WithTracing</c>. Use <see cref="AddDarkPeakFunctional(MeterProviderBuilder)"/>
    /// or <see cref="AddDarkPeakFunctional(TracerProviderBuilder)"/> to subscribe only one of them.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddOpenTelemetry()
    ///     .WithDarkPeakFunctional()
    ///     .UseOtlpExporter();
    /// </code>
    /// </example>
    public static IOpenTelemetryBuilder WithDarkPeakFunctional(this IOpenTelemetryBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .ConfigureOpenTelemetryMeterProvider(static metrics => metrics.AddDarkPeakFunctional())
            .ConfigureOpenTelemetryTracerProvider(static tracing => tracing.AddDarkPeakFunctional());

        return builder;
    }

    /// <summary>
    /// Subscribes a meter provider to the DarkPeak.Functional metrics, that is, adds the meter named
    /// <see cref="FunctionalTelemetry.MeterName"/>.
    /// </summary>
    /// <param name="builder">The meter provider builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddOpenTelemetry()
    ///     .WithMetrics(metrics => metrics
    ///         .AddDarkPeakFunctional()
    ///         .AddOtlpExporter());
    /// </code>
    /// </example>
    public static MeterProviderBuilder AddDarkPeakFunctional(this MeterProviderBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.AddMeter(FunctionalTelemetry.MeterName);
    }

    /// <summary>
    /// Subscribes a tracer provider to the DarkPeak.Functional traces, that is, adds the activity source named
    /// <see cref="FunctionalTelemetry.ActivitySourceName"/>.
    /// </summary>
    /// <param name="builder">The tracer provider builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddOpenTelemetry()
    ///     .WithTracing(tracing => tracing
    ///         .AddDarkPeakFunctional()
    ///         .AddOtlpExporter());
    /// </code>
    /// </example>
    public static TracerProviderBuilder AddDarkPeakFunctional(this TracerProviderBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.AddSource(FunctionalTelemetry.ActivitySourceName);
    }
}
