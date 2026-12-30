using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging.Tests;

public class ResultLoggingExtensionsShould
{
    private static Result<int, Error> Failed(Error? error = null) =>
        Result.Failure<int, Error>(error ?? new NotFoundError { Message = "User 42 not found" });

    [Test]
    public async Task LogOnFailure_logs_template_arguments_and_error_at_warning_by_default()
    {
        var logger = new TestLogger();

        Failed().LogOnFailure(logger, "Failed to fetch user {UserId}", 42);

        var entry = logger.Entries.Single();
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entry.Message).IsEqualTo(
            "Failed to fetch user 42 (NotFoundError: User 42 not found)");
        await Assert.That(entry.Properties["UserId"]).IsEqualTo(42);
        await Assert.That(entry.Properties["ErrorType"]).IsEqualTo("NotFoundError");
        await Assert.That(entry.Properties["ErrorMessage"]).IsEqualTo("User 42 not found");
        await Assert.That(entry.Properties.ContainsKey("ErrorCode")).IsFalse();
    }

    [Test]
    public async Task LogOnFailure_includes_the_error_code_when_present()
    {
        var logger = new TestLogger();
        var error = new ConflictError { Message = "Duplicate", Code = "ORDER_EXISTS" };

        Failed(error).LogOnFailure(logger, "Could not create order {OrderId}", 7);

        var entry = logger.Entries.Single();
        await Assert.That(entry.Message).IsEqualTo(
            "Could not create order 7 (ConflictError: Duplicate, code ORDER_EXISTS)");
        await Assert.That(entry.Properties["OrderId"]).IsEqualTo(7);
        await Assert.That(entry.Properties["ErrorCode"]).IsEqualTo("ORDER_EXISTS");
    }

    [Test]
    public async Task LogOnFailure_accepts_a_message_without_arguments()
    {
        var logger = new TestLogger();

        Failed().LogOnFailure(logger, "Lookup failed");

        await Assert.That(logger.Entries.Single().Message).IsEqualTo(
            "Lookup failed (NotFoundError: User 42 not found)");
    }

    [Test]
    public async Task LogOnFailure_uses_the_specified_level()
    {
        var logger = new TestLogger();

        Failed().LogOnFailure(logger, LogLevel.Error, "Payment failed for order {OrderId}", 9);

        var entry = logger.Entries.Single();
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Error);
        await Assert.That(entry.Properties["OrderId"]).IsEqualTo(9);
    }

    [Test]
    public async Task LogOnFailure_does_not_log_a_success()
    {
        var logger = new TestLogger();

        Result.Success<int, Error>(1).LogOnFailure(logger, "Failed {Id}", 1);

        await Assert.That(logger.Entries).IsEmpty();
    }

    [Test]
    public async Task LogOnFailure_does_not_log_when_the_level_is_disabled()
    {
        var logger = new TestLogger { MinimumLevel = LogLevel.Error };

        Failed().LogOnFailure(logger, LogLevel.Information, "Failed");

        await Assert.That(logger.Entries).IsEmpty();
    }

    [Test]
    public async Task LogOnFailure_returns_the_original_result()
    {
        var result = Failed();

        var returned = result.LogOnFailure(new TestLogger(), "Failed");

        await Assert.That(returned).IsSameReferenceAs(result);
    }

    [Test]
    public async Task LogOnFailure_throws_for_a_null_logger()
    {
        await Assert.That(() => Failed().LogOnFailure(null!, "Failed"))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task LogOnFailure_on_a_task_logs_the_awaited_failure()
    {
        var logger = new TestLogger();

        var result = await Task.FromResult(Failed()).LogOnFailure(logger, "Failed to fetch user {UserId}", 42);

        await Assert.That(result.IsFailure).IsTrue();
        await Assert.That(logger.Entries.Single().Message).IsEqualTo(
            "Failed to fetch user 42 (NotFoundError: User 42 not found)");
    }

    [Test]
    public async Task LogOnFailure_on_a_task_uses_the_specified_level_and_skips_successes()
    {
        var logger = new TestLogger();

        await Task.FromResult(Result.Success<int, Error>(1)).LogOnFailure(logger, "Not logged");
        await Task.FromResult(Failed()).LogOnFailure(logger, LogLevel.Critical, "Logged");

        await Assert.That(logger.Entries.Single().Level).IsEqualTo(LogLevel.Critical);
    }

    [Test]
    public async Task LogOnFailure_on_a_task_throws_for_a_null_logger_before_awaiting()
    {
        await Assert.That(() => Task.FromResult(Failed()).LogOnFailure(null!, "Failed"))
            .Throws<ArgumentNullException>();
    }
}
