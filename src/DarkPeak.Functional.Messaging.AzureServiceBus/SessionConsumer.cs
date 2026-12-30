using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>
/// Consumes a session-enabled queue: an ordered endpoint (one accept worker per unit of concurrency, each holding one session at a time), or the one
/// fixed session of a reply channel. Within a session the pump keeps a window of at most <c>MaxInFlightPerKey</c> deliveries in the processor, takes the
/// messages in sequence order and enters the processor for them one after the other (the call, not its completion), so that a window of one key
/// reaches the processor in publish order. A handed-back message is abandoned in place: it keeps its sequence number, so it is the first message the
/// session hands out again, and the pump takes no message after it until everything in flight has settled. The same holds for a message that could not
/// be settled (a complete, an abandon or a dead-lettering the broker did not confirm): it may still be locked here, and the next receive would hand out
/// the message after it, so the pump stops, waits for what is in flight and releases the session; the broker then hands the message out again first.
/// </summary>
internal sealed class SessionConsumer : ConsumerEngine
{
    // Why a session was given up, as the log says it: a message could not be settled.
    private const string Unsettled = "unsettled";

    private readonly string? _fixedSession;
    private ServiceBusSessionReceiver? _preAccepted;

    public SessionConsumer(
        ServiceBusContext context,
        ConsumeEndpoint endpoint,
        DeliveryProcessor process,
        Action<ConsumerEngine>? onClosed,
        string? fixedSession = null,
        ServiceBusSessionReceiver? preAccepted = null)
        : base(context, endpoint, process, onClosed)
    {
        _fixedSession = fixedSession;
        _preAccepted = preAccepted;
    }

    protected override int WorkerCount => _fixedSession is null ? Endpoint.MaxConcurrency : 1;

    protected override async Task RunWorkerAsync(int index, CancellationToken stop)
    {
        try
        {
            await AcceptAndRunAsync(stop);
        }
        finally
        {
            // A reply channel closed before its worker took the session it was opened with would otherwise leave that session locked until the lock lapses.
            if (Interlocked.Exchange(ref _preAccepted, null) is { } untouched)
                await Context.CloseAsync(untouched, Endpoint.Queue);
        }
    }

    private async Task AcceptAndRunAsync(CancellationToken stop)
    {
        var failures = 0;
        var unsettled = 0;
        while (!stop.IsCancellationRequested)
        {
            await Gate.WaitUntilOpenAsync(stop);
            var epoch = Gate.Token;
            try
            {
                var receiver = await AcceptAsync(stop);
                if (receiver is null)
                    continue;

                failures = 0;
                if (await RunSessionAsync(receiver, stop) == Unsettled)
                {
                    // The session was given up because a message could not be settled. When that goes on (a settlement the broker keeps refusing), taking the
                    // session at once would only repeat it, so each time in a row waits longer.
                    await Task.Delay(Backoff.After(++unsettled), Context.Time, stop);
                }
                else
                {
                    unsettled = 0;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                failures++;
                await RecoverAsync(exception, failures, epoch, stop);
            }
        }
    }

    // Returns null when there is nothing to hold now: the consumer was paused while waiting, or no session had a message (the broker's way of saying so).
    private async Task<ServiceBusSessionReceiver?> AcceptAsync(CancellationToken stop)
    {
        if (Interlocked.Exchange(ref _preAccepted, null) is { } first)
        {
            Context.Logger.SessionAccepted(Endpoint.Queue);
            return first;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Gate.Token, stop);
        var options = new ServiceBusSessionReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock, PrefetchCount = 0 };
        try
        {
            var receiver = _fixedSession is null
                ? await Context.Client.AcceptNextSessionAsync(Endpoint.Queue, options, linked.Token)
                : await Context.Client.AcceptSessionAsync(Endpoint.Queue, _fixedSession, options, linked.Token);

            MarkRunning();
            Context.Logger.SessionAccepted(Endpoint.Queue);
            return receiver;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            return null;
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.ServiceTimeout && _fixedSession is null)
        {
            MarkRunning();
            return null;
        }
    }

