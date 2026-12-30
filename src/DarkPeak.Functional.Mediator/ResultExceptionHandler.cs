using Mediator;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// Exception handler that catches unhandled exceptions thrown during message handling
/// and converts them into <see cref="Failure{T, TError}"/> with an <see cref="InternalError"/>.
/// This prevents exceptions from propagating out of the mediator pipeline, ensuring all
/// responses are expressed as <see cref="Result{T, TError}"/>.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="T">The success type of the <see cref="Result{T, TError}"/> response.</typeparam>
public sealed class ResultExceptionHandler<TMessage, T>
    : MessageExceptionHandler<TMessage, Result<T, Error>>
    where TMessage : notnull, IMessage
{
    /// <summary>
    /// Converts the exception into a failed result carrying an <see cref="InternalError"/>
    /// instead of letting it escape the pipeline.
    /// </summary>
    /// <param name="message">The message whose handling threw.</param>
    /// <param name="exception">The unhandled exception.</param>
    /// <param name="cancellationToken">The cancellation token for the operation.</param>
    /// <returns>A handled result containing a <see cref="Failure{T, TError}"/> with the <see cref="InternalError"/>.</returns>
    protected override ValueTask<ExceptionHandlingResult<Result<T, Error>>> Handle(
        TMessage message,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var error = new InternalError
        {
            Message = exception.Message,
            ExceptionType = exception.GetType().Name
        };

        return Handled(Result.Failure<T, Error>(error));
    }
}
