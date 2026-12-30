using Mediator;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// Exception handler that catches unhandled exceptions thrown during message handling
/// and converts them into <see cref="Failure{T, TError}"/> with an <see cref="InternalError"/>.
/// This prevents exceptions from propagating out of the mediator pipeline, ensuring all
/// responses are expressed as <see cref="Result{T, TError}"/>.
/// </summary>
/// <remarks>
/// <typeparamref name="TResponse"/> is constrained to <c>Result&lt;T, Error&gt;</c> through
/// <see cref="IFailable{TSelf, TError}"/>. That lets the container close this open generic handler for every
/// message that returns a <see cref="Result{T, TError}"/>, and skip the others.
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
    /// instead of letting it escape the pipeline.
    /// </summary>
    /// <param name="message">The message whose handling threw.</param>
    /// <param name="exception">The unhandled exception.</param>
    /// <param name="cancellationToken">The cancellation token for the operation.</param>
    /// <returns>A handled result containing a <see cref="Failure{T, TError}"/> with the <see cref="InternalError"/>.</returns>
    protected override ValueTask<ExceptionHandlingResult<TResponse>> Handle(
        TMessage message,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var error = new InternalError
        {
            Message = exception.Message,
            ExceptionType = exception.GetType().Name
        };

        return Handled(TResponse.Fail(error));
    }
}
