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
    /// and refuses a batch whose messages belong to different sessions, so a batch of many keys costs one send per key. The messages of one key (on one destination)
    /// are sent in order and stop at the first failure, whoever refuses the message: the broker, or this transport before sending (headers over the limits, no
    /// message id, a delay on a message with an ordering key). The first failure is reported as it is and every later message of that key fails with the code
    /// <c>ORDER_BLOCKED</c> and is not sent, so that a retry cannot put a newer message ahead of an older one; the messages before it are sent, and the other
    /// keys, the same key on other destinations and the messages without a key are not held back. Messages with a <see cref="OutboundMessage.DeliverAfter"/> are
    /// scheduled one by one.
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
        var groups = new List<(string Destination, List<Candidate> Members)>();
        var groupOf = new Dictionary<(string Destination, string? Session), List<Candidate>>();
        var scheduled = new List<Pending>();

        List<Candidate> GroupFor(OutboundMessage message)
        {
            if (!groupOf.TryGetValue((message.Destination, message.OrderingKey), out var group))
            {
                groupOf[(message.Destination, message.OrderingKey)] = group = [];
                groups.Add((message.Destination, group));
            }

            return group;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            switch (Prepare(message))
            {
                // A message the transport refuses before sending fails alone, unless it has an ordering key: it then keeps its place in the group of its key,
                // because it is the first failure of that key and the newer messages of the key must not be sent past it.
                case Failure<ServiceBusMessage, Error>(var error) when message.OrderingKey is null:
                    results[i] = Result.Failure<Unit, Error>(error);
                    break;
                case Failure<ServiceBusMessage, Error> refused:
                    GroupFor(message).Add(new Candidate(i, message, refused));
                    break;
                case Success<ServiceBusMessage, Error>(var outgoing) when IsScheduled(message):
                    scheduled.Add(new Pending(i, message, outgoing));
                    break;
                case Success<ServiceBusMessage, Error> prepared:
                    GroupFor(message).Add(new Candidate(i, message, prepared));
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
    // messages of an ordering key stop at the first one that fails and the rest are not sent: a retry must never put a newer message ahead of an older one. That
    // holds for a message the transport refuses before sending too (it is a candidate in its place, with its refusal): it is reported as it is and the messages
    // after it fail with ORDER_BLOCKED.
    private async Task SendGroupAsync(string destination, List<Candidate> group, Result<Unit, Error>[] results, CancellationToken cancellationToken)
    {
        var ordered = group[0].Source.OrderingKey is not null;
        var next = 0;

        // The group could not be reached at all: the messages from here on fail with that error, but one the transport refused keeps its own reason, which is
        // true whatever the state of the destination.
        void FailRest(Error error)
        {
            for (; next < group.Count; next++)
                results[group[next].Index] = Result.Failure<Unit, Error>(group[next].Prepared is Failure<ServiceBusMessage, Error>(var refusal) ? refusal : error);
        }

        // An earlier message of the key failed, so nothing newer is sent.
        void BlockRest()
        {
            var blocked = Result.Failure<Unit, Error>(ServiceBusFailures.Blocked(destination));
            for (; next < group.Count; next++)
                results[group[next].Index] = blocked;
        }

        // Reports a message the transport refused before sending, as it is, and says whether this one was.
        bool Refuse(Candidate item)
        {
            if (item.Prepared is not Failure<ServiceBusMessage, Error>(var refusal))
                return false;

            results[item.Index] = Result.Failure<Unit, Error>(refusal);
            next++;
            return true;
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
            // A refused message needs no batch.
            if (Refuse(group[next]))
            {
                if (!ordered)
                    continue;

                BlockRest();
                return;
            }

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
                    if (Refuse(item))
                    {
                        blocked = ordered;
                        continue;
                    }

                    if (item.Prepared is not Success<ServiceBusMessage, Error>(var message))
                        throw new InvalidOperationException("Unreachable: a candidate is refused or prepared.");

                    bool added;
                    try
                    {
                        added = batch.TryAddMessage(message);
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
                        members.Add(new Pending(item.Index, item.Source, message));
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
                    BlockRest();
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

    // A message of a group, in its place: prepared, or (for a message with an ordering key only) refused by the transport before sending, so that the failure keeps
    // the place of the message in its key.
    private readonly record struct Candidate(int Index, OutboundMessage Source, Result<ServiceBusMessage, Error> Prepared);
}
