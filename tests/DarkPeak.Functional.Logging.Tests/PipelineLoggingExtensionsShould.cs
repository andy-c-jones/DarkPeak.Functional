using Microsoft.Extensions.Logging;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Logging.Tests;

public class PipelineLoggingExtensionsShould
{
    private static Error Rejected => new ValidationError { Message = "rejected" };

    [Test]
    public async Task Log_the_start_and_success_of_each_step()
    {
        var logger = new TestLogger();
        var pipeline = Pipeline.Create<int, Error>("checkout")
            .WithLogging(logger)
            .Then("parse", x => x + 1)
            .Build();

        pipeline(1);

        await Assert.That(logger.Entries).Count().IsEqualTo(2);

        var started = logger.Entries[0];
        await Assert.That(started.Level).IsEqualTo(LogLevel.Debug);
        await Assert.That(started.EventId.Id).IsEqualTo(4);
        await Assert.That(started.EventId.Name).IsEqualTo("PipelineStepStarted");
        await Assert.That(started.Message).IsEqualTo("Pipeline checkout step parse (#1) started");
        await Assert.That(started.Properties["PipelineName"]).IsEqualTo("checkout");
        await Assert.That(started.Properties["StepName"]).IsEqualTo("parse");
        await Assert.That(started.Properties["StepIndex"]).IsEqualTo(1);

        var succeeded = logger.Entries[1];
        await Assert.That(succeeded.Level).IsEqualTo(LogLevel.Debug);
        await Assert.That(succeeded.EventId.Id).IsEqualTo(5);
        await Assert.That(succeeded.EventId.Name).IsEqualTo("PipelineStepSucceeded");
        await Assert.That(succeeded.Message).StartsWith("Pipeline checkout step parse (#1) succeeded in ");
        await Assert.That((double)succeeded.Properties["ElapsedMs"]!).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Log_a_failed_step_as_a_warning_with_the_error_and_stop_at_the_failure()
    {
        var logger = new TestLogger();
        var pipeline = Pipeline.Create<int, Error>("checkout")
            .WithLogging(logger)
            .Then("ok", x => x)
            .Then("reject", _ => Result.Failure<int, Error>(Rejected))
            .Then("never", x => x)
            .Build();

        pipeline(1);

        await Assert.That(logger.Entries.Select(e => e.EventId.Id)).IsEquivalentTo([4, 5, 4, 6], CollectionOrdering.Matching);

        var failed = logger.Entries[3];
        await Assert.That(failed.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(failed.EventId.Name).IsEqualTo("PipelineStepFailed");
        await Assert.That(failed.Properties["StepName"]).IsEqualTo("reject");
        await Assert.That(failed.Properties["ErrorType"]).IsEqualTo("ValidationError");
        await Assert.That(failed.Properties["ErrorMessage"]).IsEqualTo("rejected");
        await Assert.That(failed.Message).Contains("failed after ").And.Contains("with ValidationError: rejected");
    }

    [Test]
    public async Task Name_unnamed_pipelines_and_steps()
    {
        var logger = new TestLogger();
        var pipeline = Pipeline.Create<int, Error>()
            .Then(x => x + 1)
            .WithLogging(logger)
            .Build();

        pipeline(1);

        await Assert.That(logger.Entries[0].Message).IsEqualTo("Pipeline unnamed step step_1 (#1) started");
    }

    [Test]
    public async Task Log_async_pipelines()
    {
        var logger = new TestLogger();
        var pipeline = Pipeline.Create<int, Error>("async")
            .Then("sync", x => x + 1)
            .ThenAsync("later", async x =>
            {
                await Task.Yield();
                return Result.Success<int, Error>(x + 1);
            })
            .WithLogging(logger)
            .Build();

        var result = await pipeline(0);

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(2);
        await Assert.That(logger.Entries.Select(e => (string)e.Properties["StepName"]!))
            .IsEquivalentTo(["sync", "sync", "later", "later"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Skip_the_entries_when_the_levels_are_disabled()
    {
        var logger = new TestLogger { MinimumLevel = LogLevel.Warning };
        var pipeline = Pipeline.Create<int, Error>()
            .WithLogging(logger)
            .Then("ok", x => x)
            .Build();

        pipeline(1);

        await Assert.That(logger.Entries).IsEmpty();
    }

    [Test]
    public async Task Keep_a_users_own_observer_when_logging_is_added()
    {
        var logger = new TestLogger();
        var seen = new List<string>();
        var pipeline = Pipeline.Create<int, Error>()
            .Observe(new NameObserver(seen))
            .WithLogging(logger)
            .Then("only", x => x)
            .Build();

        pipeline(1);

        await Assert.That(seen).IsEquivalentTo(["only"]);
        await Assert.That(logger.Entries).Count().IsEqualTo(2);
    }

    [Test]
    public async Task Reject_a_null_builder_or_logger()
    {
        var builder = Pipeline.Create<int, Error>();
        var asyncBuilder = builder.ThenAsync(x => Task.FromResult(Result.Success<int, Error>(x)));

        await Assert.That(() => builder.WithLogging(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => asyncBuilder.WithLogging(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => PipelineLoggingExtensions.WithLogging(
                (Pipeline.IPipelineBuilder<int, int, Error>)null!, new TestLogger()))
            .Throws<ArgumentNullException>();
        await Assert.That(() => PipelineLoggingExtensions.WithLogging(
                (Pipeline.IAsyncPipelineBuilder<int, int, Error>)null!, new TestLogger()))
            .Throws<ArgumentNullException>();
    }

    private sealed class NameObserver(List<string> names) : IPipelineObserver
    {
        public void StepStarting(PipelineStep step) => names.Add(step.StepName);

        public void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error)
        {
        }
    }
}
