using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

/// <summary>One log entry the transport wrote.</summary>
public sealed record LogEntry(string Category, LogLevel Level, EventId EventId, string Message, Exception? Exception);

/// <summary>An <see cref="ILoggerFactory"/> that keeps what is logged, for tests that look at the logging.</summary>
public sealed class RecordingLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    /// <summary>Gets a snapshot of the entries so far.</summary>
    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, _entries);

    /// <inheritdoc />
    public void AddProvider(ILoggerProvider provider)
    {
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class RecordingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new LogEntry(category, logLevel, eventId, formatter(state, exception), exception));
    }
}

/// <summary>A processor that holds every delivery until the test decides what to answer, by message id.</summary>
public sealed class Script
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<Disposition>> _answers = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _abandoned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _released;

    /// <summary>Initializes a new instance of the <see cref="Script"/> class.</summary>
    /// <param name="honourCancellation">Whether a held delivery ends when the token it was given is cancelled, as a good processor does.</param>
    public Script(bool honourCancellation = true) =>
        Recorder = new Recorder(async (delivery, _, token) =>
        {
            // Not disposed: when the delivery honours the cancellation, the code that follows it runs inside the cancelling call, and a
            // registration that is disposed by then never runs. The token's source drops it when the delivery is completed.
            token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), _abandoned);
            var slot = Slot(delivery.MessageId).Task;
            return honourCancellation ? await slot.WaitAsync(token) : await slot;
        });

    /// <summary>Gets the recorder behind the processor.</summary>
    public Recorder Recorder { get; }

    /// <summary>Gets the processor to hand to the transport.</summary>
    public DeliveryProcessor Processor => Recorder.Processor;

    /// <summary>Gets a task that completes when the transport tells a held delivery to abandon it.</summary>
    public Task Abandoned => _abandoned.Task;

    /// <summary>Answers the delivery of a message, now or when it arrives.</summary>
    /// <param name="id">The message id.</param>
    /// <param name="disposition">The disposition; acknowledges by default.</param>
    public void Answer(string id, Disposition? disposition = null) => Slot(id).TrySetResult(disposition ?? new Acknowledge());

    /// <summary>Answers every delivery seen so far, or the messages given, with an acknowledgement.</summary>
    /// <param name="ids">The message ids; none for the ones seen so far.</param>
    public void AnswerAll(params string[] ids)
    {
        foreach (var id in ids.Length == 0 ? Recorder.Ids : ids)
            Answer(id);
    }

    /// <summary>Acknowledges every delivery that is held now and every one that arrives later, so that a consumer can stop.</summary>
    public void Release()
    {
        lock (_gate)
        {
            _released = true;
            foreach (var slot in _answers.Values)
                slot.TrySetResult(new Acknowledge());
        }
    }

    private TaskCompletionSource<Disposition> Slot(string id)
    {
        lock (_gate)
        {
            if (_answers.TryGetValue(id, out var slot))
                return slot;

            slot = new TaskCompletionSource<Disposition>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_released)
                slot.TrySetResult(new Acknowledge());

            return _answers[id] = slot;
        }
    }
}

/// <summary>Waiting helpers for tests that watch asynchronous work.</summary>
public static class Poll
{
    /// <summary>The longest a test waits for something that must happen.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// <summary>Polls until a condition holds, and fails the test with <paramref name="because"/> when it does not within the patience.</summary>
    /// <param name="condition">The condition.</param>
    /// <param name="because">What the test was waiting for.</param>
    /// <returns>A task that completes when the condition holds.</returns>
    public static async Task UntilAsync(Func<bool> condition, string because)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
                throw new TimeoutException($"Gave up waiting for {because}.");

            await Task.Delay(5);
        }
    }

    /// <summary>Gives the work that is already running a moment to finish, for a test that asserts that something did not happen.</summary>
    /// <param name="milliseconds">How long to wait.</param>
    /// <returns>A task that completes after the wait.</returns>
    public static Task SettleAsync(int milliseconds = 150) => Task.Delay(milliseconds);

    /// <summary>Moves a fake clock forward by whole steps and lets what the clock released run in between.</summary>
    /// <param name="time">The fake clock.</param>
    /// <param name="total">How far to move.</param>
    /// <param name="step">The size of one step.</param>
    /// <returns>A task that completes when the clock has moved.</returns>
    public static async Task AdvanceAsync(this FakeTimeProvider time, TimeSpan total, TimeSpan step)
    {
        for (var moved = TimeSpan.Zero; moved < total; moved += step)
        {
            time.Advance(step);
            await Task.Delay(20);
        }
    }

    /// <summary>Moves a fake clock forward in small steps until a condition holds, for work that waits on a timer whose length a test does not compute.</summary>
    /// <param name="time">The fake clock.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="because">What the test was waiting for.</param>
    /// <param name="step">The size of one step, one second by default.</param>
    /// <returns>A task that completes when the condition holds.</returns>
    public static async Task AdvanceUntilAsync(this FakeTimeProvider time, Func<bool> condition, string because, TimeSpan? step = null)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
                throw new TimeoutException($"Gave up waiting for {because} while the clock moved to {time.GetUtcNow():O}.");

            time.Advance(step ?? TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }
    }
}
