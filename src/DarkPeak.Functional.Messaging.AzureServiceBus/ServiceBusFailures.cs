using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>What a consumer's receive loop does about an exception.</summary>
internal enum ConsumerFailure
{
    /// <summary>The connection or the service is unhealthy: back off and try again, and report <see cref="ConsumerState.Recovering"/>.</summary>
    Transient,

    /// <summary>Another receiver holds the session: try again at once.</summary>
    Contended,

    /// <summary>The session lock is gone: cancel the session's deliveries and accept a session again.</summary>
    SessionLost,

    /// <summary>The consumer cannot work until somebody fixes the cause: report <see cref="ConsumerState.Faulted"/>.</summary>
    Fatal,
}

/// <summary>
/// Classifies exceptions of the Service Bus SDK and turns them into the transport's <see cref="Error"/>s. The messages the SDK puts in its
/// exceptions can contain session ids, entity paths and tracking ids, so neither a log line nor an error carries them: both say what
/// failed (<see cref="Reason"/>, a stable <c>Code</c>) and where (the queue name the caller configured).
/// </summary>
internal static class ServiceBusFailures
{
    /// <summary>The name of the service in the errors the transport reports.</summary>
    public const string ServiceName = "Azure Service Bus";

    /// <summary>Decides how a receive loop reacts to an exception.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The classification.</returns>
    public static ConsumerFailure Classify(Exception exception) => exception switch
    {
        ServiceBusException { Reason: ServiceBusFailureReason.SessionLockLost } => ConsumerFailure.SessionLost,
        ServiceBusException { Reason: ServiceBusFailureReason.SessionCannotBeLocked } => ConsumerFailure.Contended,
        ServiceBusException { IsTransient: true } => ConsumerFailure.Transient,
        ServiceBusException { Reason: ServiceBusFailureReason.MessageLockLost } => ConsumerFailure.Transient,
        ServiceBusException => ConsumerFailure.Fatal,
        UnauthorizedAccessException => ConsumerFailure.Fatal,
        ArgumentException or InvalidOperationException or NotSupportedException or ObjectDisposedException => ConsumerFailure.Fatal,
        _ => ConsumerFailure.Transient,
    };

    /// <summary>Says whether an exception means a lock (a message lock or a session lock) is gone.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns><c>true</c> when the lock was lost.</returns>
    public static bool IsLockLost(Exception exception) =>
        exception is ServiceBusException { Reason: ServiceBusFailureReason.MessageLockLost or ServiceBusFailureReason.SessionLockLost };

