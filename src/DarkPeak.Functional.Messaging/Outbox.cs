using System.Diagnostics;
using DarkPeak.Functional.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging;

/// <summary>Stages messages for the outbox: serialize, route and capture the trace context. Persisting is the store packages' job.</summary>
internal sealed class OutboxStager(IMessageSerializer serializer, PublisherRoutes routes, MessageTypeMap types) : IOutbox
{
    public Result<OutboxEntry, Error> Stage<TMessage>(TMessage message, PublishOptions? options = null)
    {
        if (options?.DeliverAfter is not null)
            return Result.Failure<OutboxEntry, Error>(new PublishError
            {
                Message = "The outbox sends an entry as soon as it is dispatched and cannot hold it back for a delay.",
                Code = PublishError.DeliverAfterUnsupportedCode,
            });

        return routes.Resolve<TMessage>(options?.Destination).Bind(target => serializer.Serialize(message).Map(body => new OutboxEntry
        {
            Id = options?.MessageId ?? Guid.NewGuid().ToString("N"),
            Destination = target,
            Type = types.NameOf(typeof(TMessage)),
            ContentType = serializer.ContentType,
            Body = body,
            CorrelationId = options?.CorrelationId ?? Activity.Current?.TraceId.ToString(),
            OrderingKey = options?.OrderingKey,

            // The trace context of the code that staged the message: the dispatcher runs somewhere else, later.
            Headers = MessagingTelemetry.Inject(Activity.Current),
        }));
    }
}

internal sealed record OutboxRegistration(OutboxOptions Options);

/// <summary>
/// Claims staged entries from the store and sends them. An entry is sent at least once: it is marked as sent only after the broker
/// confirmed it, so a crash in between sends it again with the same message id, and the consumer's inbox drops the duplicate. Every
/// settlement carries the lease token of its claim, so a dispatcher that lost its lease cannot settle the entry of the one that took over.
/// </summary>
internal sealed class OutboxDispatcher(
    IOutboxStore store, IMessageTransport transport, OutboxRegistration registration, TimeProvider time, MessagingLoggers loggers)
    : BackgroundService
{
    private readonly OutboxOptions _options = registration.Options;
    private readonly ILogger _logger = loggers.Factory.CreateLogger(MessagingTelemetry.LoggerCategory);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastPurge = time.GetTimestamp();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var worked = await DispatchBatchAsync(stoppingToken);
                if (time.GetElapsedTime(lastPurge) > TimeSpan.FromMinutes(1))
                {
                    lastPurge = time.GetTimestamp();
                    await PurgeAsync(stoppingToken);
                }

                if (!worked)
                    await Task.Delay(_options.PollInterval, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                // A store that throws must not stop the dispatcher: wait and try again.
                MessagingLogMessages.OutboxDispatchFailed(_logger, exception, exception.GetType().Name);
                await DelayQuietlyAsync(stoppingToken);
            }
        }
    }

    // Removes what was dispatched long enough ago; a store that refuses is reported and tried again at the next round.
    internal async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var purged = await store.PurgeAsync(_options.RetainDispatchedFor, cancellationToken);
        if (purged is Failure<int, Error>(var purgeError))
            MessagingLogMessages.OutboxStoreFailed(_logger, "purge", "(dispatched)", purgeError.GetType().Name, purgeError.Message);
    }

    // Claims one batch and sends it; says whether there was anything to send.
    internal async Task<bool> DispatchBatchAsync(CancellationToken cancellationToken)
    {
        var claimed = await store.ClaimAsync(_options.BatchSize, _options.LeaseDuration, cancellationToken);
        if (claimed is Failure<IReadOnlyList<OutboxClaim>, Error>(var error))
        {
            MessagingLogMessages.OutboxStoreFailed(_logger, "claim", "(batch)", error.GetType().Name, error.Message);
            await DelayQuietlyAsync(cancellationToken);
            return true;
        }

        var claims = ((Success<IReadOnlyList<OutboxClaim>, Error>)claimed).Value;
        foreach (var claim in claims)
            await DispatchAsync(claim, cancellationToken);

        return claims.Count > 0;
    }

    private async Task DelayQuietlyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_options.PollInterval, time, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DispatchAsync(OutboxClaim claim, CancellationToken cancellationToken)
    {
        var entry = claim.Entry;
        var outbound = new OutboundMessage
        {
            Destination = entry.Destination,
            MessageId = entry.Id,
            CorrelationId = entry.CorrelationId,
            ContentType = entry.ContentType,
            Body = entry.Body,
            Headers = entry.Headers,
            Type = entry.Type,
            OrderingKey = entry.OrderingKey,
        };

        var sent = await Guarded.RunAsync(_options.Resilience, ct => transport.SendAsync(outbound, ct), cancellationToken);
        if (sent is Failure<Unit, Error>(var failure))
        {
            await FailAsync(claim, failure, cancellationToken);
            return;
        }

        // The broker has the message, but only a completion the store confirmed makes it a dispatch: when the lease was lost another dispatcher
        // sends the entry again, so this one is reported as a store failure and counted as nothing, and the entry is counted once, by whoever completes it.
        var completed = await store.CompleteAsync(entry.Id, claim.LeaseToken, cancellationToken);
        if (completed is Failure<Unit, Error>(var completeError))
        {
            MessagingLogMessages.OutboxStoreFailed(_logger, "complete", entry.Id, completeError.GetType().Name, completeError.Message);
            return;
        }

        MessagingLogMessages.OutboxDispatched(_logger, entry.Id, entry.Destination);
        Count("sent");
    }

    private async Task FailAsync(OutboxClaim claim, Error failure, CancellationToken cancellationToken)
    {
        var entry = claim.Entry;
        var attempts = claim.Attempts + 1;
        var permanent = MessagingErrors.IsPermanent(failure) || attempts >= _options.MaxAttempts;

        Result<Unit, Error> settled;
        if (permanent)
        {
            settled = await store.ParkAsync(entry.Id, claim.LeaseToken, failure, cancellationToken);
            if (settled is Success<Unit, Error>)
            {
                MessagingLogMessages.OutboxParked(_logger, entry.Id, attempts, failure.Cause().GetType().Name);
                Count("parked");
            }
        }
        else
        {
            var delay = MessagingErrors.RetryAfterOf(failure) ?? _options.Backoff(attempts);
            settled = await store.RescheduleAsync(entry.Id, claim.LeaseToken, delay, failure, cancellationToken);
            if (settled is Success<Unit, Error>)
            {
                MessagingLogMessages.OutboxRescheduled(_logger, entry.Id, attempts, failure.Cause().GetType().Name, delay.TotalMilliseconds);
                Count("rescheduled");
            }
        }

        // A store that refused (a lost lease, a failed write) did not take the verdict: only the failure is reported, never a park or reschedule.
        if (settled is Failure<Unit, Error>(var storeError))
            MessagingLogMessages.OutboxStoreFailed(
                _logger, permanent ? "park" : "reschedule", entry.Id, storeError.GetType().Name, storeError.Message);
    }

    private static void Count(string result) =>
        MessagingTelemetry.OutboxDispatch.Add(1, new KeyValuePair<string, object?>(MessagingTelemetry.ResultTag, result));
}

