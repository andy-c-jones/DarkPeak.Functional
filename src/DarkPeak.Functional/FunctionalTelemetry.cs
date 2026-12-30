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
/// <c>AddSource(FunctionalTelemetry.ActivitySourceName)</c>, or, with the optional
/// <c>DarkPeak.Functional.OpenTelemetry</c> package, <c>WithDarkPeakFunctional()</c> on the OpenTelemetry builder
/// (both) or <c>AddDarkPeakFunctional()</c> on a meter or tracer provider builder (one each).
/// The Mediator instruments come from <c>DarkPeak.Functional.Mediator</c> and use the same names.
/// </para>
/// <para>Metrics (meter <see cref="MeterName"/>):</para>
/// <list type="table">
///   <listheader><term>Instrument</term><description>Unit, tags</description></listheader>
///   <item><term><c>darkpeak.functional.retry.attempts</c></term><description>Counter, {attempt}: each retry started after a failed attempt. Tag <c>error.type</c>.</description></item>
///   <item><term><c>darkpeak.functional.circuit_breaker.state_transitions</c></term><description>Counter, {transition}: each state change. Tags <c>darkpeak.functional.circuit_breaker.state.from</c> and <c>darkpeak.functional.circuit_breaker.state.to</c> (<c>closed</c>, <c>open</c>, <c>half_open</c>).</description></item>
///   <item><term><c>darkpeak.functional.bulkhead.rejections</c></term><description>Counter, {rejection}: each request rejected because the bulkhead was full.</description></item>
///   <item><term><c>darkpeak.functional.rate_limit.acquisitions</c></term><description>Counter, {attempt}: admission attempts by <c>darkpeak.functional.rate_limit.strategy</c> and <c>darkpeak.functional.rate_limit.outcome</c> (acquired, rejected, queue_timeout, cancelled or disposed).</description></item>
///   <item><term><c>darkpeak.functional.rate_limit.queue.duration</c></term><description>Histogram, s: pending acquisition waits only, with the same strategy and outcome tags.</description></item>
///   <item><term><c>darkpeak.functional.timeout.expirations</c></term><description>Counter, {timeout}: each operation that exceeded its timeout.</description></item>
///   <item><term><c>darkpeak.functional.pipeline.step.duration</c></term><description>Histogram, s: the duration of each pipeline step. Tags <c>darkpeak.functional.pipeline.step.name</c>, <c>darkpeak.functional.pipeline.name</c> (named pipelines only) and <c>error.type</c> (failed steps only).</description></item>
///   <item><term><c>darkpeak.functional.cache.requests</c></term><description>Counter, {request}: each lookup in a memoized function. Tags <c>darkpeak.functional.cache.result</c> (<c>hit</c>, <c>miss</c>), <c>darkpeak.functional.cache.layer</c> (<c>memory</c>, <c>provider</c>; hits only) and <c>darkpeak.functional.cache.name</c> (named caches only).</description></item>
///   <item><term><c>darkpeak.functional.cache.evictions</c></term><description>Counter, {eviction}: each entry dropped from an in-memory cache. Tags <c>darkpeak.functional.cache.eviction.reason</c> (<c>size</c>, <c>expired</c>) and <c>darkpeak.functional.cache.name</c> (named caches only).</description></item>
///   <item><term><c>darkpeak.functional.mediator.request.duration</c></term><description>Histogram, s: the duration of each Mediator request with a <see cref="Result{T, TError}"/> response type. Tags <c>darkpeak.functional.mediator.message.type</c> and <c>error.type</c> (failed results, exceptions and cancellations). Caller cancellation sets <c>error.type</c> to <c>OperationCanceledException</c> and leaves the span status unset.</description></item>
/// </list>
/// <para>
/// Traces (activity source <see cref="ActivitySourceName"/>): each execution through a retry, circuit breaker,
/// rate limit, timeout or bulkhead policy is an internal span named <c>retry</c>, <c>circuit_breaker</c>,
/// <c>rate_limit</c>, <c>timeout</c> or <c>bulkhead</c>; each run of a built <see cref="Pipeline"/> is a <c>pipeline</c> span with a
/// <c>pipeline.step</c> child for each step that runs; and each Mediator request that returns a
/// <see cref="Result{T, TError}"/> is a <c>mediator.request</c> span. A failed result sets the span status to error
/// and the <c>error.type</c> attribute to the <see cref="Error"/> subtype name. Policies composed through
/// <see cref="ResiliencePolicy{TError}"/> nest as parent and child spans.
/// </para>
/// <para>
/// The Telemetry article in the documentation describes every instrument, span and attribute in full.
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