    private async Task<string> RunSessionAsync(ServiceBusSessionReceiver receiver, CancellationToken stop)
    {
        using var state = new SessionState(Math.Min(Endpoint.MaxInFlightPerKey, Endpoint.MaxConcurrency));
        using var done = new CancellationTokenSource();
        var keeping = KeepSessionAsync(receiver, state, Context.Time.GetUtcNow(), done.Token);
        var why = "failed";
        try
        {
            why = await PumpAsync(receiver, state, stop);
        }
        catch (Exception exception) when (ServiceBusFailures.Classify(exception) == ConsumerFailure.SessionLost)
        {
            NoteLost(state);
            why = "lost";
        }
        finally
        {
            // The deliveries in flight settle through this receiver and under this session lock, so both outlive them.
            await state.InFlight.WhenIdle;
            await done.CancelAsync();
            await keeping;
            await Context.CloseAsync(receiver, Endpoint.Queue);
            Context.Logger.SessionReleased(Endpoint.Queue, why);
        }

        return why;
    }

    private async Task<string> PumpAsync(ServiceBusSessionReceiver receiver, SessionState state, CancellationToken stop)
    {
        var wait = _fixedSession is null ? Context.Options.SessionIdleTimeout : Context.Options.ReceiveWaitTime;
        while (true)
        {
            if (stop.IsCancellationRequested)
                return "stopped";

            if (Gate.IsPaused)
                return "paused";

            if (state.IsLost)
                return "lost";

            // A message could not be settled, so the broker may still hold it: nothing newer may be taken past it. Giving the session up releases it, and the
            // broker hands it out again, in place, the next time the session is accepted.
            if (state.IsUnsettled)
                return Unsettled;

            // A message was handed back: nothing newer may be taken until everything in flight has settled, so that the handed-back message comes first.
            while (state.HandedBack)
            {
                state.HandedBack = false;
                await state.InFlight.WhenIdle;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(Gate.Token, stop, state.LostToken, state.UnsettledToken);
            var held = 0;
            var started = 0;
            try
            {
                await state.Window.WaitAsync(linked.Token);
                held = 1;
                while (held < state.WindowSize && state.Window.Wait(0))
                    held++;

                if (state.HandedBack || state.IsUnsettled)
                    continue;

                var messages = await receiver.ReceiveMessagesAsync(held, wait, linked.Token);
                MarkRunning();
                if (messages.Count == 0)
                {
                    if (_fixedSession is null && state.InFlight.Count == 0)
                        return "idle";

                    continue;
                }

                started = await EnterAsync(receiver, state, messages, Context.Time.GetUtcNow(), linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // Paused, stopping, the session lost or given up: the loop condition decides what happens next.
            }
            finally
            {
                if (held > started)
                    state.Window.Release(held - started);
            }
        }
    }

    // Starts the deliveries of one receive in order, each as soon as a slot is free. The messages not started because the consumer paused, stopped or
    // handed a message back meanwhile are handed back too: they keep their place, so the session gives them out again first.
    private async Task<int> EnterAsync(
        ServiceBusSessionReceiver receiver,
        SessionState state,
        IReadOnlyList<ServiceBusReceivedMessage> messages,
        DateTimeOffset receivedAt,
        CancellationToken token)
    {
        var started = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            var slot = await TakeSlotAsync(token);
            if (slot && (state.HandedBack || token.IsCancellationRequested))
            {
                Slots.Release();
                slot = false;
            }

            if (!slot)
            {
                // A message that could not be given back may still be locked here, so the session must not go on past it.
                if (!state.IsLost && !await HandBackAsync(receiver, messages.Skip(i)))
                    NoteUnsettled(state);

                break;
            }

            started++;
            StartDelivery(JobFor(receiver, state, messages[i], receivedAt), inline: true);
        }

        return started;
    }

    private async Task<bool> TakeSlotAsync(CancellationToken token)
    {
        if (Slots.Wait(0))
            return true;

        try
        {
            await Slots.WaitAsync(token);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
    }

    private DeliveryJob JobFor(ServiceBusSessionReceiver receiver, SessionState state, ServiceBusReceivedMessage message, DateTimeOffset receivedAt) => new()
    {
        Receiver = receiver,
        Message = message,
        Delivery = ServiceBusMessageMapper.ToDelivery(message, Endpoint.Queue),
        ReceivedAt = receivedAt,
        Tracker = state.InFlight,
        Release = () =>
        {
            state.Window.Release();
            Slots.Release();
        },
        Ordered = Endpoint.Ordered,
        RenewMessageLock = false,
        SessionLost = state.LostToken,
        OnHandback = () => state.HandedBack = true,
        OnLockLost = () => NoteLost(state),
        OnUnsettled = Endpoint.Ordered ? () => NoteUnsettled(state) : null,
    };

    private void NoteLost(SessionState state)
    {
        if (state.MarkLost())
            Context.Logger.SessionLockLost(Endpoint.Queue);
    }

    private void NoteUnsettled(SessionState state)
    {
        if (state.MarkUnsettled())
            Context.Logger.SessionGivenUp(Endpoint.Queue);
    }

    // Renews the session lock for as long as the session is held, which is also what keeps every message of the session locked.
    private async Task KeepSessionAsync(ServiceBusSessionReceiver receiver, SessionState state, DateTimeOffset acceptedAt, CancellationToken done)
    {
        var time = Context.Time;
        var observed = receiver.SessionLockedUntil - acceptedAt;
        var duration = observed > TimeSpan.Zero ? observed : LockWatch.FallbackLockDuration;
        var interval = LockWatch.RenewalInterval(duration);
        var expires = acceptedAt + duration;
        var next = interval;
        try
        {
            while (true)
            {
                await Task.Delay(next, time, done);
                var now = time.GetUtcNow();
                try
                {
                    await receiver.RenewSessionLockAsync(done);
                    expires = now + duration;
                    next = interval;
                }
                catch (OperationCanceledException) when (done.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    if (ServiceBusFailures.IsLockLost(exception) || ServiceBusFailures.Classify(exception) == ConsumerFailure.Fatal || now >= expires)
                    {
                        NoteLost(state);
                        return;
                    }

                    Context.Logger.SessionLockRenewalFailed(Endpoint.Queue, ServiceBusFailures.Reason(exception));
                    next = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(1).Ticks, interval.Ticks / 4));
                }
            }
        }
        catch (OperationCanceledException) when (done.IsCancellationRequested)
        {
        }
    }

