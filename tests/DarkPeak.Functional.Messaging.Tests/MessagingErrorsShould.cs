using System.Text.Json;

namespace DarkPeak.Functional.Messaging.Tests;

public sealed class MessagingErrorsShould
{
    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddMessagingErrorTypes();

    [Test]
    public async Task Round_trip_every_messaging_error_through_its_stable_discriminator()
    {
        Error[] errors =
        [
            new DeserializationError { Message = "bad", Code = "DESERIALIZATION", ContentType = "application/json", Path = "$.id", LineNumber = 1, BytePositionInLine = 7 },
            new PublishError { Message = "no route", Destination = "orders" },
            new UnknownMessageTypeError { Message = "unknown", TypeName = "order.placed" },
            new MessagingConfigurationError { Message = "no sessions" },
            new TransientError { Message = "later", Cause = new ExternalServiceError { Message = "down" }, RetryAfter = TimeSpan.FromSeconds(3) },
            new PermanentError { Message = "never", Cause = new ConflictError { Message = "exists" } },
        ];
        string[] discriminators = ["deserialization", "publish", "unknownMessageType", "messagingConfiguration", "transient", "permanent"];

        for (var i = 0; i < errors.Length; i++)
        {
            var text = JsonSerializer.Serialize(errors[i], Json);
            await Assert.That(text).Contains($"\"$type\":\"{discriminators[i]}\"");
            await Assert.That(JsonSerializer.Deserialize<Error>(text, Json)).IsEqualTo(errors[i]);
        }
    }

    [Test]
    public async Task Read_a_messaging_error_that_was_wrapped_by_another_error()
    {
        Error wrapped = new TransientError { Message = "later", Cause = new PublishError { Message = "no route", Destination = "orders" } };

        var read = JsonSerializer.Deserialize<Error>(JsonSerializer.Serialize(wrapped, Json), Json);

        await Assert.That(((TransientError)read!).Cause).IsTypeOf<PublishError>();
    }

    [Test]
    public async Task Treat_only_an_unreadable_payload_and_explicit_or_validation_errors_as_permanent()
    {
        await Assert.That(MessagingErrors.IsPermanent(new DeserializationError { Message = "x" })).IsTrue();
        await Assert.That(MessagingErrors.IsPermanent(new ValidationError { Message = "x" })).IsTrue();
        await Assert.That(MessagingErrors.IsPermanent(new BadRequestError { Message = "x" })).IsTrue();
        await Assert.That(MessagingErrors.IsPermanent(new InternalError { Message = "x" }.AsPermanent())).IsTrue();
    }

    [Test]
    public async Task Retry_an_unknown_message_type_and_every_other_error_before_giving_up()
    {
        await Assert.That(MessagingErrors.IsPermanent(new UnknownMessageTypeError { Message = "x" })).IsFalse();
        await Assert.That(MessagingErrors.IsPermanent(new ExternalServiceError { Message = "x" })).IsFalse();
        await Assert.That(MessagingErrors.IsPermanent(new NotFoundError { Message = "x" })).IsFalse();
        await Assert.That(MessagingErrors.IsPermanent(new UnauthorizedError { Message = "x" })).IsFalse();
        await Assert.That(MessagingErrors.IsPermanent(new ForbiddenError { Message = "x" })).IsFalse();
        await Assert.That(MessagingErrors.IsPermanent(new RateLimitError { Message = "x" })).IsFalse();
    }

    [Test]
    public async Task Read_the_delay_the_failing_side_asked_for()
    {
        await Assert.That(MessagingErrors.RetryAfterOf(new InternalError { Message = "x" }.AsTransient(TimeSpan.FromSeconds(4)))).IsEqualTo(TimeSpan.FromSeconds(4));
        await Assert.That(MessagingErrors.RetryAfterOf(new RateLimitError { Message = "x", RetryAfter = TimeSpan.FromSeconds(2) })).IsEqualTo(TimeSpan.FromSeconds(2));
        await Assert.That(MessagingErrors.RetryAfterOf(new CircuitBreakerOpenError { Message = "x", RetryAfter = TimeSpan.FromSeconds(9) })).IsEqualTo(TimeSpan.FromSeconds(9));
        await Assert.That(MessagingErrors.RetryAfterOf(new InternalError { Message = "x" })).IsNull();
    }

