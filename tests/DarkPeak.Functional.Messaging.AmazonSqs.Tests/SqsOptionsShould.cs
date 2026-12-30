namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsOptionsShould
{
    private static SqsOptions With(string property, double value)
    {
        var options = new SqsOptions();
        var span = TimeSpan.FromSeconds(value);
        switch (property)
        {
            case nameof(SqsOptions.VisibilityTimeout):
                options.VisibilityTimeout = span;
                break;
            case nameof(SqsOptions.ReceiveWait):
                options.ReceiveWait = span;
                break;
            case nameof(SqsOptions.ReplyPollWait):
                options.ReplyPollWait = span;
                break;
            case nameof(SqsOptions.ReplyMessageRetention):
                options.ReplyMessageRetention = span;
                break;
            case nameof(SqsOptions.DeadLetterRetention):
                options.DeadLetterRetention = span;
                break;
            case nameof(SqsOptions.RedriveReceiveCountMultiplier):
                options.RedriveReceiveCountMultiplier = (int)value;
                break;
            case nameof(SqsOptions.ReplyConcurrency):
                options.ReplyConcurrency = (int)value;
                break;
            case nameof(SqsOptions.MaxMessageBytes):
                options.MaxMessageBytes = (int)value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(property), property, "Not a property this test sets.");
        }

        return options;
    }

    [Test]
    public async Task Accept_the_defaults()
    {
        var options = new SqsOptions();

        await Assert.That(options.Validate()).IsNull();
        await Assert.That(options.CreateTopology).IsTrue();
        await Assert.That(options.SweepReplyQueues).IsTrue();
        await Assert.That(options.DeadLetterQueueSuffix).IsEqualTo("-dead-letter");
        await Assert.That(options.ReplyQueuePrefix).IsEqualTo("darkpeak-reply-");
        await Assert.That(options.VisibilityTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(options.ReceiveWait).IsEqualTo(TimeSpan.FromSeconds(20));
        await Assert.That(options.MaxMessageBytes).IsEqualTo(1_048_576);
    }

    [Test]
    [Arguments(nameof(SqsOptions.VisibilityTimeout), 2.0)]
    [Arguments(nameof(SqsOptions.VisibilityTimeout), 43200.0)]
    [Arguments(nameof(SqsOptions.ReceiveWait), 1.0)]
    [Arguments(nameof(SqsOptions.ReceiveWait), 20.0)]
    [Arguments(nameof(SqsOptions.ReplyPollWait), 1.0)]
    [Arguments(nameof(SqsOptions.ReplyPollWait), 20.0)]
    [Arguments(nameof(SqsOptions.ReplyMessageRetention), 60.0)]
    [Arguments(nameof(SqsOptions.ReplyMessageRetention), 1_209_600.0)]
    [Arguments(nameof(SqsOptions.DeadLetterRetention), 60.0)]
    [Arguments(nameof(SqsOptions.DeadLetterRetention), 1_209_600.0)]
    [Arguments(nameof(SqsOptions.RedriveReceiveCountMultiplier), 1.0)]
    [Arguments(nameof(SqsOptions.ReplyConcurrency), 1.0)]
    [Arguments(nameof(SqsOptions.MaxMessageBytes), 1024.0)]
    public async Task Accept_the_edges_of_what_a_setting_allows(string property, double value) =>
        await Assert.That(With(property, value).Validate()).IsNull();

    [Test]
    [Arguments(nameof(SqsOptions.VisibilityTimeout), 1.9)]
    [Arguments(nameof(SqsOptions.VisibilityTimeout), 43200.1)]
    [Arguments(nameof(SqsOptions.ReceiveWait), 0.9)]
    [Arguments(nameof(SqsOptions.ReceiveWait), 20.1)]
    [Arguments(nameof(SqsOptions.ReplyPollWait), 0.0)]
    [Arguments(nameof(SqsOptions.ReplyPollWait), 20.1)]
    [Arguments(nameof(SqsOptions.ReplyMessageRetention), 59.0)]
    [Arguments(nameof(SqsOptions.ReplyMessageRetention), 1_209_600.1)]
    [Arguments(nameof(SqsOptions.DeadLetterRetention), 59.0)]
    [Arguments(nameof(SqsOptions.DeadLetterRetention), 1_209_600.1)]
    [Arguments(nameof(SqsOptions.RedriveReceiveCountMultiplier), 0.0)]
    [Arguments(nameof(SqsOptions.RedriveReceiveCountMultiplier), -3.0)]
    [Arguments(nameof(SqsOptions.ReplyConcurrency), 0.0)]
    [Arguments(nameof(SqsOptions.MaxMessageBytes), 1023.0)]
    public async Task Refuse_a_setting_outside_what_it_allows_and_name_it(string property, double value)
    {
        var problem = With(property, value).Validate();

        await Assert.That(problem).IsNotNull();
        await Assert.That(problem!).Contains(property);
    }

    [Test]
    public async Task Hold_the_dead_letter_lease_between_two_seconds_and_twelve_hours_and_below_its_maximum()
    {
        var shortest = new SqsOptions { DeadLetterLease = TimeSpan.FromSeconds(2) };
        var longest = new SqsOptions { DeadLetterLease = TimeSpan.FromHours(12), MaxDeadLetterLease = TimeSpan.FromHours(12) };
        var tooShort = new SqsOptions { DeadLetterLease = TimeSpan.FromSeconds(1.9) };
        var tooLong = new SqsOptions { DeadLetterLease = TimeSpan.FromHours(12.1), MaxDeadLetterLease = TimeSpan.FromHours(12) };
        var maximumBelowLease = new SqsOptions { DeadLetterLease = TimeSpan.FromMinutes(5), MaxDeadLetterLease = TimeSpan.FromMinutes(4) };
        var maximumTooLong = new SqsOptions { MaxDeadLetterLease = TimeSpan.FromHours(12.1) };
        var maximumEqualToLease = new SqsOptions { DeadLetterLease = TimeSpan.FromMinutes(5), MaxDeadLetterLease = TimeSpan.FromMinutes(5) };

        await Assert.That(shortest.Validate()).IsNull();
        await Assert.That(longest.Validate()).IsNull();
        await Assert.That(maximumEqualToLease.Validate()).IsNull();
        await Assert.That(tooShort.Validate()!).Contains(nameof(SqsOptions.DeadLetterLease));
        await Assert.That(tooLong.Validate()!).Contains(nameof(SqsOptions.DeadLetterLease));
        await Assert.That(maximumBelowLease.Validate()!).Contains(nameof(SqsOptions.MaxDeadLetterLease));
        await Assert.That(maximumTooLong.Validate()!).Contains(nameof(SqsOptions.MaxDeadLetterLease));
    }

    [Test]
    [Arguments("", false)]
    [Arguments("a", true)]
    [Arguments("replies-", true)]
    [Arguments("My_prefix-1", true)]
    [Arguments("has space", false)]
    [Arguments("dotted.", false)]
    [Arguments("slash/", false)]
    [Arguments("ünï-", false)]
    public async Task Accept_a_reply_queue_prefix_only_when_it_can_start_a_queue_name(string prefix, bool valid)
    {
        var problem = new SqsOptions { ReplyQueuePrefix = prefix }.Validate();

        await Assert.That(problem is null).IsEqualTo(valid);
        if (!valid)
            await Assert.That(problem!).Contains(nameof(SqsOptions.ReplyQueuePrefix));
    }

    [Test]
    public async Task Hold_a_reply_queue_prefix_to_forty_characters()
    {
        await Assert.That(new SqsOptions { ReplyQueuePrefix = new string('a', 40) }.Validate()).IsNull();
        await Assert.That(new SqsOptions { ReplyQueuePrefix = new string('a', 41) }.Validate()!).Contains(nameof(SqsOptions.ReplyQueuePrefix));
    }

    [Test]
    [Arguments("", false)]
    [Arguments("-dlq", true)]
    [Arguments("_dead", true)]
    [Arguments("X", true)]
    [Arguments(".dlq", false)]
    [Arguments("dead letter", false)]
    [Arguments("-dlq.fifo", false)]
    public async Task Accept_a_dead_letter_suffix_only_when_it_gives_the_queue_a_name_of_its_own(string suffix, bool valid)
    {
        var problem = new SqsOptions { DeadLetterQueueSuffix = suffix }.Validate();

        await Assert.That(problem is null).IsEqualTo(valid);
        if (!valid)
            await Assert.That(problem!).Contains(nameof(SqsOptions.DeadLetterQueueSuffix));
    }

    [Test]
    public async Task Hold_a_dead_letter_suffix_to_forty_characters()
    {
        await Assert.That(new SqsOptions { DeadLetterQueueSuffix = new string('a', 40) }.Validate()).IsNull();
        await Assert.That(new SqsOptions { DeadLetterQueueSuffix = new string('a', 41) }.Validate()!).Contains(nameof(SqsOptions.DeadLetterQueueSuffix));
    }

    [Test]
    public async Task Keep_the_reply_queue_heartbeat_at_most_a_third_of_the_time_after_which_a_queue_is_stale()
    {
        var exactlyThree = new SqsOptions { ReplyQueueHeartbeat = TimeSpan.FromMinutes(1), ReplyQueueStaleAfter = TimeSpan.FromMinutes(3) };
        var justShort = new SqsOptions { ReplyQueueHeartbeat = TimeSpan.FromMinutes(1), ReplyQueueStaleAfter = TimeSpan.FromMinutes(3) - TimeSpan.FromSeconds(1) };
        var noHeartbeat = new SqsOptions { ReplyQueueHeartbeat = TimeSpan.Zero };
        var negativeHeartbeat = new SqsOptions { ReplyQueueHeartbeat = TimeSpan.FromSeconds(-1) };

        await Assert.That(exactlyThree.Validate()).IsNull();
        await Assert.That(justShort.Validate()!).Contains(nameof(SqsOptions.ReplyQueueStaleAfter));
        await Assert.That(noHeartbeat.Validate()!).Contains(nameof(SqsOptions.ReplyQueueHeartbeat));
        await Assert.That(negativeHeartbeat.Validate()!).Contains(nameof(SqsOptions.ReplyQueueHeartbeat));
    }
}
