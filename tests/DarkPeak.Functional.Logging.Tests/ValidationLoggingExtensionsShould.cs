using Microsoft.Extensions.Logging;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Logging.Tests;

public class ValidationLoggingExtensionsShould
{
    private static Validation<int, Error> Invalid() =>
        Validation.Invalid<int, Error>(
        [
            new ValidationError { Message = "Name is required" },
            new ValidationError { Message = "Quantity must be positive" },
        ]);

    [Test]
    public async Task LogOnInvalid_logs_the_error_count_and_messages_at_warning_by_default()
    {
        var logger = new TestLogger();

        Invalid().LogOnInvalid(logger, "Order {OrderId} is invalid", 5);

        var entry = logger.Entries.Single();
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entry.Message).IsEqualTo(
            "Order 5 is invalid (2 validation errors: Name is required, Quantity must be positive)");
        await Assert.That(entry.Properties["OrderId"]).IsEqualTo(5);
        await Assert.That(entry.Properties["ErrorCount"]).IsEqualTo(2);
        await Assert.That((string[])entry.Properties["Errors"]!).IsEquivalentTo(
            ["Name is required", "Quantity must be positive"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task LogOnInvalid_uses_the_specified_level()
    {
        var logger = new TestLogger();

        Invalid().LogOnInvalid(logger, LogLevel.Error, "Order is invalid");

        await Assert.That(logger.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task LogOnInvalid_does_not_log_a_valid_value_and_returns_the_original()
    {
        var logger = new TestLogger();
        var validation = Validation.Valid<int, Error>(1);

        var returned = validation.LogOnInvalid(logger, "Invalid");

        await Assert.That(logger.Entries).IsEmpty();
        await Assert.That(returned).IsSameReferenceAs(validation);
    }

    [Test]
    public async Task LogOnInvalid_does_not_log_when_the_level_is_disabled()
    {
        var logger = new TestLogger { MinimumLevel = LogLevel.Error };

        Invalid().LogOnInvalid(logger, "Invalid");

        await Assert.That(logger.Entries).IsEmpty();
    }

    [Test]
    public async Task LogOnInvalid_on_a_task_logs_the_awaited_invalid()
    {
        var logger = new TestLogger();

        await Task.FromResult(Validation.Valid<int, Error>(1)).LogOnInvalid(logger, "Not logged");
        await Task.FromResult(Invalid()).LogOnInvalid(logger, "Order {OrderId} is invalid", 8);
        await Task.FromResult(Invalid()).LogOnInvalid(logger, LogLevel.Critical, "Logged at critical");

        await Assert.That(logger.Entries).Count().IsEqualTo(2);
        await Assert.That(logger.Entries[0].Properties["OrderId"]).IsEqualTo(8);
        await Assert.That(logger.Entries[1].Level).IsEqualTo(LogLevel.Critical);
    }

    [Test]
    public async Task LogOnInvalid_throws_for_a_null_logger()
    {
        await Assert.That(() => Invalid().LogOnInvalid(null!, "Invalid"))
            .Throws<ArgumentNullException>();
    }
}
