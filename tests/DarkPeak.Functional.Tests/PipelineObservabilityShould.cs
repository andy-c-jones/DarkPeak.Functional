using System.Diagnostics;
using TUnit.Assertions.Enums;
using static DarkPeak.Functional.Pipeline;

namespace DarkPeak.Functional.Tests;

internal sealed class RecordingObserver : IPipelineObserver
{
    public List<string> Events { get; } = [];

    public List<(PipelineStep Step, TimeSpan Elapsed, Error? Error)> Completed { get; } = [];

    public void StepStarting(PipelineStep step) => Events.Add($"start {step.StepName}");

    public void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error)
    {
        Events.Add($"{(error is null ? "done" : "failed")} {step.StepName}");
        Completed.Add((step, elapsed, error));
    }
}

// Pipelines share the one static meter and activity source with the policies, so tests that
// listen to them must not overlap with any other test that runs a pipeline.
[NotInParallel]
public class PipelineObservabilityShould
{
    private static Error Rejected => new ValidationError { Message = "rejected" };

    #region Observers

    [Test]
    public async Task Tell_an_observer_when_each_step_starts_and_completes_in_order()
    {
        var observer = new RecordingObserver();
        var pipeline = Pipeline.Create<int, Error>("checkout")
            .Observe(observer)
            .Then("parse", x => Result.Success<int, Error>(x + 1))
            .Then("double", x => x * 2)
            .Build();

        var result = pipeline(1);

        await Assert.That(result).IsTypeOf<Success<int, Error>>();
        await Assert.That(observer.Events).IsEquivalentTo(
            ["start parse", "done parse", "start double", "done double"], CollectionOrdering.Matching);
        await Assert.That(observer.Completed[0].Step)
            .IsEqualTo(new PipelineStep("checkout", "parse", 1));
        await Assert.That(observer.Completed[1].Step)
            .IsEqualTo(new PipelineStep("checkout", "double", 2));
        await Assert.That(observer.Completed[0].Elapsed).IsGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task Name_unnamed_steps_by_position()
    {
        var observer = new RecordingObserver();
        var pipeline = Pipeline.Create<int, Error>()
            .Then(x => Result.Success<int, Error>(x))
            .Then(x => x)
            .Observe(observer)
            .Build();

        pipeline(1);

        await Assert.That(observer.Completed.Select(c => c.Step.StepName)).IsEquivalentTo(["step_1", "step_2"], CollectionOrdering.Matching);
        await Assert.That(observer.Completed[0].Step.PipelineName).IsNull();
    }

    [Test]
    public async Task Apply_an_observer_to_the_whole_pipeline_whatever_the_call_order()
    {
        var observer = new RecordingObserver();
        var pipeline = Pipeline.Create<int, Error>()
            .Then("first", x => x + 1)
            .Observe(observer)
            .Then("second", x => x + 1)
            .Build();

        pipeline(0);

        await Assert.That(observer.Completed.Select(c => c.Step.StepName)).IsEquivalentTo(["first", "second"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Report_a_failed_step_with_its_error_and_skip_the_later_steps()
    {
        var observer = new RecordingObserver();
        var pipeline = Pipeline.Create<int, Error>()
            .Observe(observer)
            .Then("ok", x => x)
            .Then("reject", _ => Result.Failure<int, Error>(Rejected))
            .Then("never", x => x)
            .Build();

        var result = pipeline(1);

        await Assert.That(result).IsTypeOf<Failure<int, Error>>();
        await Assert.That(observer.Events).IsEquivalentTo(
            ["start ok", "done ok", "start reject", "failed reject"], CollectionOrdering.Matching);
        await Assert.That(observer.Completed[1].Error).IsEqualTo(Rejected);
    }

    [Test]
    public async Task Notify_every_observer_in_registration_order()
    {
        var calls = new List<string>();
        var first = new CallbackObserver(() => calls.Add("first"));
        var second = new CallbackObserver(() => calls.Add("second"));
        var pipeline = Pipeline.Create<int, Error>()
            .Observe(first)
            .Observe(second)
            .Then("step", x => x)
            .Build();

        pipeline(1);

        await Assert.That(calls).IsEquivalentTo(["first", "second", "first", "second"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Observe_async_and_mixed_pipelines()
    {
        var observer = new RecordingObserver();
        var pipeline = Pipeline.Create<int, Error>("mixed")
            .Then("sync", x => x + 1)
            .ThenAsync("async", async x =>
            {
                await Task.Yield();
                return Result.Success<int, Error>(x + 1);
            })
            .Then("after", x => x + 1)
            .Observe(observer)
            .Build();

        var result = await pipeline(0);

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(3);
        await Assert.That(observer.Events).IsEquivalentTo(
            ["start sync", "done sync", "start async", "done async", "start after", "done after"],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task Let_exceptions_from_a_step_propagate_without_reporting_completion()
    {
        var observer = new RecordingObserver();
        var pipeline = Pipeline.Create<int, Error>()
            .Observe(observer)
            .Then<int>("boom", _ => throw new InvalidOperationException("boom"))
            .Build();

        await Assert.That(() => pipeline(1)).Throws<InvalidOperationException>();
        await Assert.That(observer.Events).IsEquivalentTo(["start boom"]);
    }

    [Test]
    public async Task Reject_blank_names_and_null_observers()
    {
        var builder = Pipeline.Create<int, Error>();

        await Assert.That(() => Pipeline.Create<int, Error>(" ")).Throws<ArgumentException>();
        await Assert.That(() => builder.Then(string.Empty, (int x) => x)).Throws<ArgumentException>();
        await Assert.That(() => builder.ThenAsync(" ", x => Task.FromResult(Result.Success<int, Error>(x))))
            .Throws<ArgumentException>();
        await Assert.That(() => builder.Observe(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Leave_a_third_party_builder_working_through_the_default_members()
    {
        var minimal = new MinimalBuilder();
        IPipelineBuilder<int, int, Error> builder = minimal;

        var named = builder.Then("name", (int x) => x + 1);
        var observed = builder.Observe(new RecordingObserver());

        await Assert.That(minimal.MapCalls).IsEqualTo(1);
        await Assert.That(named).IsSameReferenceAs(builder);
        await Assert.That(observed).IsSameReferenceAs(builder);
    }

    #endregion

    #region Traces

    [Test]
    public async Task Record_a_pipeline_span_with_a_child_span_per_step()
    {
        using var capture = new TelemetryCapture();
        var pipeline = Pipeline.Create<int, Error>("checkout")
            .Then("parse", x => x + 1)
            .Then("price", x => x * 2)
            .Build();

        pipeline(1);

        var pipelineSpan = capture.Span("pipeline");
        var steps = capture.Activities.Where(a => a.OperationName == "pipeline.step").ToList();

        await Assert.That(pipelineSpan.GetTagItem("darkpeak.functional.pipeline.name")).IsEqualTo("checkout");
        await Assert.That(pipelineSpan.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(steps).Count().IsEqualTo(2);
        await Assert.That(steps[0].GetTagItem("darkpeak.functional.pipeline.step.name")).IsEqualTo("parse");
        await Assert.That(steps[0].GetTagItem("darkpeak.functional.pipeline.step.index")).IsEqualTo(1);
        await Assert.That(steps[1].GetTagItem("darkpeak.functional.pipeline.step.name")).IsEqualTo("price");
        await Assert.That(steps[1].ParentSpanId).IsEqualTo(pipelineSpan.SpanId);
    }

    [Test]
    public async Task Measure_a_pipeline_that_was_built_before_anything_subscribed()
    {
        var sync = Pipeline.Create<int, Error>("early").Then("parse", x => x + 1).Build();
        var mixed = Pipeline.Create<int, Error>("early").ThenAsync("parse", x => Task.FromResult(Result.Success<int, Error>(x + 1))).Build();

        using var capture = new TelemetryCapture();
        sync(1);
        await mixed(1);

        await Assert.That(capture.Activities.Count(a => a.OperationName == "pipeline")).IsEqualTo(2);
        await Assert.That(capture.Activities.Count(a => a.OperationName == "pipeline.step")).IsEqualTo(2);
        await Assert.That(capture.ForDouble("darkpeak.functional.pipeline.step.duration")).Count().IsEqualTo(2);
    }

    [Test]
    public async Task Mark_the_failed_step_and_the_pipeline_with_the_error_type()
    {
        using var capture = new TelemetryCapture();
        var pipeline = Pipeline.Create<int, Error>("checkout")
            .Then("ok", x => x)
            .Then("reject", _ => Result.Failure<int, Error>(Rejected))
            .Build();

        pipeline(1);

        var failed = capture.Activities.Single(a =>
            a.OperationName == "pipeline.step"
            && (string?)a.GetTagItem("darkpeak.functional.pipeline.step.name") == "reject");
        var ok = capture.Activities.Single(a =>
            a.OperationName == "pipeline.step"
            && (string?)a.GetTagItem("darkpeak.functional.pipeline.step.name") == "ok");

        await Assert.That(failed.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(failed.GetTagItem("error.type")).IsEqualTo("ValidationError");
        await Assert.That(ok.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(capture.Span("pipeline").Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(capture.Span("pipeline").GetTagItem("error.type")).IsEqualTo("ValidationError");
    }

    [Test]
    public async Task Parent_async_step_spans_to_the_pipeline_span()
    {
        using var capture = new TelemetryCapture();
        var pipeline = Pipeline.Create<int, Error>("async")
            .Then("sync", x => x)
            .ThenAsync("later", async x =>
            {
                await Task.Yield();
                return Result.Success<int, Error>(x);
            })
            .Build();

        await pipeline(1);

        var pipelineSpan = capture.Span("pipeline");
        var steps = capture.Activities.Where(a => a.OperationName == "pipeline.step").ToList();

        await Assert.That(steps).Count().IsEqualTo(2);
        await Assert.That(steps.All(step => step.ParentSpanId == pipelineSpan.SpanId)).IsTrue();
    }

    [Test]
    public async Task Leave_the_callers_current_activity_unchanged_after_an_async_pipeline()
    {
        using var capture = new TelemetryCapture();
        var before = Activity.Current;
        var pipeline = Pipeline.Create<int, Error>()
            .ThenAsync(async x =>
            {
                await Task.Yield();
                return Result.Success<int, Error>(x);
            })
            .Build();

        await pipeline(1);

        await Assert.That(Activity.Current).IsEqualTo(before);
    }

    #endregion

    #region Metrics

    [Test]
    public async Task Record_the_step_duration_in_seconds_with_step_and_pipeline_tags()
    {
        using var capture = new TelemetryCapture();
        var pipeline = Pipeline.Create<int, Error>("checkout")
            .Then("parse", x => x + 1)
            .Build();

        pipeline(1);

        var durations = capture.ForDouble("darkpeak.functional.pipeline.step.duration");
        await Assert.That(durations).Count().IsEqualTo(1);
        await Assert.That(durations[0].Unit).IsEqualTo("s");
        await Assert.That(durations[0].Value).IsGreaterThanOrEqualTo(0);
        await Assert.That(durations[0].Tags["darkpeak.functional.pipeline.step.name"]).IsEqualTo("parse");
        await Assert.That(durations[0].Tags["darkpeak.functional.pipeline.name"]).IsEqualTo("checkout");
        await Assert.That(durations[0].Tags.ContainsKey("error.type")).IsFalse();
    }

    [Test]
    public async Task Tag_a_failed_step_duration_with_the_error_type_and_omit_an_absent_pipeline_name()
    {
        using var capture = new TelemetryCapture();
        var pipeline = Pipeline.Create<int, Error>()
            .Then("reject", _ => Result.Failure<int, Error>(Rejected))
            .Build();

        pipeline(1);

        var durations = capture.ForDouble("darkpeak.functional.pipeline.step.duration");
        await Assert.That(durations).Count().IsEqualTo(1);
        await Assert.That(durations[0].Tags["error.type"]).IsEqualTo("ValidationError");
        await Assert.That(durations[0].Tags.ContainsKey("darkpeak.functional.pipeline.name")).IsFalse();
    }

    #endregion

    private sealed class CallbackObserver(Action onCall) : IPipelineObserver
    {
        public void StepStarting(PipelineStep step) => onCall();

        public void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error) => onCall();
    }

    // Implements only the members that existed before names and observers, as a third-party builder would.
    private sealed class MinimalBuilder : IPipelineBuilder<int, int, Error>
    {
        public int MapCalls { get; private set; }

        public IPipelineBuilder<int, TNext, Error> Then<TNext>(Func<int, Result<TNext, Error>> step) =>
            throw new NotSupportedException();

        // Only called with TNext = int in these tests, so returning this builder is type-correct at run time.
        public IPipelineBuilder<int, TNext, Error> Then<TNext>(Func<int, TNext> step)
        {
            MapCalls++;
            return (IPipelineBuilder<int, TNext, Error>)(object)this;
        }

        public IAsyncPipelineBuilder<int, TNext, Error> ThenAsync<TNext>(
            Func<int, Task<Result<TNext, Error>>> step) =>
            throw new NotSupportedException();

        public Func<int, Result<int, Error>> Build() => throw new NotSupportedException();
    }
}