/// <summary>Moves dead letters back to a queue. It publishes first and removes second, so a crash duplicates a message and never loses one.</summary>
internal sealed class DeadLetterReplayer(IDeadLetterTransport deadLetters, IMessageTransport transport, MessagingLoggers loggers) : IDeadLetterReplayer
{
    private static readonly string[] ReplayStripped =
    [
        MessagingHeaders.DeliveryAttempt,
        MessagingHeaders.DeadLetterReason,
        MessagingHeaders.DeadLetterErrorType,
        MessagingHeaders.DeadLetterErrorMessage,
        MessagingHeaders.OriginalQueue,
    ];

    private readonly ILogger _logger = loggers.Factory.CreateLogger(MessagingTelemetry.LoggerCategory);

    public async Task<Result<ReplayReport, Error>> ReplayAsync(string queue, ReplayOptions options, CancellationToken cancellationToken = default)
    {
        var matches = options.Filter ?? (_ => true);
        var report = options.DryRun
            ? await DryRunAsync(queue, options, matches, cancellationToken)
            : await ReplayLeasesAsync(queue, options, matches, cancellationToken);

        if (report is Success<ReplayReport, Error>(var done))
        {
            MessagingLogMessages.ReplayCompleted(_logger, queue, done.Examined, done.Replayed, done.Skipped, done.Failed, done.Duplicated);
            MessagingTelemetry.Operations.Add(1, new KeyValuePair<string, object?>("darkpeak.functional.messaging.operation", options.DryRun ? "replay_dry_run" : "replay"));
        }

        return report;
    }

    private async Task<Result<ReplayReport, Error>> DryRunAsync(
        string queue, ReplayOptions options, Func<DeadLetteredMessage, bool> matches, CancellationToken cancellationToken) =>
        (await deadLetters.PeekDeadLettersAsync(queue, options.MaxMessages, cancellationToken)).Map(messages => new ReplayReport(
            Examined: messages.Count,
            Replayed: 0,
            Skipped: messages.Count(message => !matches(message)),
            Failed: 0,
            Duplicated: 0));

