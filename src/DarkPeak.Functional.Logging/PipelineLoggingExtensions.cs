using Microsoft.Extensions.Logging;
using static DarkPeak.Functional.Pipeline;

namespace DarkPeak.Functional.Logging;

/// <summary>
/// <c>WithLogging</c> extensions that log the steps of a <see cref="Pipeline"/> through an <see cref="ILogger"/>.
/// </summary>
/// <remarks>
/// <para>
/// Logging is added as a pipeline observer, so it composes with observers you add yourself and applies to
/// every step of the pipeline whatever the order of the builder calls.
/// </para>
/// <para>
/// A step logs when it starts and when it completes: 4 <c>PipelineStepStarted</c> (Debug),
/// 5 <c>PipelineStepSucceeded</c> (Debug) and 6 <c>PipelineStepFailed</c> (Warning), each with the
/// pipeline name, step name and step index as structured properties. Name the pipeline and its steps
/// to make the output readable; unnamed pipelines log as <c>unnamed</c> and unnamed steps as <c>step_1</c>,
/// <c>step_2</c> and so on.
/// </para>
/// <para>
/// Only <see cref="Result{T, TError}"/> outcomes are logged. An exception thrown by a step propagates
/// unchanged and is not logged by the pipeline.
/// </para>
/// </remarks>
public static class PipelineLoggingExtensions
{
    /// <summary>
    /// Logs the start and completion of every step, with the duration and any failure.
    /// </summary>
    /// <typeparam name="TInput">The original input type.</typeparam>
    /// <typeparam name="TCurrent">The current output type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="builder">The pipeline builder.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>A new pipeline builder that also logs its steps.</returns>
    public static IPipelineBuilder<TInput, TCurrent, TError> WithLogging<TInput, TCurrent, TError>(
        this IPipelineBuilder<TInput, TCurrent, TError> builder, ILogger logger)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);

        return builder.Observe(new LoggingPipelineObserver(logger));
    }

    /// <summary>
    /// Logs the start and completion of every step, with the duration and any failure.
    /// </summary>
    /// <typeparam name="TInput">The original input type.</typeparam>
    /// <typeparam name="TCurrent">The current output type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="builder">The async pipeline builder.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>A new async pipeline builder that also logs its steps.</returns>
    public static IAsyncPipelineBuilder<TInput, TCurrent, TError> WithLogging<TInput, TCurrent, TError>(
        this IAsyncPipelineBuilder<TInput, TCurrent, TError> builder, ILogger logger)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);

        return builder.Observe(new LoggingPipelineObserver(logger));
    }

    private sealed class LoggingPipelineObserver(ILogger logger) : IPipelineObserver
    {
        private const string Unnamed = "unnamed";

        public void StepStarting(PipelineStep step) =>
            LogMessages.PipelineStepStarted(logger, step.PipelineName ?? Unnamed, step.StepName, step.StepIndex);

        public void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error)
        {
            var pipelineName = step.PipelineName ?? Unnamed;

            if (error is null)
            {
                LogMessages.PipelineStepSucceeded(
                    logger, pipelineName, step.StepName, step.StepIndex, elapsed.TotalMilliseconds);
            }
            else
            {
                LogMessages.PipelineStepFailed(
                    logger, pipelineName, step.StepName, step.StepIndex, elapsed.TotalMilliseconds,
                    LogMessages.ErrorType(error), error.Message);
            }
        }
    }
}