    [Test]
    public async Task Not_retry_at_once_in_process_when_a_protection_denied_the_call_or_a_later_retry_was_asked_for()
    {
        await Assert.That(MessagingErrors.IsRetryableInProcess(new ExternalServiceError { Message = "x" })).IsTrue();
        await Assert.That(MessagingErrors.IsRetryableInProcess(new InternalError { Message = "x" }.AsTransient())).IsTrue();
        await Assert.That(MessagingErrors.IsRetryableInProcess(new InternalError { Message = "x" }.AsTransient(TimeSpan.FromSeconds(1)))).IsFalse();
        await Assert.That(MessagingErrors.IsRetryableInProcess(new RateLimitError { Message = "x" })).IsFalse();
        await Assert.That(MessagingErrors.IsRetryableInProcess(new CircuitBreakerOpenError { Message = "x" })).IsFalse();
        await Assert.That(MessagingErrors.IsRetryableInProcess(new ValidationError { Message = "x" })).IsFalse();
    }

    [Test]
    public async Task Unwrap_the_cause_of_nested_markers()
    {
        var inner = new ExternalServiceError { Message = "down" };

        await Assert.That(inner.AsTransient().AsPermanent().Cause()).IsEqualTo(inner);
        await Assert.That(inner.Cause()).IsEqualTo(inner);
    }

    [Test]
    public async Task Hide_the_message_of_an_unexpected_exception_and_the_stack_trace_when_an_error_crosses_a_service_boundary()
    {
        var secret = new InternalError { Message = "connection string Server=prod;Password=hunter2", ExceptionType = "SqlException" };
        var traced = new ConflictError { Message = "exists", Metadata = new Dictionary<string, object> { ["StackTrace"] = "at X", ["Keep"] = "this" } };

        var internalOnTheWire = secret.ForTheWire();
        var tracedOnTheWire = traced.ForTheWire();

        await Assert.That(internalOnTheWire.Message).DoesNotContain("hunter2");
        await Assert.That(internalOnTheWire).IsTypeOf<InternalError>();
        await Assert.That(tracedOnTheWire.Metadata!.ContainsKey("StackTrace")).IsFalse();
        await Assert.That(tracedOnTheWire.Metadata!["Keep"]).IsEqualTo("this");
        await Assert.That(traced.Metadata!.ContainsKey("StackTrace")).IsTrue();
    }

    [Test]
    public async Task Hide_an_unexpected_exception_that_is_nested_in_a_transient_or_permanent_wrapper()
    {
        var secret = new InternalError { Message = "connection string Server=prod;Password=hunter2", ExceptionType = "SqlException" };
        Error[] wrapped = [secret.AsTransient(TimeSpan.FromSeconds(2)), secret.AsPermanent(), secret.AsTransient().AsPermanent()];

        foreach (var error in wrapped)
        {
            var onTheWire = error.ForTheWire();

            await Assert.That(JsonSerializer.Serialize(onTheWire, Json)).DoesNotContain("hunter2");
            await Assert.That(onTheWire.Cause()).IsTypeOf<InternalError>();
            await Assert.That(onTheWire.GetType()).IsEqualTo(error.GetType());
        }

        // What the wrapper decides survives: the delay the failing side asked for.
        await Assert.That(MessagingErrors.RetryAfterOf(wrapped[0].ForTheWire())).IsEqualTo(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Strip_the_stack_trace_from_a_wrapped_error_that_is_not_an_unexpected_exception()
    {
        var conflict = new ConflictError { Message = "exists", Metadata = new Dictionary<string, object> { ["StackTrace"] = "at X" } };

        var onTheWire = conflict.AsTransient().ForTheWire();

        await Assert.That(((TransientError)onTheWire).Cause.Metadata!.ContainsKey("StackTrace")).IsFalse();
    }
}
