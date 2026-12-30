using Mediator;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// Pipeline behavior that validates messages implementing <see cref="IValidate"/> before
/// the handler executes. If validation fails, the pipeline short-circuits and returns
/// a <see cref="Failure{T, TError}"/> containing the <see cref="ValidationError"/>.
/// </summary>
/// <remarks>
/// <typeparamref name="TResponse"/> is constrained to <c>Result&lt;T, Error&gt;</c> through
/// <see cref="IFailable{TSelf, TError}"/>. That lets the container close this open generic behavior for every
/// message that returns a <see cref="Result{T, TError}"/> and implements <see cref="IValidate"/>, and skip the others.
/// </remarks>
/// <typeparam name="TMessage">The message type, which must implement <see cref="IValidate"/>.</typeparam>
/// <typeparam name="TResponse">The response type, which must be a <see cref="Result{T, TError}"/> with an <see cref="Error"/> error.</typeparam>
public sealed class ResultValidationBehavior<TMessage, TResponse>
    : IPipelineBehavior<TMessage, TResponse>
    where TMessage : notnull, IMessage, IValidate
    where TResponse : IFailable<TResponse, Error>
{
    /// <summary>
    /// Validates the message and short-circuits with a failed result when it is invalid;
    /// otherwise calls the next step in the pipeline.
    /// </summary>
    /// <param name="message">The message to validate.</param>
    /// <param name="next">The next step in the pipeline.</param>
    /// <param name="cancellationToken">The cancellation token for the operation.</param>
    /// <returns>A <see cref="Failure{T, TError}"/> with the <see cref="ValidationError"/> when the message is invalid, otherwise the result of <paramref name="next"/>.</returns>
    public ValueTask<TResponse> Handle(
        TMessage message,
        MessageHandlerDelegate<TMessage, TResponse> next,
        CancellationToken cancellationToken)
    {
        if (!message.IsValid(out var error))
            return new ValueTask<TResponse>(TResponse.Fail(error));

        return next(message, cancellationToken);
    }
}
