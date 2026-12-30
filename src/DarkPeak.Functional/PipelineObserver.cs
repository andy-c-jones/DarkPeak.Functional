namespace DarkPeak.Functional;

/// <summary>
/// Identifies one step of a <see cref="Pipeline"/> execution.
/// </summary>
/// <param name="PipelineName">The pipeline name, or <see langword="null"/> when the pipeline was created without one.</param>
/// <param name="StepName">The step name. Steps added without a name are called <c>step_1</c>, <c>step_2</c> and so on.</param>
/// <param name="StepIndex">The 1-based position of the step in the pipeline.</param>
public readonly record struct PipelineStep(string? PipelineName, string StepName, int StepIndex);

/// <summary>
/// Observes the steps of a <see cref="Pipeline"/> as they run, for example to log them.
/// </summary>
/// <remarks>
/// <para>
/// An observer is only called for steps that actually run: when a step fails, the later steps are skipped
/// and are not reported. Both methods run on the thread that executes the step, so keep them fast.
/// An exception thrown by an observer propagates to the caller of the pipeline.
/// </para>
/// <para>
/// Exceptions thrown by a step itself propagate unchanged and are not reported to
/// <see cref="StepCompleted"/>; only <see cref="Result{T, TError}"/> outcomes are.
/// </para>
/// </remarks>
public interface IPipelineObserver
{
    /// <summary>
    /// Called immediately before a step runs.
    /// </summary>
    /// <param name="step">The step that is about to run.</param>
    void StepStarting(PipelineStep step);

    /// <summary>
    /// Called after a step returns, whether it succeeded or failed.
    /// </summary>
    /// <param name="step">The step that ran.</param>
    /// <param name="elapsed">How long the step took.</param>
    /// <param name="error">The error when the step returned a failure; otherwise <see langword="null"/>.</param>
    void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error);
}
