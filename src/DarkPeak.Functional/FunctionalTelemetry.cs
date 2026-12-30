namespace DarkPeak.Functional;

/// <summary>
/// Names of the OpenTelemetry-compatible instrumentation emitted by DarkPeak.Functional.
/// </summary>
/// <remarks>
/// <para>
/// DarkPeak.Functional emits metrics and traces with the <c>System.Diagnostics.Metrics</c> and
/// <c>System.Diagnostics</c> APIs that ship with .NET, so it has no dependency on the OpenTelemetry SDK.
/// Nothing is recorded, and nothing is allocated, until the application subscribes to the names below.
/// With the OpenTelemetry .NET SDK that is <c>AddMeter(FunctionalTelemetry.MeterName)</c> and
/// <c>AddSource(FunctionalTelemetry.ActivitySourceName)</c>, or <c>AddDarkPeakFunctional()</c> from the optional
/// <c>DarkPeak.Functional.OpenTelemetry</c> package, which makes both calls.
/// </para>
/// <para>Metrics (meter <see cref="MeterName"/>):</para>
/// <list type="table">
///   <listheader><term>Instrument</term><description>Unit, tags</description></listheader>
///   <item><term><c>darkpeak.functional.retry.attempts</c></term><description>{attempt}: each retry started after a failed attempt. Tag <c>error.type</c>.</description></item>
///   <item><term><c>darkpeak.functional.circuit_breaker.state_transitions</c></term><description>{transition}: each state change. Tags <c>darkpeak.functional.circuit_breaker.state.from</c> and <c>darkpeak.functional.circuit_breaker.state.to</c> (<c>closed</c>, <c>open</c>, <c>half_open</c>).</description></item>
///   <item><term><c>darkpeak.functional.bulkhead.rejections</c></term><description>{rejection}: each request rejected because the bulkhead was full.</description></item>
///   <item><term><c>darkpeak.functional.timeout.expirations</c></term><description>{timeout}: each operation that exceeded its timeout.</description></item>
/// </list>
/// <para>
/// Traces (activity source <see cref="ActivitySourceName"/>): each execution through a retry, circuit breaker,
/// timeout or bulkhead policy is an internal span named <c>retry</c>, <c>circuit_breaker</c>,
/// <c>timeout</c> or <c>bulkhead</c>. A failed result sets the span status to error and the
/// <c>error.type</c> attribute to the <see cref="Error"/> subtype name. Policies composed through
/// <see cref="ResiliencePolicy{TError}"/> nest as parent and child spans.
/// </para>
/// </remarks>
public static class FunctionalTelemetry
{
    /// <summary>
    /// The name of the <see cref="System.Diagnostics.Metrics.Meter"/> that emits DarkPeak.Functional metrics.
    /// </summary>
    public const string MeterName = "DarkPeak.Functional";

    /// <summary>
    /// The name of the <see cref="System.Diagnostics.ActivitySource"/> that emits DarkPeak.Functional spans.
    /// </summary>
    public const string ActivitySourceName = "DarkPeak.Functional";
}
