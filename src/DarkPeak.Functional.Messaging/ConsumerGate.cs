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
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly Lock _state = new();
    private IConsumerHandle? _handle;
    private bool _manual;
    private bool _lineStopped;
    private bool _paused;
    private DateTimeOffset _circuitUntil;
    private ITimer? _timer;
    private TaskCompletionSource _reopened = Open();

    internal void Attach(IConsumerHandle handle)
    {
        _handle = handle;
        _ = Task.Run(ApplyAsync);
    }

    internal Task SetManualAsync(bool paused)
    {
        lock (_state)
        {
            _manual = paused;
            if (!paused)
                _lineStopped = false;
        }

        return ApplyAsync();
    }

    internal void PauseForCircuit(TimeSpan duration)
    {
        var until = time.GetUtcNow() + duration;
        lock (_state)
        {
            if (until > _circuitUntil)
                _circuitUntil = until;
        }

        _ = Task.Run(ApplyAsync);
    }

    internal void StopTheLine()
    {
        lock (_state)
        {
            _lineStopped = true;
            _reopened = Closed(_reopened);
        }

        _ = Task.Run(ApplyAsync);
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

    private async Task ApplyAsync()
    {
        await _mutex.WaitAsync();
        try
        {
            var now = time.GetUtcNow();
            bool wanted;
            string reason;
            lock (_state)
            {
                wanted = _manual || _lineStopped || _circuitUntil > now;
                reason = _manual ? "manual" : _lineStopped ? "dead_letter" : "circuit";
                _reopened = wanted ? Closed(_reopened) : Reopen(_reopened);
            }

            if (_handle is { } handle && wanted != _paused)
            {
                _paused = wanted;
                if (wanted)
                {
                    MessagingTelemetry.ConsumerPauses.Add(1, new KeyValuePair<string, object?>(MessagingTelemetry.PauseReasonTag, reason));
                    MessagingLogMessages.ConsumerPaused(logger, name, reason);
                    await handle.PauseAsync(CancellationToken.None);
                }
                else
                {
                    MessagingLogMessages.ConsumerResumed(logger, name);
                    await handle.ResumeAsync(CancellationToken.None);
                }
            }

            _timer?.Dispose();
            _timer = _circuitUntil > now
                ? time.CreateTimer(_ => _ = ApplyAsync(), null, _circuitUntil - now, System.Threading.Timeout.InfiniteTimeSpan)
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            MessagingLogMessages.ControlFailed(logger, exception, name);
        }
        finally
        {
            _mutex.Release();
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

    public async Task<Result<Unit, Error>> PauseAsync(string consumer, CancellationToken cancellationToken = default) =>
        await Set(consumer, paused: true);

    public async Task<Result<Unit, Error>> ResumeAsync(string consumer, CancellationToken cancellationToken = default) =>
        await Set(consumer, paused: false);

    public Result<ConsumerStatus, Error> Status(string consumer) =>
        _gates.TryGetValue(consumer, out var gate)
            ? Result.Success<ConsumerStatus, Error>(gate.Status())
            : Result.Failure<ConsumerStatus, Error>(NotFound(consumer));

    private async Task<Result<Unit, Error>> Set(string consumer, bool paused)
    {
        if (!_gates.TryGetValue(consumer, out var gate))
            return Result.Failure<Unit, Error>(NotFound(consumer));

        await gate.SetManualAsync(paused);
        MessagingTelemetry.Operations.Add(
            1,
            new KeyValuePair<string, object?>("darkpeak.functional.messaging.operation", paused ? "pause" : "resume"));
        return Result.Success<Unit, Error>(Unit.Value);
    }

    private static NotFoundError NotFound(string consumer) => new()
    {
        Message = $"No consumer named {consumer}.",
        ResourceType = "consumer",
        ResourceId = consumer,
    };
}
