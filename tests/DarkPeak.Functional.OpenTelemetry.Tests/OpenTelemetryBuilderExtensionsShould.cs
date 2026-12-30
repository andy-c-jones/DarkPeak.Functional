using System.Diagnostics;
using DarkPeak.Functional.OpenTelemetry;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace DarkPeak.Functional.OpenTelemetry.Tests;

// The policies, pipelines and caches share one static meter and activity source, so these tests
// run against the real OpenTelemetry SDK one at a time.
[NotInParallel]
public class OpenTelemetryBuilderExtensionsShould
{
    private const string RetryCounter = "darkpeak.functional.retry.attempts";

    private static Error ServiceDown => new ExternalServiceError { Message = "service down" };

    private static void FailTwice() =>
        Retry.WithMaxAttempts(3).Execute(() => Result.Failure<int, Error>(ServiceDown));

    private static long Sum(Metric metric)
    {
        var total = 0L;
        foreach (var point in metric.GetMetricPoints())
            total += point.GetSumLong();
        return total;
    }

    [Test]
    public async Task Subscribe_a_meter_provider_to_the_metrics()
    {
        var exported = new List<Metric>();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddDarkPeakFunctional()
            .AddInMemoryExporter(exported)
            .Build();

        FailTwice();
        provider.ForceFlush();

        var retries = exported.Single(metric => metric.Name == RetryCounter);
        await Assert.That(Sum(retries)).IsEqualTo(2);
    }

    [Test]
    public async Task Subscribe_a_tracer_provider_to_the_traces()
    {
        var exported = new List<Activity>();
        using var provider = Sdk.CreateTracerProviderBuilder()
            .AddDarkPeakFunctional()
            .AddInMemoryExporter(exported)
            .Build();

        FailTwice();
        provider.ForceFlush();

        var span = exported.Single(activity => activity.OperationName == "retry");
        await Assert.That(span.Source.Name).IsEqualTo(FunctionalTelemetry.ActivitySourceName);
    }

    [Test]
    public async Task Record_nothing_for_providers_that_were_not_subscribed()
    {
        var metrics = new List<Metric>();
        var activities = new List<Activity>();
        using var meterProvider = Sdk.CreateMeterProviderBuilder().AddInMemoryExporter(metrics).Build();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder().AddInMemoryExporter(activities).Build();

        FailTwice();
        meterProvider.ForceFlush();
        tracerProvider.ForceFlush();

        await Assert.That(metrics).IsEmpty();
        await Assert.That(activities).IsEmpty();
    }

    [Test]
    public async Task Cover_policies_pipelines_and_caches_with_one_subscription()
    {
        var metrics = new List<Metric>();
        var activities = new List<Activity>();
        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddDarkPeakFunctional().AddInMemoryExporter(metrics).Build();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddDarkPeakFunctional().AddInMemoryExporter(activities).Build();

        FailTwice();
        Pipeline.Create<int, Error>("checkout")
            .Then("parse", x => Result.Success<int, Error>(x + 1))
            .Build()(1);
        var cached = Memoize.Func<int, int>(x => x, o => o.WithMaxSize(2).WithName("small"));
        cached(1);
        cached(1);
        meterProvider.ForceFlush();
        tracerProvider.ForceFlush();

        await Assert.That(metrics.Select(metric => metric.Name)).Contains(RetryCounter);
        await Assert.That(metrics.Select(metric => metric.Name))
            .Contains("darkpeak.functional.pipeline.step.duration");
        await Assert.That(Sum(metrics.Single(metric => metric.Name == "darkpeak.functional.cache.requests")))
            .IsEqualTo(2);
        await Assert.That(activities.Select(activity => activity.OperationName)).Contains("pipeline.step");
    }

    [Test]
    public async Task Subscribe_both_providers_of_an_opentelemetry_builder_before_they_are_configured()
    {
        var metrics = new List<Metric>();
        var activities = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithDarkPeakFunctional()
            .WithMetrics(builder => builder.AddInMemoryExporter(metrics))
            .WithTracing(builder => builder.AddInMemoryExporter(activities));
        using var serviceProvider = services.BuildServiceProvider();
        var meterProvider = serviceProvider.GetRequiredService<MeterProvider>();
        var tracerProvider = serviceProvider.GetRequiredService<TracerProvider>();

        FailTwice();
        meterProvider.ForceFlush();
        tracerProvider.ForceFlush();

        await Assert.That(Sum(metrics.Single(metric => metric.Name == RetryCounter))).IsEqualTo(2);
        await Assert.That(activities.Select(activity => activity.OperationName)).Contains("retry");
    }

    [Test]
    public async Task Subscribe_both_providers_of_an_opentelemetry_builder_after_they_are_configured()
    {
        var metrics = new List<Metric>();
        var activities = new List<Activity>();
        var services = new ServiceCollection();
        services.AddOpenTelemetry()
            .WithMetrics(builder => builder.AddInMemoryExporter(metrics))
            .WithTracing(builder => builder.AddInMemoryExporter(activities))
            .WithDarkPeakFunctional();
        using var serviceProvider = services.BuildServiceProvider();
        var meterProvider = serviceProvider.GetRequiredService<MeterProvider>();
        var tracerProvider = serviceProvider.GetRequiredService<TracerProvider>();

        FailTwice();
        meterProvider.ForceFlush();
        tracerProvider.ForceFlush();

        await Assert.That(Sum(metrics.Single(metric => metric.Name == RetryCounter))).IsEqualTo(2);
        await Assert.That(activities.Select(activity => activity.OperationName)).Contains("retry");
    }

    [Test]
    public async Task Subscribe_only_the_provider_it_is_called_on()
    {
        var metrics = new List<Metric>();
        var activities = new List<Activity>();
        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddDarkPeakFunctional().AddInMemoryExporter(metrics).Build();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder().AddInMemoryExporter(activities).Build();

        FailTwice();
        meterProvider.ForceFlush();
        tracerProvider.ForceFlush();

        await Assert.That(metrics).IsNotEmpty();
        await Assert.That(activities).IsEmpty();
    }

    [Test]
    public async Task Reject_a_missing_builder()
    {
        await Assert.That(() => OpenTelemetryBuilderExtensions.AddDarkPeakFunctional((MeterProviderBuilder)null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => OpenTelemetryBuilderExtensions.AddDarkPeakFunctional((TracerProviderBuilder)null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => OpenTelemetryBuilderExtensions.WithDarkPeakFunctional(null!))
            .Throws<ArgumentNullException>();
    }
}
