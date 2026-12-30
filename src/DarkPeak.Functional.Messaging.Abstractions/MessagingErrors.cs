namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Classification helpers that decide what a failure means for a message. They are pure, so the same answers drive the
/// consumer runtime, a handler that wants to mark its own failures, and tests.
/// </summary>
public static class MessagingErrors
{
    /// <summary>Marks a failure as one to retry, optionally after a delay.</summary>
    /// <param name="error">The failure.</param>
    /// <param name="retryAfter">How long the broker should wait before redelivering; <c>null</c> uses the consumer's backoff.</param>
    /// <returns>A <see cref="TransientError"/> that wraps <paramref name="error"/>.</returns>
    public static Error AsTransient(this Error error, TimeSpan? retryAfter = null) =>
        new TransientError { Message = error.Message, Code = error.Code, Cause = error, RetryAfter = retryAfter };

    /// <summary>Marks a failure as one that can never succeed, so the message is dead-lettered without further attempts.</summary>
    /// <param name="error">The failure.</param>
    /// <returns>A <see cref="PermanentError"/> that wraps <paramref name="error"/>.</returns>
    public static Error AsPermanent(this Error error) =>
        new PermanentError { Message = error.Message, Code = error.Code, Cause = error };

    /// <summary>Removes the <see cref="TransientError"/> and <see cref="PermanentError"/> wrappers and returns the failure underneath.</summary>
    /// <param name="error">The failure.</param>
    /// <returns>The innermost cause.</returns>
    public static Error Cause(this Error error) => error switch
    {
        TransientError transient => transient.Cause.Cause(),
        PermanentError permanent => permanent.Cause.Cause(),
        _ => error,
    };

    /// <summary>
    /// The default classification: a <see cref="PermanentError"/>, <see cref="DeserializationError"/>,
    /// <see cref="ValidationError"/> or <see cref="BadRequestError"/> can never succeed on a retry. Every other error is transient,
    /// because a dead-lettered message can be replayed and a dropped one cannot. That includes an <see cref="UnknownMessageTypeError"/>:
    /// a publisher that is deployed before its consumers sends types the consumers do not know yet, so such a message is retried up to the
    /// delivery limit first and only then dead-lettered. A payload that cannot be read is different, and permanent at once.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <returns><c>true</c> when the message should be dead-lettered at once.</returns>
    public static bool IsPermanent(Error error) => error switch
    {
        PermanentError or DeserializationError or ValidationError or BadRequestError => true,
        _ => false,
    };

    /// <summary>
    /// The delay the failing side asked for, read from a <see cref="TransientError"/>, a <see cref="RateLimitError"/> or
    /// a <see cref="CircuitBreakerOpenError"/>.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <returns>The requested delay, or <c>null</c> when the error does not carry one.</returns>
    public static TimeSpan? RetryAfterOf(Error error) => error switch
    {
        TransientError { RetryAfter: { } after } => after,
        RateLimitError { RetryAfter: { } after } => after,
        CircuitBreakerOpenError { RetryAfter: { } after } => after,
        _ => null,
    };

    /// <summary>
    /// For <c>RetryPolicy.WithRetryWhen</c>: retry now, unless the error is permanent, the failing side asked for a later
    /// retry, or a local protection (an open circuit, an exhausted rate limit) denied the call, because retrying at once
    /// only bounces off it.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <returns><c>true</c> when an immediate in-process retry can help.</returns>
    public static bool IsRetryableInProcess(Error error) => error switch
    {
        TransientError { RetryAfter: not null } => false,
        CircuitBreakerOpenError or RateLimitError => false,
        _ => !IsPermanent(error),
    };

    /// <summary>
    /// Prepares an error to cross a service boundary, such as a reply or a dead-letter header. An <see cref="InternalError"/>
    /// loses its message, because an unexpected exception's message is internal detail, and a stack trace in the metadata
    /// is dropped. This also holds for an <see cref="InternalError"/> inside a <see cref="TransientError"/> or
    /// <see cref="PermanentError"/>, whose own message (copied from the cause by <see cref="AsTransient"/> and <see cref="AsPermanent"/>)
    /// is replaced too. The original error is not changed.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <returns>An error that is safe to send to another service.</returns>
    public static Error ForTheWire(this Error error) => error switch
    {
        InternalError => new InternalError
        {
            Message = "The request could not be processed.",
            Code = error.Code ?? "REQUEST_FAILED",
        },
        TransientError transient => WithoutStackTrace(transient with
        {
            Cause = transient.Cause.ForTheWire(),
            Message = SafeMessage(transient.Message, transient.Cause),
        }),
        PermanentError permanent => WithoutStackTrace(permanent with
        {
            Cause = permanent.Cause.ForTheWire(),
            Message = SafeMessage(permanent.Message, permanent.Cause),
        }),
        _ => WithoutStackTrace(error),
    };

    // A wrapper normally copies the message of its cause, so a cause that is made safe makes the wrapper's copy safe too.
    private static string SafeMessage(string wrapperMessage, Error cause) =>
        cause.Cause() is InternalError ? cause.ForTheWire().Message : wrapperMessage;

    private static Error WithoutStackTrace(Error error) =>
        error is { Metadata: { } metadata } && metadata.ContainsKey("StackTrace")
            ? error with { Metadata = metadata.Where(pair => pair.Key != "StackTrace").ToDictionary() }
            : error;
}