    private async Task<Result<ReplayReport, Error>> ReplayLeasesAsync(
        string queue, ReplayOptions options, Func<DeadLetteredMessage, bool> matches, CancellationToken cancellationToken)
    {
        var received = await deadLetters.ReceiveDeadLettersAsync(queue, options.MaxMessages, cancellationToken);
        if (received is not Success<IReadOnlyList<IDeadLetterLease>, Error>(var leases))
            return Result.Failure<ReplayReport, Error>(((Failure<IReadOnlyList<IDeadLetterLease>, Error>)received).Error);

        int replayed = 0, skipped = 0, failed = 0, duplicated = 0;

        // The first lease that is not settled yet: whatever goes wrong, this one and every one after it are put back.
        var next = 0;
        try
        {
            while (next < leases.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var lease = leases[next];
                if (!matches(lease.Message))
                {
                    await TryReleaseAsync(lease);
                    skipped++;
                    next++;
                    continue;
                }

                switch (await ReplayOneAsync(lease, options, cancellationToken))
                {
                    case Replay.Failed:
                        failed++;
                        break;
                    case Replay.Duplicated:
                        duplicated++;
                        break;
                    default:
                        replayed++;
                        break;
                }

                next++;
                if (options.Throttle > TimeSpan.Zero && next < leases.Count)
                    await Task.Delay(options.Throttle, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            // A throwing filter or a cancelled send or throttle must not strand the leases that were not settled yet, and a lease that was
            // settled is never put back.
            for (var rest = next; rest < leases.Count; rest++)
                await TryReleaseAsync(leases[rest]);

            // Cancelling is an answer, not a report: what was replayed before stays replayed and everything else is back where it was.
            if (exception is OperationCanceledException)
                throw;

            return Result.Failure<ReplayReport, Error>(new InternalError
            {
                Message = $"Replaying {queue} stopped after {exception.GetType().Name}; the dead letters that were not replayed stay in place.",
                ExceptionType = exception.GetType().Name,
            });
        }

        return Result.Success<ReplayReport, Error>(new ReplayReport(leases.Count, replayed, skipped, failed, duplicated));
    }

    private enum Replay
    {
        Replayed,
        Failed,
        Duplicated,
    }

    private async Task<Replay> ReplayOneAsync(IDeadLetterLease lease, ReplayOptions options, CancellationToken cancellationToken)
    {
        var original = lease.Message.Delivery;
        var count = original.Headers.TryGetValue(MessagingHeaders.ReplayCount, out var previous) && int.TryParse(previous, out var n) ? n : 0;
        var headers = original.Headers
            .Where(pair => !ReplayStripped.Contains(pair.Key))
            .ToDictionary();
        headers[MessagingHeaders.ReplayCount] = (count + 1).ToString();

        // Publish first, remove second: a crash in between duplicates the message (same MessageId), it never loses it.
        var sent = await TransportCalls.SendAsync(
            transport,
            new OutboundMessage
            {
                Destination = options.Destination ?? lease.Message.OriginalQueue,
                MessageId = original.MessageId,
                CorrelationId = original.CorrelationId,
                ContentType = original.ContentType ?? "application/octet-stream",
                Body = original.Body,
                Type = original.Type,
                OrderingKey = original.OrderingKey,

                // A replayed request keeps its route back: without it the handler would answer into nothing and dead-letter again.
                ReplyTo = original.ReplyTo,
                Headers = headers,
            },
            cancellationToken);

        if (sent is Failure<Unit, Error>)
        {
            await TryReleaseAsync(lease);
            return Replay.Failed;
        }

        // The message is already sent: whatever goes wrong removing the dead letter, it is reported as a duplicate, never as a loss.
        try
        {
            return await lease.RemoveAsync(CancellationToken.None) is Failure<Unit, Error> ? Replay.Duplicated : Replay.Replayed;
        }
        catch (Exception)
        {
            return Replay.Duplicated;
        }
    }

    private async Task TryReleaseAsync(IDeadLetterLease lease)
    {
        // Cleanup runs even when the caller cancelled, so it ignores the caller's token.
        string reason;
        try
        {
            if (await lease.ReleaseAsync(CancellationToken.None) is not Failure<Unit, Error>(var error))
                return;

            reason = error.GetType().Name;
        }
        catch (Exception exception)
        {
            reason = exception.GetType().Name;
        }

        // The broker's lock runs out and puts the dead letter back; until then it is hidden, which an operator should be able to see.
        MessagingLogMessages.DeadLetterReleaseFailed(_logger, lease.Message.Delivery.MessageId, lease.Message.OriginalQueue, reason);
    }
}
