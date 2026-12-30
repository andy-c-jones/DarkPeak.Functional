namespace DarkPeak.Functional.Messaging.AmazonSqs;

/// <summary>
/// Settings of the Amazon SQS transport. Every value has a default that suits a production queue, so <c>UseAmazonSqs()</c> works without
/// configuring any of them; <see cref="Region"/> and <see cref="ServiceUrl"/> only matter when the transport builds its own client.
/// </summary>
public sealed class SqsOptions
{
    /// <summary>
    /// Gets or sets the AWS region (<c>eu-west-1</c>) of the client the transport creates itself. Ignored when a client is supplied or
    /// registered. <c>null</c> lets the AWS SDK resolve it from the environment.
    /// </summary>
    public string? Region { get; set; }

    /// <summary>
    /// Gets or sets the endpoint of the client the transport creates itself, such as a local ElasticMQ or LocalStack URL. Ignored when a
    /// client is supplied or registered.
    /// </summary>
    public string? ServiceUrl { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a consumer creates the queues it needs, <c>true</c> by default: the queue and its
    /// dead-letter queue (<c>&lt;queue&gt;-dead-letter</c>, or <c>&lt;name&gt;-dead-letter.fifo</c> for a FIFO queue). A queue that exists is
    /// never modified, and a sender never creates anything. Set it to <c>false</c> when infrastructure code owns the queues: a consumer then
    /// only resolves them, and fails to start when the queue or its dead-letter queue is missing. Reply queues are created regardless,
    /// because a requester always owns its own.
    /// </summary>
    public bool CreateTopology { get; set; } = true;

    /// <summary>
    /// Gets or sets the suffix of a queue's dead-letter queue, <c>-dead-letter</c> by default. It is 1 to 40 letters, digits, hyphens or
    /// underscores: an empty one would make a queue its own dead-letter queue. The conventional name, the queue name plus this suffix, is
    /// used only for a queue whose redrive policy names no dead-letter queue. It has to fit the 80 characters SQS allows for a queue name:
    /// a consumer that would have to create a dead-letter queue under a longer name fails to start with <c>QUEUE_NAME_TOO_LONG</c>.
    /// </summary>
    public string DeadLetterQueueSuffix { get; set; } = "-dead-letter";

    /// <summary>
    /// Gets or sets how long a received message stays invisible to other consumers before the transport extends it, 30 seconds by default.
    /// The transport extends the visibility of every message it holds every third of this time for as long as the processor works, up to
    /// the 12 hours SQS allows, so it only bounds how long a crashed consumer's messages stay hidden. A message whose extensions all fail
    /// until it would become visible is given up a moment (a tenth of this time, at most a second) before the broker hands it to someone
    /// else: its processor is told to abandon it, and nothing is settled for it, because whoever holds it then settles it.
    /// </summary>
    public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how long a receive call waits for a message (long polling), 20 seconds, the SQS maximum, by default. It is between 1 and
    /// 20 seconds: a receive that returns at once would be repeated in a tight loop, and SQS bills every request.
    /// </summary>
    public TimeSpan ReceiveWait { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Gets or sets how long a queue the transport creates keeps its dead letters, 14 days (the SQS maximum) by default.</summary>
    public TimeSpan DeadLetterRetention { get; set; } = TimeSpan.FromDays(14);

    /// <summary>
    /// Gets or sets the factor that turns <see cref="ConsumeEndpoint.MaxDeliveryAttempts"/> into the <c>maxReceiveCount</c> of the redrive
    /// policy of a queue the transport creates, 10 by default. SQS counts every receive, including a message that was received and handed
    /// back unprocessed, so the broker-side limit is only a backstop well above the attempt at which the runtime dead-letters.
    /// </summary>
    public int RedriveReceiveCountMultiplier { get; set; } = 10;

    /// <summary>
    /// Gets or sets the largest message the transport sends, body and attributes together, 1 MiB (the SQS limit) by default. A larger
    /// message is a <see cref="PublishError"/>; it is never truncated or split.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 1_048_576;

    /// <summary>
    /// Gets or sets the name prefix of the private queues of reply channels, <c>darkpeak-reply-</c> by default. It is 1 to 40 letters,
    /// digits, hyphens or underscores, and the sweep only looks at queues that start with it.
    /// </summary>
    public string ReplyQueuePrefix { get; set; } = "darkpeak-reply-";

    /// <summary>Gets or sets how long an unread reply survives on a reply queue, 15 minutes by default.</summary>
    public TimeSpan ReplyMessageRetention { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets or sets how many replies a channel's processor handles at once, 4 by default.</summary>
    public int ReplyConcurrency { get; set; } = 4;

    /// <summary>
    /// Gets or sets a value indicating whether the transport deletes reply queues that crashed instances left behind, <c>true</c> by default.
    /// SQS does not expire a queue by itself: a queue is only deleted by someone who deletes it. A swept queue must carry the library's
    /// reply-queue tag and a heartbeat tag older than <see cref="ReplyQueueStaleAfter"/>, so the sweep never deletes a queue by its name
    /// alone. It needs <c>sqs:ListQueues</c>, <c>sqs:ListQueueTags</c> and <c>sqs:DeleteQueue</c>, and quietly does nothing without them.
    /// </summary>
    public bool SweepReplyQueues { get; set; } = true;

    /// <summary>Gets or sets how often a live reply channel refreshes the heartbeat tag of its queue, 5 minutes by default.</summary>
    public TimeSpan ReplyQueueHeartbeat { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets how old a reply queue's heartbeat must be before the sweep deletes the queue, 1 hour by default.</summary>
    public TimeSpan ReplyQueueStaleAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Gets or sets how often the sweep looks for abandoned reply queues, 30 minutes by default.</summary>
    public TimeSpan ReplyQueueSweepInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets or sets how long a reply channel's long poll waits, 20 seconds by default, between 1 and 20 seconds. A reply is delivered the
    /// moment it arrives whatever the wait; a longer wait only means fewer empty receives, which SQS bills.
    /// </summary>
    public TimeSpan ReplyPollWait { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Gets or sets how long a dead letter that was taken from the dead-letter queue is hidden from others, 5 minutes by default, between 2
    /// seconds and 12 hours. The transport extends the lease every third of it.
    /// </summary>
    public TimeSpan DeadLetterLease { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets the longest the transport keeps a dead-letter lease alive while the caller has neither removed nor released it, 1 hour by
    /// default, between <see cref="DeadLetterLease"/> and 12 hours. After that the message becomes visible again on its own.
    /// </summary>
    public TimeSpan MaxDeadLetterLease { get; set; } = TimeSpan.FromHours(1);

    internal string? Validate()
    {
        if (VisibilityTimeout < TimeSpan.FromSeconds(2) || VisibilityTimeout > TimeSpan.FromHours(12))
            return "VisibilityTimeout must be between 2 seconds and 12 hours.";

        if (ReceiveWait < TimeSpan.FromSeconds(1) || ReceiveWait > TimeSpan.FromSeconds(20))
            return "ReceiveWait must be between 1 and 20 seconds.";

        if (ReplyPollWait < TimeSpan.FromSeconds(1) || ReplyPollWait > TimeSpan.FromSeconds(20))
            return "ReplyPollWait must be between 1 and 20 seconds.";

        if (RedriveReceiveCountMultiplier < 1)
            return "RedriveReceiveCountMultiplier must be at least 1.";

        if (ReplyConcurrency < 1)
            return "ReplyConcurrency must be at least 1.";

        if (ReplyMessageRetention < TimeSpan.FromMinutes(1) || ReplyMessageRetention > TimeSpan.FromDays(14))
            return "ReplyMessageRetention must be between 1 minute and 14 days.";

        if (DeadLetterRetention < TimeSpan.FromMinutes(1) || DeadLetterRetention > TimeSpan.FromDays(14))
            return "DeadLetterRetention must be between 1 minute and 14 days.";

        if (DeadLetterLease < TimeSpan.FromSeconds(2) || DeadLetterLease > TimeSpan.FromHours(12))
            return "DeadLetterLease must be between 2 seconds and 12 hours.";

        if (MaxDeadLetterLease < DeadLetterLease || MaxDeadLetterLease > TimeSpan.FromHours(12))
            return "MaxDeadLetterLease must be between DeadLetterLease and 12 hours.";

        if (string.IsNullOrEmpty(ReplyQueuePrefix) || ReplyQueuePrefix.Length > 40 || !IsQueueNameText(ReplyQueuePrefix))
            return "ReplyQueuePrefix must be 1 to 40 letters, digits, hyphens or underscores.";

        if (string.IsNullOrEmpty(DeadLetterQueueSuffix) || DeadLetterQueueSuffix.Length > 40 || !IsQueueNameText(DeadLetterQueueSuffix))
            return "DeadLetterQueueSuffix must be 1 to 40 letters, digits, hyphens or underscores.";

        if (ReplyQueueHeartbeat <= TimeSpan.Zero || ReplyQueueStaleAfter < ReplyQueueHeartbeat * 3)
            return "ReplyQueueStaleAfter must be at least three times ReplyQueueHeartbeat.";

        if (MaxMessageBytes < 1024)
            return "MaxMessageBytes must be at least 1024.";

        return null;
    }

    // What a queue name is made of, apart from the .fifo suffix of a FIFO queue: an empty suffix would make a queue its own dead-letter
    // queue, and a dot would put the suffix in the middle of a FIFO name.
    private static bool IsQueueNameText(string text) => text.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