    /// <summary>
    /// Says whether an exception shows that the entity can never be used as configured: it is missing or disabled, the credential is refused, or the
    /// service (or the SDK) rejects the kind of receiver outright, which is what a session receiver on a queue without sessions, or the reverse, does.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns><c>true</c> for a definite configuration problem.</returns>
    public static bool IsMisconfiguration(Exception exception) => exception is
        UnauthorizedAccessException
        or (InvalidOperationException and not ObjectDisposedException)
        or ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityNotFound or ServiceBusFailureReason.MessagingEntityDisabled }
        or ServiceBusException { Reason: ServiceBusFailureReason.GeneralError, IsTransient: false };

    /// <summary>Names the failure for a log line: the SDK's failure reason, or the exception type.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>A short label that never contains data from the message.</returns>
    public static string Reason(Exception exception) => exception switch
    {
        ServiceBusException sb => sb.Reason.ToString(),
        UnauthorizedAccessException => "Unauthorized",
        _ => exception.GetType().Name,
    };

    /// <summary>Builds the failure of a send.</summary>
    /// <param name="exception">What the SDK threw.</param>
    /// <param name="destination">The queue or topic the message was addressed to.</param>
    /// <returns>A <see cref="PublishError"/>.</returns>
    public static PublishError ToPublishError(Exception exception, string destination)
    {
        var (code, text) = Describe(exception);
        return new PublishError
        {
            Destination = destination,
            Code = code,
            Message = $"{ServiceName} did not accept the message for '{destination}': {text}.",
            Metadata = Metadata(exception),
        };
    }

    /// <summary>Builds the failure of a message that does not fit in an empty batch.</summary>
    /// <param name="destination">The queue or topic.</param>
    /// <returns>A <see cref="PublishError"/>.</returns>
    public static PublishError TooLarge(string destination) => new()
    {
        Destination = destination,
        Code = "MESSAGE_TOO_LARGE",
        Message = $"{ServiceName} did not accept the message for '{destination}': it is larger than a batch (the entity or the tier limit) allows.",
    };

    /// <summary>Builds the error of a failed start of a consumer, of a reply channel or of a dead-letter operation.</summary>
    /// <param name="exception">What the SDK threw.</param>
    /// <param name="queue">The queue involved.</param>
    /// <returns>A <see cref="MessagingConfigurationError"/> for a configuration problem, else an <see cref="ExternalServiceError"/>.</returns>
    public static Error ToConsumerError(Exception exception, string queue)
    {
        var (code, text) = Describe(exception);
        var message = $"{ServiceName} failed for queue '{queue}': {text}.";
        return IsMisconfiguration(exception)
            ? new MessagingConfigurationError { Code = code, Message = message, Metadata = Metadata(exception) }
            : new ExternalServiceError { Code = code, Message = message, ServiceName = ServiceName, Metadata = Metadata(exception) };
    }

    private static (string Code, string Text) Describe(Exception exception) => exception switch
    {
        ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityNotFound } =>
            ("ENTITY_NOT_FOUND", "the queue or topic does not exist (the transport never creates entities)"),
        ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityDisabled } =>
            ("ENTITY_DISABLED", "the queue or topic is disabled"),
        ServiceBusException { Reason: ServiceBusFailureReason.MessageSizeExceeded } =>
            ("MESSAGE_TOO_LARGE", "the message is larger than the entity or the tier allows"),
        ServiceBusException { Reason: ServiceBusFailureReason.QuotaExceeded } =>
            ("QUOTA_EXCEEDED", "the entity is full or a quota is exhausted"),
        ServiceBusException { Reason: ServiceBusFailureReason.ServiceBusy } =>
            ("SERVER_BUSY", "the service is busy"),
        ServiceBusException { Reason: ServiceBusFailureReason.ServiceTimeout } =>
            ("TIMEOUT", "the service did not answer in time"),
        ServiceBusException { Reason: ServiceBusFailureReason.ServiceCommunicationProblem } =>
            ("COMMUNICATION_ERROR", "the connection to the service failed"),
        ServiceBusException { Reason: ServiceBusFailureReason.MessageLockLost } =>
            ("LOCK_LOST", "the lock on the message expired or the message is already settled"),
        ServiceBusException { Reason: ServiceBusFailureReason.SessionLockLost } =>
            ("SESSION_LOCK_LOST", "the session lock expired"),
        ServiceBusException { Reason: ServiceBusFailureReason.SessionCannotBeLocked } =>
            ("SESSION_LOCKED", "another receiver holds the session"),
        ServiceBusException { Reason: ServiceBusFailureReason.GeneralError } or (InvalidOperationException and not ObjectDisposedException) =>
            ("BROKER_REJECTED", "the service rejected the request; a queue that requires sessions needs an ordering key on every message, and an ordered consumer needs such a queue"),
        ServiceBusException =>
            ("BROKER_ERROR", "the service reported an error"),
        UnauthorizedAccessException =>
            ("UNAUTHORIZED", "the credential was refused or lacks the Send or Listen right on the entity"),
        OperationCanceledException =>
            ("TIMEOUT", "the operation timed out"),
        _ =>
            ("UNKNOWN", $"{exception.GetType().Name}"),
    };

    private static Dictionary<string, object> Metadata(Exception exception) => new()
    {
        ["reason"] = Reason(exception),
        ["transient"] = exception is ServiceBusException { IsTransient: true },
    };
}