    /// <summary>What one held session needs: its window, what is in flight, whether its lock is gone and whether a message of it could not be settled.</summary>
    private sealed class SessionState(int windowSize) : IDisposable
    {
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationTokenSource _unsettled = new();
        private int _isLost;
        private int _isUnsettled;

        public int WindowSize { get; } = windowSize;

        public SemaphoreSlim Window { get; } = new(windowSize, windowSize);

        public InFlight InFlight { get; } = new();

        public CancellationToken LostToken => _lost.Token;

        /// <summary>Gets a token that is cancelled when a message could not be settled, so that the receive in progress stops.</summary>
        public CancellationToken UnsettledToken => _unsettled.Token;

        public bool IsLost => Volatile.Read(ref _isLost) != 0;

        public bool IsUnsettled => Volatile.Read(ref _isUnsettled) != 0;

        public volatile bool HandedBack;

        /// <summary>Records that the session lock is gone and cancels the deliveries in flight.</summary>
        /// <returns><c>true</c> for the first call.</returns>
        public bool MarkLost()
        {
            if (Interlocked.Exchange(ref _isLost, 1) != 0)
                return false;

            _lost.Cancel();
            return true;
        }

        /// <summary>Records that a message could not be settled, which stops the pump taking messages; the deliveries in flight carry on.</summary>
        /// <returns><c>true</c> for the first call.</returns>
        public bool MarkUnsettled()
        {
            if (Interlocked.Exchange(ref _isUnsettled, 1) != 0)
                return false;

            _unsettled.Cancel();
            return true;
        }

        public void Dispose()
        {
            Window.Dispose();
            _lost.Dispose();
            _unsettled.Dispose();
        }
    }
}
