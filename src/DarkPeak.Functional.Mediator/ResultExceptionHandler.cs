using Mediator;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// Exception handler that catches unhandled exceptions thrown during message handling
/// and converts them into <see cref="Failure{T, TError}"/> with an <see cref="InternalError"/>,
/// so failures reach the caller as a <see cref="Result{T, TError}"/> instead of an exception.
/// The caller's own cancellation is the exception: it is rethrown unchanged.
/// </summary>
/// <remarks>
/// <para>
/// <typeparamref name="TResponse"/> is constrained to <c>Result&lt;T, Error&gt;</c> through
/// <see cref="IFailable{TSelf, TError}"/>. That lets the container close this open generic handler for every
/// message that returns a <see cref="Result{T, TError}"/>, and skip the others.
/// </para>
/// <para>
/// An <see cref="OperationCanceledException"/> (including a <see cref="TaskCanceledException"/>) thrown while the
/// request's cancellation token is cancelled is not converted: it propagates to the caller, and to an outer
/// <see cref="ResultTelemetryBehavior{TMessage, TResponse}"/>, which records the request as cancelled rather than
/// failed. An <see cref="OperationCanceledException"/> thrown while the token is not cancelled, such as a timeout
/// inside the handler, becomes a <see cref="Failure{T, TError}"/> like any other exception.
/// </para>
/// </remarks>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="TResponse">The response type, which must be a <see cref="Result{T, TError}"/> with an <see cref="Error"/> error.</typeparam>
public sealed class ResultExceptionHandler<TMessage, TResponse>
    : MessageExceptionHandler<TMessage, TResponse>
    where TMessage : notnull, IMessage
    where TResponse : IFailable<TResponse, Error>
{
    /// <summary>
    /// Converts the exception into a failed result carrying an <see cref="InternalError"/>
    /// instead of letting it escape the pipeline, unless it is the caller's cancellation.
    /// </summary>
    /// <param name="message">The message whose handling threw.</param>
    /// <param name="exception">The unhandled exception.</param>
    /// <param name="cancellationToken">The cancellation token for the operation.</param>
    /// <returns>
    /// Not handled, so the exception is rethrown, when <paramref name="exception"/> is an
    /// <see cref="OperationCanceledException"/> and <paramref name="cancellationToken"/> is cancelled; otherwise a
    /// handled result containing a <see cref="Failure{T, TError}"/> with the <see cref="InternalError"/>.
    /// </returns>
    protected override ValueTask<ExceptionHandlingResult<TResponse>> Handle(
        TMessage message,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            return NotHandled;

        var error = new InternalError
        {
            Message = exception.Message,
            ExceptionType = exception.GetType().Name
        };

        return Handled(TResponse.Fail(error));
    }
}
