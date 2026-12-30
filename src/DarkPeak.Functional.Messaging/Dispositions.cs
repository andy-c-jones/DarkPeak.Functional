namespace DarkPeak.Functional.Messaging;

/// <summary>The decision a failure leads to. Pure, so it is tested without a broker.</summary>
internal static class Dispositions
{
    internal static Disposition Decide(Error error, MessageContext context, ConsumerOptions options)
    {
        var cause = error.Cause();
        return error switch
        {
            _ when MessagingErrors.IsPermanent(error) => new DeadLetter($"Permanent: {cause.GetType().Name}", cause),

            // An outage says nothing about the message, so it never dead-letters it.
            _ when options.IsOutage(cause) => new Redeliver(Delay(error, cause, context, options)),

            _ when context.DeliveryAttempt >= options.MaxDeliveryAttempts => new DeadLetter("MaxDeliveryAttemptsExceeded", cause),
            _ => new Redeliver(Delay(error, cause, context, options)),
        };
    }

    // The delay the failing side asked for, or else the backoff for the attempt that just failed.
    private static TimeSpan Delay(Error error, Error cause, MessageContext context, ConsumerOptions options) =>
        MessagingErrors.RetryAfterOf(error) ?? MessagingErrors.RetryAfterOf(cause) ?? options.RedeliveryBackoff(context.DeliveryAttempt);

    // For a request handler: which failures are an answer for the waiting caller rather than a reason to retry.
    internal static bool IsReply(Error error) => error is not (TransientError or CircuitBreakerOpenError or RateLimitError or InternalError);
}
