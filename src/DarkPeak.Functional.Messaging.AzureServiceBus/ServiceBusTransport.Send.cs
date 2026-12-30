using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

public sealed partial class ServiceBusTransport
{
    private static readonly Result<Unit, Error> Sent = Result.Success<Unit, Error>(Unit.Value);

    /// <summary>
    /// Sends one message to a queue or topic and returns once the broker has accepted it. A message with a <see cref="OutboundMessage.DeliverAfter"/> is
    /// scheduled instead; a message with an <see cref="OutboundMessage.OrderingKey"/> becomes a message of that session. The broker-level message id is
    /// the logical id, so duplicate detection on the entity absorbs a re-send of the same message (a replay, with the replay count header, gets an id of its
    /// own). A broker failure comes back as a <see cref="PublishError"/>; only the caller's cancellation is thrown.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>Success once accepted, or the failure.</returns>
    public async Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        return Prepare(message) switch
        {
            Failure<ServiceBusMessage, Error>(var error) => Result.Failure<Unit, Error>(error),
            Success<ServiceBusMessage, Error>(var outgoing) => await DeliverAsync(message, outgoing, cancellationToken),
            _ => throw new InvalidOperationException("Unreachable: a result is a success or a failure."),
        };
    }

    /// <summary>
    /// Sends several messages with the broker's native batches, one result each and in order. Messages for one destination and one ordering key share
    /// batches (a new batch starts when one is full, and a message too large for an empty batch, or with headers over the broker's limits, fails on its
    /// own); a batch is accepted or refused as a whole, except that a batch the broker refuses for what one of its messages can contain is sent again message
    /// by message, so that only the message at fault fails. A native batch never mixes ordering keys: a partitioned entity routes a message by its session id
    /// and refuses a batch whose messages belong to different sessions, so a batch of many keys costs one send per key. The messages of one key are sent in
    /// order and stop at the first failure (the rest fail with the code <c>ORDER_BLOCKED</c>), so that a retry cannot put a newer message ahead of an older
    /// one. Messages with a <see cref="OutboundMessage.DeliverAfter"/> are scheduled one by one.
    /// </summary>
    /// <param name="messages">The messages.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>One result per message, in order.</returns>
    public async Task<IReadOnlyList<Result<Unit, Error>>> SendBatchAsync(IReadOnlyList<OutboundMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var results = new Result<Unit, Error>[messages.Count];
        var groups = new List<(string Destination, List<Pending> Members)>();
        var groupOf = new Dictionary<(string Destination, string? Session), List<Pending>>();
        var scheduled = new List<Pending>();
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            switch (Prepare(message))
            {
                case Failure<ServiceBusMessage, Error>(var error):
                    results[i] = Result.Failure<Unit, Error>(error);
                    break;
                case Success<ServiceBusMessage, Error>(var outgoing) when IsScheduled(message):
                    scheduled.Add(new Pending(i, message, outgoing));
                    break;
                case Success<ServiceBusMessage, Error>(var outgoing):
                    if (!groupOf.TryGetValue((message.Destination, outgoing.SessionId), out var group))
                    {
                        groupOf[(message.Destination, outgoing.SessionId)] = group = [];
                        groups.Add((message.Destination, group));
                    }

                    group.Add(new Pending(i, message, outgoing));
                    break;
            }
        }

        foreach (var (destination, members) in groups)
            await SendGroupAsync(destination, members, results, cancellationToken);

        foreach (var pending in scheduled)
            results[pending.Index] = await DeliverAsync(pending.Source, pending.Message, cancellationToken);

        return results;
    }

    private static bool IsScheduled(OutboundMessage message) => message.DeliverAfter is { } delay && delay > TimeSpan.Zero;

    // Scheduled copies lose their position, so an ordered publish never carries a delay (design 8.2).
    private static Result<ServiceBusMessage, Error> Prepare(OutboundMessage message) =>
        IsScheduled(message) && message.OrderingKey is not null
            ? Result.Failure<ServiceBusMessage, Error>(new PublishError
            {
                Destination = message.Destination,
                Code = PublishError.DeliverAfterUnsupportedCode,
                Message = "A message with an ordering key is never scheduled: a scheduled message is enqueued when it is due, behind the messages of its session published after it.",
            })
            : ServiceBusMessageMapper.ToMessage(message);

    private async Task<Result<Unit, Error>> DeliverAsync(OutboundMessage source, ServiceBusMessage outgoing, CancellationToken cancellationToken)
    {
        try
        {
            var sender = SenderFor(source.Destination);
            if (source.DeliverAfter is { } delay && delay > TimeSpan.Zero)
                await sender.ScheduleMessageAsync(outgoing, _time.GetUtcNow() + delay, cancellationToken);
            else
                await sender.SendMessageAsync(outgoing, cancellationToken);

            return Sent;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result.Failure<Unit, Error>(ServiceBusFailures.ToPublishError(exception, source.Destination));
        }
    }

    // Sends the messages of one destination and one session (or of none) as native batches. A message that cannot be sent fails alone. A batch the broker refuses
    // fails whole, unless the refusal can be about what one message contains: then its messages are sent one at a time, so that only the offender fails. The
    // messages of an ordering key stop at the first one that fails and the rest are not sent: a retry must never put a newer message ahead of an older one.
    private async Task SendGroupAsync(string destination, List<Pending> group, Result<Unit, Error>[] results, CancellationToken cancellationToken)
    {
        var ordered = group[0].Message.SessionId is not null;
        var next = 0;

        void FailRest(Error error)
        {
            for (; next < group.Count; next++)
                results[group[next].Index] = Result.Failure<Unit, Error>(error);
        }

        ServiceBusSender sender;
        try
        {
            sender = SenderFor(destination);
        }
        catch (Exception exception)
        {
            FailRest(ServiceBusFailures.ToPublishError(exception, destination));
            return;
        }

        while (next < group.Count)
        {
            ServiceBusMessageBatch batch;
            try
            {
                batch = await sender.CreateMessageBatchAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                FailRest(ServiceBusFailures.ToPublishError(exception, destination));
                return;
            }

            using (batch)
            {
                var members = new List<Pending>();
                var blocked = false;
                while (next < group.Count && !blocked)
                {
                    var item = group[next];
                    bool added;
                    try
                    {
                        added = batch.TryAddMessage(item.Message);
                    }
                    catch (Exception exception)
                    {
                        results[item.Index] = Result.Failure<Unit, Error>(ServiceBusFailures.ToPublishError(exception, destination));
                        next++;
                        blocked = ordered;
                        continue;
                    }

                    if (added)
                    {
                        members.Add(item);
                        next++;
                    }
                    else if (batch.Count == 0)
                    {
                        results[item.Index] = Result.Failure<Unit, Error>(ServiceBusFailures.TooLarge(destination));
                        next++;
                        blocked = ordered;
                    }
                    else
                    {
                        break;
                    }
                }

                if (members.Count > 0 && !await SendMembersAsync(sender, batch, destination, members, ordered, results, cancellationToken))
                    blocked = ordered;

                if (blocked)
                {
                    FailRest(ServiceBusFailures.Blocked(destination));
                    return;
                }
            }
        }
    }

    // Sends one batch and says whether every member was accepted.
    private async Task<bool> SendMembersAsync(
        ServiceBusSender sender, ServiceBusMessageBatch batch, string destination, List<Pending> members, bool ordered, Result<Unit, Error>[] results, CancellationToken cancellationToken)
    {
        try
        {
            await sender.SendMessagesAsync(batch, cancellationToken);
            foreach (var member in members)
                results[member.Index] = Sent;

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (members.Count > 1 && ServiceBusFailures.IsContentRefusal(exception))
        {
            _logger.BatchRefused(destination, ServiceBusFailures.Reason(exception), members.Count);
            return await SendSeparatelyAsync(destination, members, ordered, results, cancellationToken);
        }
        catch (Exception exception)
        {
            var failure = Result.Failure<Unit, Error>(ServiceBusFailures.ToPublishError(exception, destination));
            foreach (var member in members)
                results[member.Index] = failure;

            return false;
        }
    }

    // A refused batch means nothing was accepted, so each of its messages is sent on its own, in order. After the first failure an ordered group sends no more.
    private async Task<bool> SendSeparatelyAsync(string destination, List<Pending> members, bool ordered, Result<Unit, Error>[] results, CancellationToken cancellationToken)
    {
        var allSent = true;
        foreach (var member in members)
        {
            if (!allSent && ordered)
            {
                results[member.Index] = Result.Failure<Unit, Error>(ServiceBusFailures.Blocked(destination));
                continue;
            }

            var outcome = await DeliverAsync(member.Source, member.Message, cancellationToken);
            results[member.Index] = outcome;
            allSent &= outcome is Success<Unit, Error>;
        }

        return allSent;
    }

    private readonly record struct Pending(int Index, OutboundMessage Source, ServiceBusMessage Message);
}
