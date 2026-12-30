using System.Diagnostics;
using System.Diagnostics.Metrics;
using DarkPeak.Functional.Extensions;

namespace DarkPeak.Functional;

/// <summary>
/// The name and observers that apply to a whole <see cref="Pipeline"/>, resolved when the pipeline is built
/// so the order of the builder calls does not matter.
/// </summary>
internal sealed class PipelineSettings
{
    internal static readonly PipelineSettings Default = new(null, []);

    private PipelineSettings(string? name, IPipelineObserver[] observers)
    {
        Name = name;
        Observers = observers;
    }

    internal string? Name { get; }

    internal IPipelineObserver[] Observers { get; }

    internal PipelineSettings WithName(string name) => new(name, Observers);

    internal PipelineSettings WithObserver(IPipelineObserver observer) => new(Name, [.. Observers, observer]);
}

/// <summary>
/// The spans and metrics emitted for pipelines. A pipeline run only measures its steps when an observer is
/// registered or something listens to the spans or the duration histogram; otherwise it uses the plain composition.
/// </summary>
internal static class PipelineTelemetry
{
    private const string PipelineNameTag = "darkpeak.functional.pipeline.name";
    private const string StepNameTag = "darkpeak.functional.pipeline.step.name";
    private const string StepIndexTag = "darkpeak.functional.pipeline.step.index";

    private static readonly Histogram<double> StepDuration = TelemetryHub.Meter.CreateHistogram<double>(
        "darkpeak.functional.pipeline.step.duration",
        unit: "s",
        description: "Duration of pipeline steps.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
        });

    internal static Result<TNext, TError> RunStep<TCurrent, TNext, TError>(
        PipelineSettings settings,
        PipelineStep info,
        Func<TCurrent, Result<TNext, TError>> step,
        TCurrent value)
        where TError : Error
    {
        using var activity = StartStep(info);
        foreach (var observer in settings.Observers)
            observer.StepStarting(info);

        var started = Stopwatch.GetTimestamp();
        var result = step(value);
        Finish(settings, info, activity, result, Stopwatch.GetElapsedTime(started));
        return result;
    }

    // The activity is started inside the async methods below so that Activity.Current is restored for the
    // caller when they complete; starting it in a non-async method would leave it set on the caller's context.
    internal static async Task<Result<TNext, TError>> RunStepAsync<TCurrent, TNext, TError>(
        PipelineSettings settings,
        PipelineStep info,
        Func<TCurrent, Task<Result<TNext, TError>>> step,
        TCurrent value)
        where TError : Error
    {
        using var activity = StartStep(info);
        foreach (var observer in settings.Observers)
            observer.StepStarting(info);

        var started = Stopwatch.GetTimestamp();
        var result = await step(value);
        Finish(settings, info, activity, result, Stopwatch.GetElapsedTime(started));
        return result;
    }

    internal static Result<T, TError> RunPipeline<TInput, T, TError>(
        PipelineSettings settings,
        Func<TInput, Result<T, TError>> pipeline,
        TInput input)
        where TError : Error
    {
        if (!TelemetryHub.Source.HasListeners())
            return pipeline(input);

        using var activity = StartPipeline(settings);
        var result = pipeline(input);
        if (result is Failure<T, TError>(var error))
            activity.RecordError(error);

        return result;
    }

    internal static Task<Result<T, TError>> RunPipelineAsync<TInput, T, TError>(
        PipelineSettings settings,
        Func<TInput, Task<Result<T, TError>>> pipeline,
        TInput input)
        where TError : Error =>
        TelemetryHub.Source.HasListeners()
            ? RunObservedPipelineAsync(settings, pipeline, input)
            : pipeline(input);

    private static async Task<Result<T, TError>> RunObservedPipelineAsync<TInput, T, TError>(
        PipelineSettings settings,
        Func<TInput, Task<Result<T, TError>>> pipeline,
        TInput input)
        where TError : Error
    {
        using var activity = StartPipeline(settings);
        var result = await pipeline(input);
        if (result is Failure<T, TError>(var error))
            activity.RecordError(error);

        return result;
    }

    // True when nothing observes pipelines, in which case a run uses the plain composition.
    internal static bool IsIdle(PipelineSettings settings) =>
        settings.Observers.Length == 0 && !TelemetryHub.Source.HasListeners() && !StepDuration.Enabled;

    private static Activity? StartPipeline(PipelineSettings settings)
    {
        var activity = TelemetryHub.Source.StartActivity("pipeline");
        if (activity is not null && settings.Name is not null)
            activity.SetTag(PipelineNameTag, settings.Name);

        return activity;
    }

    private static Activity? StartStep(PipelineStep info)
    {
        var activity = TelemetryHub.Source.StartActivity("pipeline.step");
        if (activity is not null)
        {
            if (info.PipelineName is not null)
                activity.SetTag(PipelineNameTag, info.PipelineName);

            activity.SetTag(StepNameTag, info.StepName);
            activity.SetTag(StepIndexTag, info.StepIndex);
        }

        return activity;
    }

    private static void Finish<T, TError>(
        PipelineSettings settings,
        PipelineStep info,
        Activity? activity,
        Result<T, TError> result,
        TimeSpan elapsed)
        where TError : Error
    {
        Error? error = result is Failure<T, TError>(var failure) ? failure : null;
        if (error is not null)
            activity.RecordError(error);

        if (StepDuration.Enabled)
        {
            var tags = new TagList { { StepNameTag, info.StepName } };
            if (info.PipelineName is not null)
                tags.Add(PipelineNameTag, info.PipelineName);

            if (error is not null)
                tags.Add(ActivityExtensions.ErrorTypeTag, error.GetType().Name);

            StepDuration.Record(elapsed.TotalSeconds, tags);
        }

        foreach (var observer in settings.Observers)
            observer.StepCompleted(info, elapsed, error);
    }
}
