using Microsoft.Extensions.Logging.Abstractions;

namespace DarkPeak.Functional.Messaging.Tests;

/// <summary>A clock that only moves when the test says so, and fires the timers that fall due.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public int ActiveTimers
    {
        get
        {
            lock (_timers)
                return _timers.Count;
        }
    }

    /// <summary>When the earliest armed timer falls due, or null when none is armed.</summary>
    public DateTimeOffset? NextDue
    {
        get
        {
            lock (_timers)
                return _timers.Count == 0 ? null : _timers.Min(timer => timer.Due);
        }
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state, _now + dueTime);
        lock (_timers)
            _timers.Add(timer);

        return timer;
    }

    public void Advance(TimeSpan by)
    {
        _now += by;
        ManualTimer[] due;
        lock (_timers)
        {
            due = [.. _timers.Where(timer => timer.Due <= _now)];
            foreach (var timer in due)
                _timers.Remove(timer);
        }

        foreach (var timer in due)
            timer.Fire();
    }

    private void Remove(ManualTimer timer)
    {
        lock (_timers)
            _timers.Remove(timer);
    }

    private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
    {
        public DateTimeOffset Due { get; } = due;

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A consumer handle whose pause and resume the test can make fail or hang.</summary>
internal sealed class FakeHandle : IConsumerHandle
{
    private readonly Lock _lock = new();
    private readonly List<string> _calls = [];
    private int _failures;

    public bool Hang { get; set; }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_lock)
                return [.. _calls];
        }
    }

    public ConsumerHandleStatus Status => new(ConsumerState.Running, DateTimeOffset.UnixEpoch);

    public void FailNext(int count)
    {
        lock (_lock)
            _failures = count;
    }

    public Task PauseAsync(CancellationToken cancellationToken) => CallAsync("pause", cancellationToken);

    public Task ResumeAsync(CancellationToken cancellationToken) => CallAsync("resume", cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task CallAsync(string call, CancellationToken cancellationToken)
    {
        lock (_lock)
            _calls.Add(call);

        if (Hang)
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);

        lock (_lock)
        {
            if (_failures > 0)
            {
                _failures--;
                throw new InvalidOperationException("the broker refused");
            }
        }
    }
}

