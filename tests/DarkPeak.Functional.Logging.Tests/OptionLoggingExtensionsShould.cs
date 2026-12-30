using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging.Tests;

public class OptionLoggingExtensionsShould
{
    [Test]
    public async Task LogOnNone_logs_at_information_by_default()
    {
        var logger = new TestLogger();

        Option.None<int>().LogOnNone(logger, "No user found for {UserId}", 42);

        var entry = logger.Entries.Single();
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Information);
        await Assert.That(entry.Message).IsEqualTo("No user found for 42");
        await Assert.That(entry.Properties["UserId"]).IsEqualTo(42);
    }

    [Test]
    public async Task LogOnNone_uses_the_specified_level()
    {
        var logger = new TestLogger();

        Option.None<int>().LogOnNone(logger, LogLevel.Warning, "No user found for {UserId}", 42);

        await Assert.That(logger.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task LogOnNone_does_not_log_a_value()
    {
        var logger = new TestLogger();

        var option = Option.Some(1);
        var returned = option.LogOnNone(logger, "Missing");

        await Assert.That(logger.Entries).IsEmpty();
        await Assert.That(returned).IsSameReferenceAs(option);
    }

    [Test]
    public async Task LogOnNone_does_not_log_when_the_level_is_disabled()
    {
        var logger = new TestLogger { MinimumLevel = LogLevel.Warning };

        Option.None<int>().LogOnNone(logger, "Missing");

        await Assert.That(logger.Entries).IsEmpty();
    }

    [Test]
    public async Task LogOnNone_on_a_task_logs_the_awaited_none()
    {
        var logger = new TestLogger();

        await Task.FromResult(Option.None<int>()).LogOnNone(logger, "No user found for {UserId}", 7);
        await Task.FromResult(Option.Some(1)).LogOnNone(logger, "Not logged");
        await Task.FromResult(Option.None<int>()).LogOnNone(logger, LogLevel.Error, "Logged at error");

        await Assert.That(logger.Entries).Count().IsEqualTo(2);
        await Assert.That(logger.Entries[0].Message).IsEqualTo("No user found for 7");
        await Assert.That(logger.Entries[1].Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task LogOnNone_throws_for_a_null_logger()
    {
        await Assert.That(() => Option.None<int>().LogOnNone(null!, "Missing"))
            .Throws<ArgumentNullException>();
    }
}
