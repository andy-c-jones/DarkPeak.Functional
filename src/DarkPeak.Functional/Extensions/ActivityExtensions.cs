using System.Diagnostics;

namespace DarkPeak.Functional.Extensions;

/// <summary>
/// Records failed <see cref="Result{T, TError}"/> values and <see cref="Error"/>s on an <see cref="Activity"/>
/// so they show up in distributed traces.
/// </summary>
/// <remarks>
/// <para>
/// A recorded error sets the activity status to <see cref="ActivityStatusCode.Error"/> and the
/// <c>error.type</c> attribute to the <see cref="Error"/> subtype name (for example <c>NotFoundError</c>),
/// following the OpenTelemetry semantic conventions: a low-cardinality identifier for the class of error.
/// The error message is deliberately not recorded, because messages often contain identifiers or other
/// data you may not want in a tracing backend. Log it with <c>DarkPeak.Functional.Logging</c> if you need it.
/// </para>
/// <para>
/// Every method is a no-op when there is no activity, which is the case when no tracer is listening.
/// A successful result leaves the status unset, as the conventions leave <c>Ok</c> to the application.
/// </para>
/// </remarks>
public static class ActivityExtensions
{
    /// <summary>
    /// Marks the activity as failed with the specified error.
    /// </summary>
    /// <param name="activity">The activity to record on. Nothing happens when it is <see langword="null"/>.</param>
    /// <param name="error">The error to record.</param>
    /// <returns>The same activity, for chaining.</returns>
    public static Activity? RecordError(this Activity? activity, Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        if (activity is null)
            return null;

        activity.SetStatus(ActivityStatusCode.Error);
        activity.SetTag(ErrorTypeTag, error.GetType().Name);
        return activity;
    }

    /// <summary>
    /// Records the error on an activity when the result is a failure. A success is left untouched.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="result">The result to inspect.</param>
    /// <param name="activity">The activity to record on. Defaults to <see cref="Activity.Current"/>.</param>
    /// <returns>The original result, unchanged.</returns>
    public static Result<T, TError> RecordFailure<T, TError>(
        this Result<T, TError> result, Activity? activity = null)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result is Failure<T, TError>(var error))
            (activity ?? Activity.Current).RecordError(error);

        return result;
    }

    /// <summary>
    /// Awaits the result and records the error on an activity when it is a failure.
    /// A success is left untouched.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="activity">The activity to record on. Defaults to <see cref="Activity.Current"/> after the await.</param>
    /// <returns>The original result, unchanged.</returns>
    public static async Task<Result<T, TError>> RecordFailure<T, TError>(
        this Task<Result<T, TError>> task, Activity? activity = null)
        where TError : Error =>
        (await task).RecordFailure(activity);

    internal const string ErrorTypeTag = "error.type";
}
