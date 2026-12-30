using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Pause and resume for one consumer, from an operator, from an open circuit or from a dead letter (stop the line). Every call into the
/// handle runs off the delivery path, because a transport may wait for in-flight deliveries when it pauses. A delivery that reaches the
/// runtime while the gate is closed waits for it to reopen.
/// </summary>
internal sealed class ConsumerGate(string name, string queue, TimeProvider time, ILogger logger)
{
    // When a call into the handle has failed and the gate is not in the state it wants, how long until it tries again.
    internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly Lock _state = new();
    private IConsumerHandle? _handle;
    private bool _manual;
    private bool _lineStopped;
    private bool _detached;

    // What the handle was last told, once the handle accepted it; null when that is not known (nothing was sent yet, or a cancelled call may or may not have arrived).
    // Read and written under the state lock, because the delivery gate depends on it.
    private bool? _paused = false;
    private DateTimeOffset _circuitUntil;
    private ITimer? _timer;
    private TaskCompletionSource _reopened = Open();

    internal void Attach(IConsumerHandle handle)
    {
        lock (_state)
        {
            _handle = handle;
            _detached = false;
        }

        _ = ApplyAsync(CancellationToken.None);
    }

    /// <summary>
    /// Called when the consumer starts to stop: no timer or wish acts on the handle any more, because the handle is about to be stopped and
    /// disposed. A pause or resume asked for afterwards fails.
    /// </summary>
    internal void Detach()
    {
        lock (_state)
        {
            _detached = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>
    /// An operator's pause or resume. The caller's cancellation reaches the handle, and a failure comes back as a failure with the gate left
    /// as it was, so the same call can be repeated.
    /// </summary>
    internal async Task<Result<Unit, Error>> SetManualAsync(bool paused, CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            bool wasManual, wasLineStopped;
            lock (_state)
            {
                (wasManual, wasLineStopped) = (_manual, _lineStopped);
                _manual = paused;
                if (!paused)
                    _lineStopped = false;
            }

            var applied = false;
            try
            {
                var result = await ApplyLockedAsync(cancellationToken);
                applied = result.IsSuccess;
                return result;
            }
            finally
            {
                if (!applied)
                {
                    // The operator is told it failed, so the wish does not stay behind to be carried out later by itself.
                    var now = time.GetUtcNow();
                    lock (_state)
                    {
                        (_manual, _lineStopped) = (wasManual, wasLineStopped);
                        UpdateGate(now);
                    }

                    Rearm(now);
                }
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    internal void PauseForCircuit(TimeSpan duration)
    {
        var now = time.GetUtcNow();
        lock (_state)
        {
            if (now + duration > _circuitUntil)
                _circuitUntil = now + duration;

            UpdateGate(now);
        }

        _ = Task.Run(() => ApplyAsync(CancellationToken.None));
    }

    internal void StopTheLine()
    {
        lock (_state)
        {
            _lineStopped = true;
            UpdateGate(time.GetUtcNow());
        }

        _ = Task.Run(() => ApplyAsync(CancellationToken.None));
    }

    internal ConsumerStatus Status()
    {
        var now = time.GetUtcNow();
        var handle = _handle?.Status;
        lock (_state)
        {
            var state = handle?.State ?? ConsumerState.Stopped;
            return new ConsumerStatus(
                queue, state, handle?.Since ?? now, _manual || _lineStopped, _circuitUntil > now ? _circuitUntil : null, handle?.LastError);
        }
    }

    internal Task WaitUntilOpenAsync(CancellationToken cancellationToken)
    {
        lock (_state)
            return _reopened.Task.WaitAsync(cancellationToken);
    }

    // For the changes nobody waits for (a circuit that opens, a dead letter that stops the line, a timer, the first apply): a failure is logged
    // and the timer tries again.
    private async Task ApplyAsync(CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            await ApplyLockedAsync(cancellationToken);
        }
        finally
        {
            _mutex.Release();
        }
    }

    // Called with the mutex held. The handle is told only what it does not already know, and what it was told is remembered only once it
    // accepted it, so a failed call leaves the gate wanting a state it is not in, and the next call (or the retry timer) sends it again.
    // The deliveries waiting at the runtime are let go only once the handle is known to be running, never while a resume is still in
    // progress or after it failed.
    private async Task<Result<Unit, Error>> ApplyLockedAsync(CancellationToken cancellationToken)
    {
        bool wanted;
        string reason;
        IConsumerHandle? handle;
        bool detached;
        lock (_state)
        {
            (wanted, reason) = UpdateGate(time.GetUtcNow());
            (handle, detached) = (_handle, _detached);
        }

        try
        {
            if (detached)
                return Result.Failure<Unit, Error>(new ExternalServiceError { Message = $"Consumer {name} is stopping.", Code = "CONSUMER_STOPPED" });

            if (handle is null || Paused() == wanted)
                return Result.Success<Unit, Error>(Unit.Value);

            try
            {
                if (wanted)
                    await handle.PauseAsync(cancellationToken);
                else
                    await handle.ResumeAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The call may or may not have arrived, so what the handle does is unknown: the next call is sent whatever it wants.
                SetPaused(null);
                throw;
            }
            catch (Exception exception)
            {
                if (IsDetached())
                    return Result.Failure<Unit, Error>(new ExternalServiceError { Message = $"Consumer {name} is stopping.", Code = "CONSUMER_STOPPED" });

                MessagingLogMessages.ControlFailed(logger, exception, name);
                return Result.Failure<Unit, Error>(new ExternalServiceError
                {
                    Message = $"Consumer {name} could not be {(wanted ? "paused" : "resumed")}.",
                    Code = "CONSUMER_CONTROL_FAILED",
                });
            }

            SetPaused(wanted);
            lock (_state)
                UpdateGate(time.GetUtcNow());

            if (wanted)
            {
                MessagingTelemetry.ConsumerPauses.Add(1, new KeyValuePair<string, object?>(MessagingTelemetry.PauseReasonTag, reason));
                MessagingLogMessages.ConsumerPaused(logger, name, reason);
            }
            else
            {
                MessagingLogMessages.ConsumerResumed(logger, name);
            }

            return Result.Success<Unit, Error>(Unit.Value);
        }
        finally
        {
            Rearm(time.GetUtcNow());
        }
    }

    private bool? Paused()
    {
        lock (_state)
            return _paused;
    }

    private void SetPaused(bool? paused)
    {
        lock (_state)
            _paused = paused;
    }

    private bool IsDetached()
    {
        lock (_state)
            return _detached;
    }

    // Decides what the gate wants now and opens or closes it for the deliveries waiting at the runtime. It is open when nothing wants a
    // pause and the handle is known to be running (or there is no handle to run). Called with the state lock held.
    private (bool Paused, string Reason) UpdateGate(DateTimeOffset now)
    {
        var wanted = Wanted(now);
        var open = !wanted.Paused && (_handle is null || _paused == false);
        _reopened = open ? Reopen(_reopened) : Closed(_reopened);
        return wanted;
    }

    // Called with the state lock held.
    private (bool Paused, string Reason) Wanted(DateTimeOffset now) =>
        (_manual || _lineStopped || _circuitUntil > now, _manual ? "manual" : _lineStopped ? "dead_letter" : "circuit");

    // One timer, for whichever comes first, the end of the circuit's pause or the retry of a call that failed. A consumer that is stopping has none.
    private void Rearm(DateTimeOffset now)
    {
        lock (_state)
        {
            _timer?.Dispose();
            _timer = null;
            if (_detached)
                return;

            TimeSpan? due = _handle is not null && _paused != Wanted(now).Paused
                ? RetryAfterFailure
                : _circuitUntil > now ? _circuitUntil - now : null;
            if (due is { } wait)
                _timer = time.CreateTimer(_ => _ = ApplyAsync(CancellationToken.None), null, wait, System.Threading.Timeout.InfiniteTimeSpan);
        }
    }

    private static TaskCompletionSource Open()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    private static TaskCompletionSource Closed(TaskCompletionSource current) =>
        current.Task.IsCompleted ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : current;

    private static TaskCompletionSource Reopen(TaskCompletionSource current)
    {
        current.TrySetResult();
        return current;
    }
}

/// <summary>Holds the gate of every registered consumer and is what <see cref="IConsumerControl"/> talks to.</summary>
internal sealed class ConsumerRegistry(TimeProvider time, MessagingLoggers loggers) : IConsumerControl
{
    private readonly ConcurrentDictionary<string, ConsumerGate> _gates = new();
    private readonly ILogger _logger = loggers.Factory.CreateLogger(MessagingTelemetry.LoggerCategory);

    internal ConsumerGate Register(string name, string queue) => _gates.GetOrAdd(name, _ => new ConsumerGate(name, queue, time, _logger));

    public IReadOnlyCollection<string> Consumers => [.. _gates.Keys];

    public Task<Result<Unit, Error>> PauseAsync(string consumer, CancellationToken cancellationToken = default) =>
        Set(consumer, paused: true, cancellationToken);

    public Task<Result<Unit, Error>> ResumeAsync(string consumer, CancellationToken cancellationToken = default) =>
        Set(consumer, paused: false, cancellationToken);

    public Result<ConsumerStatus, Error> Status(string consumer) =>
        _gates.TryGetValue(consumer, out var gate)
            ? Result.Success<ConsumerStatus, Error>(gate.Status())
            : Result.Failure<ConsumerStatus, Error>(NotFound(consumer));

    private async Task<Result<Unit, Error>> Set(string consumer, bool paused, CancellationToken cancellationToken)
    {
        if (!_gates.TryGetValue(consumer, out var gate))
            return Result.Failure<Unit, Error>(NotFound(consumer));

        var result = await gate.SetManualAsync(paused, cancellationToken);
        if (result.IsSuccess)
        {
            MessagingTelemetry.Operations.Add(
                1,
                new KeyValuePair<string, object?>("darkpeak.functional.messaging.operation", paused ? "pause" : "resume"));
        }

        return result;
    }

    private static NotFoundError NotFound(string consumer) => new()
    {
        Message = $"No consumer named {consumer}.",
        ResourceType = "consumer",
        ResourceId = consumer,
    };
}
