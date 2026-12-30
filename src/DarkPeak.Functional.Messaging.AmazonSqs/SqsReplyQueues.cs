using System.Collections.Concurrent;
using System.Globalization;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

// Request/reply on SQS: every requester owns one private queue, created when it opens a reply channel and deleted when it disposes it.
//
// SQS does not expire an idle queue: a retention period only expires the messages in it, so a queue that a crashed process left behind stays
// until somebody deletes it. A live channel therefore refreshes a heartbeat tag on its queue, and an instance sweeps the queues that carry
// the library's reply-queue tag, belong to nobody in this process and have a heartbeat older than the stale limit. A queue is never deleted
// by its name alone, and never without both tags, and the sweep is best effort: without the permissions it needs, it does nothing.
internal sealed class SqsReplyQueues(SqsContext context) : IAsyncDisposable
{
    public const string RoleTag = "darkpeak-role";
    public const string RoleValue = "reply-queue";
    public const string HeartbeatTag = "darkpeak-heartbeat";
    public const string InstanceTag = "darkpeak-instance";

    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);

    // The latest heartbeat a date can hold. A tag that claims more is somebody else's, and the queue is left alone.
    private static readonly long MaxStamp = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
    private readonly ConcurrentDictionary<string, Live> _live = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private Task _loop = Task.CompletedTask;
    private bool _running;
    private bool _disposed;
    private bool _sweepUnavailable;
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    public async Task<Result<IReplyChannel, Error>> OpenAsync(DeliveryProcessor onReply, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_disposed)
                return Result.Failure<IReplyChannel, Error>(SqsErrors.TransportDisposed());
        }

        var options = context.Options;
        var name = options.ReplyQueuePrefix + Guid.NewGuid().ToString("N");
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MessageRetentionPeriod"] = ((int)options.ReplyMessageRetention.TotalSeconds).ToString(CultureInfo.InvariantCulture),
            ["VisibilityTimeout"] = ((int)Math.Ceiling(options.VisibilityTimeout.TotalSeconds)).ToString(CultureInfo.InvariantCulture),
        };

        try
        {
            string url;
            var tagged = true;
            try
            {
                var created = await context.Sqs.CreateQueueAsync(
                    new CreateQueueRequest { QueueName = name, Attributes = attributes, Tags = Tags() }, cancellationToken);

                url = created.QueueUrl;
            }
            catch (Exception exception) when (SqsErrors.IsRefused(exception))
            {
                // Tagging needs sqs:TagQueue, which a role that may create queues does not always have: when the service refuses the request,
                // it created nothing, and the queue is created without tags, so that nothing but its own channel can delete it. A failure that
                // got no answer may have created the queue with its tags, so it is reported and not retried under the same name: the queue
                // would then be alive and never refreshed, which another instance could sweep.
                var created = await context.Sqs.CreateQueueAsync(
                    new CreateQueueRequest { QueueName = name, Attributes = attributes }, cancellationToken);

                url = created.QueueUrl;
                tagged = false;
                SqsLog.ReplyQueueUntagged(context.Logger, name, SqsErrors.CodeOf(exception));
            }

            var queue = new SqsQueue(name, url);
            var endpoint = new ConsumeEndpoint { Queue = name, Name = name, MaxConcurrency = options.ReplyConcurrency };
            var consumer = new SqsConsumer(context, endpoint, onReply, queue, deadLetters: null, options.ReplyPollWait);
            var channel = new Channel(this, consumer, queue);
            consumer.Start();
            SqsLog.ReplyQueueCreated(context.Logger, name);
            if (!Track(url, new Live(name, tagged, channel)))
            {
                // Disposal began while the queue was being created and has already gone through the channels it knew: this one is closed here.
                await channel.DisposeAsync();
                return Result.Failure<IReplyChannel, Error>(SqsErrors.TransportDisposed());
            }

            return Result.Success<IReplyChannel, Error>(channel);
        }
        catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
        {
            return Result.Failure<IReplyChannel, Error>(SqsErrors.ToError(exception, "CreateQueue", name));
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
            _disposed = true;

        await _stop.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        foreach (var live in _live.Values.ToArray())
            await live.Channel.DisposeAsync();
    }

    // The sweep that the background loop runs, made callable so that it can be driven without waiting for a timer.
    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (_sweepUnavailable)
            return;

        var options = context.Options;
        try
        {
            string? next = null;
            do
            {
                var page = await context.Sqs.ListQueuesAsync(
                    new ListQueuesRequest { QueueNamePrefix = options.ReplyQueuePrefix, NextToken = next, MaxResults = 1000 }, cancellationToken);

                foreach (var url in page.QueueUrls ?? [])
                {
                    if (!_live.ContainsKey(url))
                        await SweepOneAsync(url, cancellationToken);
                }

                next = page.NextToken;
            }
            while (!string.IsNullOrEmpty(next));
        }
        catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
        {
            // Listing queues is not part of every role: without it nothing is swept, and that is said once.
            _sweepUnavailable = SqsErrors.IsAccessDenied(exception);
            SqsLog.ReplyQueueSweepFailed(context.Logger, SqsErrors.CodeOf(exception));
        }
    }

    internal async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        var stamp = Epoch(context.Time.GetUtcNow());
        foreach (var (url, live) in _live.ToArray())
        {
            if (!live.Tagged)
                continue;

            try
            {
                await context.Sqs.TagQueueAsync(
                    new TagQueueRequest { QueueUrl = url, Tags = new Dictionary<string, string> { [HeartbeatTag] = stamp } }, cancellationToken);
            }
            catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
            {
                SqsLog.ReplyQueueHeartbeatFailed(context.Logger, live.Name, SqsErrors.CodeOf(exception));
            }
        }
    }

    private async Task SweepOneAsync(string url, CancellationToken cancellationToken)
    {
        var options = context.Options;
        var name = SqsQueues.NameOf(url);
        if (!name.StartsWith(options.ReplyQueuePrefix, StringComparison.Ordinal))
            return;

        IReadOnlyDictionary<string, string> tags;
        try
        {
            var response = await context.Sqs.ListQueueTagsAsync(new ListQueueTagsRequest { QueueUrl = url }, cancellationToken);
            tags = response.Tags ?? [];
        }
        catch (Exception exception) when (SqsErrors.IsQueueMissing(exception))
        {
            return;
        }

        if (!tags.TryGetValue(RoleTag, out var role) || role != RoleValue)
            return;

        if (!tags.TryGetValue(HeartbeatTag, out var stamp)
            || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > MaxStamp)
            return;

        var age = context.Time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (age < options.ReplyQueueStaleAfter)
            return;

        try
        {
            await context.Sqs.DeleteQueueAsync(new DeleteQueueRequest { QueueUrl = url }, cancellationToken);
            SqsLog.ReplyQueueSwept(context.Logger, name, age.TotalMinutes);
        }
        catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken) && !SqsErrors.IsAccessDenied(exception))
        {
            // A queue that another instance swept first is gone, which is what was wanted. A role that may not delete is the sweep's
            // business, because it applies to every queue: it stops the sweep, once.
            if (!SqsErrors.IsQueueMissing(exception))
                SqsLog.ReplyQueueDeleteFailed(context.Logger, name, SqsErrors.CodeOf(exception));
        }
    }

    private async Task CloseAsync(Channel channel)
    {
        string? url = null;
        foreach (var (key, live) in _live)
        {
            if (ReferenceEquals(live.Channel, channel))
                url = key;
        }

        if (url is not null)
            _live.TryRemove(url, out _);

        try
        {
            using var timeout = new CancellationTokenSource(StopWait, context.Time);
            await channel.Consumer.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }

        // Only the queue this channel created is deleted, and only by the channel that owns it. A queue that is already gone needs nothing.
        try
        {
            await context.Sqs.DeleteQueueAsync(new DeleteQueueRequest { QueueUrl = channel.Queue.Url }, CancellationToken.None);
            SqsLog.ReplyQueueDeleted(context.Logger, channel.Queue.Name);
        }
        catch (Exception exception)
        {
            if (!SqsErrors.IsQueueMissing(exception))
                SqsLog.ReplyQueueDeleteFailed(context.Logger, channel.Queue.Name, SqsErrors.CodeOf(exception));
        }
    }

    private Dictionary<string, string> Tags() => new(StringComparer.Ordinal)
    {
        [RoleTag] = RoleValue,
        [HeartbeatTag] = Epoch(context.Time.GetUtcNow()),
        [InstanceTag] = _instance,
    };

    private static string Epoch(DateTimeOffset moment) => moment.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    // Registers a channel with the heartbeat, which refreshes its queue. A channel that arrives after disposal began is not registered, because
    // the disposal has already gone through the channels it knew, and the caller has to close it.
    private bool Track(string url, Live live)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;

            _live[url] = live;
            if (_running)
                return true;

            _running = true;

            // The first heartbeat is due one period after the channel opened, not one period after the loop got a thread.
            var timer = new PeriodicTimer(context.Options.ReplyQueueHeartbeat, context.Time);
            _loop = Task.Run(() => RunAsync(timer, _stop.Token));
            return true;
        }
    }

    private async Task RunAsync(PeriodicTimer timer, CancellationToken token)
    {
        var options = context.Options;
        using var owned = timer;
        try
        {
            while (true)
            {
                if (options.SweepReplyQueues && context.Time.GetUtcNow() - _lastSweep >= options.ReplyQueueSweepInterval)
                {
                    _lastSweep = context.Time.GetUtcNow();
                    await SweepAsync(token);
                }

                if (!await timer.WaitForNextTickAsync(token))
                    return;

                await HeartbeatAsync(token);
                lock (_gate)
                {
                    if (_live.IsEmpty)
                    {
                        _running = false;
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private sealed record Live(string Name, bool Tagged, Channel Channel);

    private sealed class Channel(SqsReplyQueues owner, SqsConsumer consumer, SqsQueue queue) : IReplyChannel
    {
        private int _disposed;

        public ReplyAddress Address { get; } = new(queue.Name);

        public SqsConsumer Consumer { get; } = consumer;

        public SqsQueue Queue { get; } = queue;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            await owner.CloseAsync(this);
        }
    }
}
