using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

public sealed class ServiceBusFailuresShould
{
    [Test]
    [Arguments(ServiceBusFailureReason.SessionLockLost, "SessionLost")]
    [Arguments(ServiceBusFailureReason.SessionCannotBeLocked, "Contended")]
    [Arguments(ServiceBusFailureReason.ServiceBusy, "Transient")]
    [Arguments(ServiceBusFailureReason.ServiceTimeout, "Transient")]
    [Arguments(ServiceBusFailureReason.ServiceCommunicationProblem, "Transient")]
    [Arguments(ServiceBusFailureReason.MessageLockLost, "Transient")]
    [Arguments(ServiceBusFailureReason.MessagingEntityNotFound, "Fatal")]
    [Arguments(ServiceBusFailureReason.MessagingEntityDisabled, "Fatal")]
    [Arguments(ServiceBusFailureReason.GeneralError, "Fatal")]
    public async Task Classify_a_service_bus_failure_for_the_receive_loop(ServiceBusFailureReason reason, string expected)
    {
        var failure = ServiceBusFailures.Classify(new ServiceBusException("failed", reason));

        await Assert.That(failure.ToString()).IsEqualTo(expected);
    }

    [Test]
    public async Task Classify_other_exceptions_for_the_receive_loop()
    {
        await Assert.That(ServiceBusFailures.Classify(new UnauthorizedAccessException()).ToString()).IsEqualTo("Fatal");
        await Assert.That(ServiceBusFailures.Classify(new InvalidOperationException()).ToString()).IsEqualTo("Fatal");
        await Assert.That(ServiceBusFailures.Classify(new ArgumentOutOfRangeException("x")).ToString()).IsEqualTo("Fatal");
        await Assert.That(ServiceBusFailures.Classify(new IOException()).ToString()).IsEqualTo("Transient");
        await Assert.That(ServiceBusFailures.Classify(new TimeoutException()).ToString()).IsEqualTo("Transient");
    }

    [Test]
    public async Task Recognise_a_lock_that_is_gone()
    {
        await Assert.That(ServiceBusFailures.IsLockLost(new ServiceBusException("x", ServiceBusFailureReason.MessageLockLost))).IsTrue();
        await Assert.That(ServiceBusFailures.IsLockLost(new ServiceBusException("x", ServiceBusFailureReason.SessionLockLost))).IsTrue();
        await Assert.That(ServiceBusFailures.IsLockLost(new ServiceBusException("x", ServiceBusFailureReason.ServiceBusy))).IsFalse();
        await Assert.That(ServiceBusFailures.IsLockLost(new IOException())).IsFalse();
    }

    [Test]
    public async Task Treat_only_a_definite_configuration_problem_as_misconfiguration()
    {
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new ServiceBusException("x", ServiceBusFailureReason.MessagingEntityNotFound))).IsTrue();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new ServiceBusException("x", ServiceBusFailureReason.MessagingEntityDisabled))).IsTrue();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new ServiceBusException("x", ServiceBusFailureReason.GeneralError))).IsTrue();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new UnauthorizedAccessException())).IsTrue();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new InvalidOperationException())).IsTrue();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new ObjectDisposedException("x"))).IsFalse();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new ServiceBusException("x", ServiceBusFailureReason.ServiceBusy))).IsFalse();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new ServiceBusException("x", ServiceBusFailureReason.ServiceTimeout))).IsFalse();
        await Assert.That(ServiceBusFailures.IsMisconfiguration(new IOException())).IsFalse();
    }

    [Test]
    public async Task Name_a_failure_without_quoting_the_exception()
    {
        await Assert.That(ServiceBusFailures.Reason(new ServiceBusException("secret-session-42 at sb://host/queue", ServiceBusFailureReason.GeneralError)))
            .IsEqualTo("GeneralError");
        await Assert.That(ServiceBusFailures.Reason(new UnauthorizedAccessException("secret"))).IsEqualTo("Unauthorized");
        await Assert.That(ServiceBusFailures.Reason(new IOException("secret"))).IsEqualTo("IOException");
    }

    [Test]
    public async Task Build_a_publish_error_that_never_carries_the_sdks_text()
    {
        var error = ServiceBusFailures.ToPublishError(
            new ServiceBusException("secret-session-42 at sb://host/queue", ServiceBusFailureReason.MessagingEntityNotFound), "orders");

        await Assert.That(error.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(error.Destination).IsEqualTo("orders");
        await Assert.That(error.Message).Contains("orders");
        await Assert.That(error.Message).DoesNotContain("secret");
        await Assert.That(error.Metadata!["reason"]).IsEqualTo("MessagingEntityNotFound");
        await Assert.That((bool)error.Metadata!["transient"]).IsFalse();
    }

    [Test]
    [Arguments(ServiceBusFailureReason.MessageSizeExceeded, "MESSAGE_TOO_LARGE")]
    [Arguments(ServiceBusFailureReason.QuotaExceeded, "QUOTA_EXCEEDED")]
    [Arguments(ServiceBusFailureReason.ServiceBusy, "SERVER_BUSY")]
    [Arguments(ServiceBusFailureReason.ServiceTimeout, "TIMEOUT")]
    [Arguments(ServiceBusFailureReason.ServiceCommunicationProblem, "COMMUNICATION_ERROR")]
    [Arguments(ServiceBusFailureReason.GeneralError, "BROKER_REJECTED")]
    public async Task Give_every_publish_failure_a_stable_code(ServiceBusFailureReason reason, string code)
    {
        var error = ServiceBusFailures.ToPublishError(new ServiceBusException("failed", reason), "orders");

        await Assert.That(error.Code).IsEqualTo(code);
    }

    [Test]
    public async Task Report_a_problem_only_a_person_can_fix_as_configuration_and_the_rest_as_an_external_failure()
    {
        var missing = ServiceBusFailures.ToConsumerError(new ServiceBusException("secret", ServiceBusFailureReason.MessagingEntityNotFound), "orders");
        var refused = ServiceBusFailures.ToConsumerError(new UnauthorizedAccessException("secret"), "orders");
        var busy = ServiceBusFailures.ToConsumerError(new ServiceBusException("secret", ServiceBusFailureReason.ServiceBusy), "orders");

        await Assert.That(missing).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(missing.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(refused).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(refused.Code).IsEqualTo("UNAUTHORIZED");
        await Assert.That(busy).IsTypeOf<ExternalServiceError>();
        await Assert.That(((ExternalServiceError)busy).ServiceName).IsEqualTo(ServiceBusFailures.ServiceName);
        await Assert.That(missing.Message).DoesNotContain("secret");
        await Assert.That(refused.Message).DoesNotContain("secret");
        await Assert.That(busy.Message).DoesNotContain("secret");
    }

    [Test]
    public async Task Describe_a_message_that_does_not_fit_in_a_batch()
    {
        var error = ServiceBusFailures.TooLarge("orders");

        await Assert.That(error.Code).IsEqualTo("MESSAGE_TOO_LARGE");
        await Assert.That(error.Destination).IsEqualTo("orders");
    }
}