// A failure of the transport while pausing or resuming must reach the caller, leave the gate able to try again and never be remembered as done.
public sealed class ConsumerGateShould
{
    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(5, timeout.Token);
    }

    private static (ConsumerRegistry Registry, ConsumerGate Gate, FakeHandle Handle, ManualTime Time) Setup()
    {
        var time = new ManualTime();
        var registry = new ConsumerRegistry(time, new MessagingLoggers([NullLoggerFactory.Instance]));
        var gate = registry.Register("c", "q");
        var handle = new FakeHandle();
        gate.Attach(handle);
        return (registry, gate, handle, time);
    }

    [Test]
    public async Task Report_a_pause_that_the_transport_refused_and_leave_the_consumer_unpaused()
    {
        var (registry, gate, handle, _) = Setup();
        handle.FailNext(1);

        var refused = await registry.PauseAsync("c");

        await Assert.That(refused).IsTypeOf<Failure<Unit, Error>>();
        var error = ((Failure<Unit, Error>)refused).Error;
        await Assert.That(error.Code).IsEqualTo("CONSUMER_CONTROL_FAILED");
        await Assert.That(error.Message).DoesNotContain("refused");
        await Assert.That(gate.Status().PausedManually).IsFalse();
    }

    [Test]
    public async Task Send_the_pause_again_after_a_refusal_instead_of_assuming_it_was_done()
    {
        var (registry, gate, handle, _) = Setup();
        handle.FailNext(1);
        await registry.PauseAsync("c");

        var again = await registry.PauseAsync("c");

        await Assert.That(again.IsSuccess).IsTrue();
        await Assert.That(handle.Calls).IsEquivalentTo(["pause", "pause"]);
        await Assert.That(gate.Status().PausedManually).IsTrue();
    }

    [Test]
    public async Task Keep_the_pause_when_a_resume_is_refused_and_resume_on_the_next_try()
    {
        var (registry, gate, handle, _) = Setup();
        await registry.PauseAsync("c");
        handle.FailNext(1);

        var refused = await registry.ResumeAsync("c");
        var stillPaused = gate.Status().PausedManually;
        var again = await registry.ResumeAsync("c");

        await Assert.That(refused.IsFailure).IsTrue();
        await Assert.That(stillPaused).IsTrue();
        await Assert.That(again.IsSuccess).IsTrue();
        await Assert.That(handle.Calls).IsEquivalentTo(["pause", "resume", "resume"]);
        await Assert.That(gate.Status().PausedManually).IsFalse();
    }

    [Test]
    public async Task Pass_the_callers_cancellation_to_the_transport_and_throw_without_recording_a_pause()
    {
        var (registry, gate, handle, _) = Setup();
        handle.Hang = true;
        using var cancel = new CancellationTokenSource();

        var pausing = registry.PauseAsync("c", cancel.Token);
        await EventuallyAsync(() => handle.Calls.Count == 1);
        await cancel.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pausing);
        await Assert.That(gate.Status().PausedManually).IsFalse();
        handle.Hang = false;
        var again = await registry.PauseAsync("c");

        await Assert.That(again.IsSuccess).IsTrue();
        await Assert.That(handle.Calls).IsEquivalentTo(["pause", "pause"]);
    }

    [Test]
    public async Task Resume_after_the_circuit_by_itself_and_try_again_when_the_resume_is_refused()
    {
        var (_, gate, handle, time) = Setup();
        var circuitEnds = time.GetUtcNow() + TimeSpan.FromSeconds(30);

        gate.PauseForCircuit(TimeSpan.FromSeconds(30));
        await EventuallyAsync(() => handle.Calls.Contains("pause"));
        // The timer is armed once the pause was applied, a moment after the handle recorded it: advance only when it is armed for the end of the circuit.
        await EventuallyAsync(() => time.NextDue == circuitEnds);
        handle.FailNext(1);
        time.Advance(TimeSpan.FromSeconds(30));
        await EventuallyAsync(() => handle.Calls.Count(call => call == "resume") == 1);

        // The resume failed: the gate has not forgotten that it still wants to resume.
        await Assert.That(time.ActiveTimers).IsEqualTo(1);
        time.Advance(ConsumerGate.RetryAfterFailure);
        await EventuallyAsync(() => handle.Calls.Count(call => call == "resume") == 2);

        await Assert.That(handle.Calls).IsEquivalentTo(["pause", "resume", "resume"]);
        await Assert.That(time.ActiveTimers).IsEqualTo(0);
        await Assert.That(gate.Status().PausedByCircuitUntil).IsNull();
    }

    [Test]
    public async Task Keep_deliveries_waiting_when_a_resume_is_refused_and_release_them_once_it_succeeds()
    {
        var (registry, gate, handle, _) = Setup();
        await registry.PauseAsync("c");
        var waiting = gate.WaitUntilOpenAsync(CancellationToken.None);
        handle.FailNext(1);

        var refused = await registry.ResumeAsync("c");

        await Assert.That(refused.IsFailure).IsTrue();
        await Assert.That(waiting.IsCompleted).IsFalse();
        var resumed = await registry.ResumeAsync("c");
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(resumed.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Keep_deliveries_waiting_while_a_resume_is_in_progress_and_after_it_was_cancelled()
    {
        var (registry, gate, handle, _) = Setup();
        await registry.PauseAsync("c");
        var waiting = gate.WaitUntilOpenAsync(CancellationToken.None);
        handle.Hang = true;
        using var cancel = new CancellationTokenSource();

        var resuming = registry.ResumeAsync("c", cancel.Token);
        await EventuallyAsync(() => handle.Calls.Count(call => call == "resume") == 1);
        var whileResuming = waiting.IsCompleted;
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await resuming);

        await Assert.That(whileResuming).IsFalse();
        await Assert.That(waiting.IsCompleted).IsFalse();
        handle.Hang = false;
        await registry.ResumeAsync("c");
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Leave_no_timer_and_no_call_on_the_handle_once_the_consumer_is_stopping()
    {
        var (registry, gate, handle, time) = Setup();
        var circuitEnds = time.GetUtcNow() + TimeSpan.FromSeconds(30);
        gate.PauseForCircuit(TimeSpan.FromSeconds(30));
        await EventuallyAsync(() => handle.Calls.Contains("pause"));
        await EventuallyAsync(() => time.NextDue == circuitEnds);
        handle.FailNext(1);
        time.Advance(TimeSpan.FromSeconds(30));
        await EventuallyAsync(() => handle.Calls.Count(call => call == "resume") == 1);
        await Assert.That(time.ActiveTimers).IsEqualTo(1);

        gate.Detach();
        time.Advance(TimeSpan.FromMinutes(5));
        var late = await registry.PauseAsync("c");

        await Assert.That(time.ActiveTimers).IsEqualTo(0);
        await Assert.That(late is Failure<Unit, Error>(var error) && error.Code == "CONSUMER_STOPPED").IsTrue();
        await Assert.That(handle.Calls).IsEquivalentTo(["pause", "resume"]);
    }

    [Test]
    public async Task Try_the_pause_for_a_circuit_again_when_the_transport_refuses_it()
    {
        var (_, gate, handle, time) = Setup();
        handle.FailNext(1);

        gate.PauseForCircuit(TimeSpan.FromMinutes(5));
        await EventuallyAsync(() => handle.Calls.Contains("pause"));
        await EventuallyAsync(() => time.ActiveTimers == 1);
        time.Advance(ConsumerGate.RetryAfterFailure);
        await EventuallyAsync(() => handle.Calls.Count(call => call == "pause") == 2);

        await Assert.That(handle.Calls).IsEquivalentTo(["pause", "pause"]);
    }
}
