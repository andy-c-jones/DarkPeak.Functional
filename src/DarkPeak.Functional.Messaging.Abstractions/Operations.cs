namespace DarkPeak.Functional.Messaging;

/// <summary>A consumer's state, with who and what is holding it back.</summary>
/// <param name="Queue">The queue, topic or subscription the consumer reads. Operations on its dead letters use it.</param>
/// <param name="State">The transport's state for the consumer.</param>
/// <param name="Since">When it entered that state.</param>
/// <param name="PausedManually">Whether an operator paused it (or stop-the-line did).</param>
/// <param name="PausedByCircuitUntil">Until when an open circuit pauses it, if one does.</param>
/// <param name="LastError">The last error the transport reported, if any.</param>
public sealed record ConsumerStatus(
    string Queue, ConsumerState State, DateTimeOffset Since, bool PausedManually, DateTimeOffset? PausedByCircuitUntil, Error? LastError = null)
{
    /// <summary>Gets a value indicating whether the consumer is paused, for whatever reason.</summary>
    public bool IsPaused => State == ConsumerState.Paused;
}

/// <summary>Pauses, resumes and inspects the consumers by name. The health check and the operations endpoints sit on top of it.</summary>
public interface IConsumerControl
{
    /// <summary>Gets the names of the registered consumers.</summary>
    IReadOnlyCollection<string> Consumers { get; }

    /// <summary>Pauses a consumer on an operator's behalf: it stops taking messages until resumed. Deliveries in flight finish.</summary>
    /// <param name="consumer">The consumer's name.</param>
    /// <param name="cancellationToken">Cancels the call, and reaches the transport; a cancelled call throws <see cref="OperationCanceledException"/>.</param>
    /// <returns>
    /// Success, a <see cref="NotFoundError"/> for an unknown name, or the failure of the transport when it could not pause. A failed or
    /// cancelled call leaves the consumer as it was and can be repeated.
    /// </returns>
    Task<Result<Unit, Error>> PauseAsync(string consumer, CancellationToken cancellationToken = default);

    /// <summary>Lifts an operator's pause. A pause caused by an open circuit lifts by itself.</summary>
    /// <param name="consumer">The consumer's name.</param>
    /// <param name="cancellationToken">Cancels the call, and reaches the transport; a cancelled call throws <see cref="OperationCanceledException"/>.</param>
    /// <returns>
    /// Success, a <see cref="NotFoundError"/> for an unknown name, or the failure of the transport when it could not resume. A failed or
    /// cancelled call leaves the consumer as it was and can be repeated.
    /// </returns>
    Task<Result<Unit, Error>> ResumeAsync(string consumer, CancellationToken cancellationToken = default);

    /// <summary>Reads a consumer's state.</summary>
    /// <param name="consumer">The consumer's name.</param>
    /// <returns>The status, or a <see cref="NotFoundError"/> for an unknown name.</returns>
    Result<ConsumerStatus, Error> Status(string consumer);
}

/// <summary>What <see cref="IDeadLetterReplayer"/> should replay and how fast.</summary>
public sealed record ReplayOptions
{
    /// <summary>Gets a predicate that selects the dead letters to replay; the rest are put back untouched. All of them by default.</summary>
    public Func<DeadLetteredMessage, bool>? Filter { get; init; }

    /// <summary>Gets where to send the replayed messages; by default the queue they were dead-lettered from.</summary>
    public string? Destination { get; init; }

    /// <summary>Gets the most dead letters to examine in one run, 100 by default.</summary>
    public int MaxMessages { get; init; } = 100;

    /// <summary>Gets a value indicating whether to only count what would be replayed, without moving anything.</summary>
    public bool DryRun { get; init; }

    /// <summary>Gets a pause between two replayed messages, to avoid flooding the consumer that failed.</summary>
    public TimeSpan Throttle { get; init; } = TimeSpan.Zero;
}

/// <summary>What a replay did.</summary>
/// <param name="Examined">How many dead letters were looked at.</param>
/// <param name="Replayed">How many were published again and removed.</param>
/// <param name="Skipped">How many the filter rejected.</param>
/// <param name="Failed">How many could not be published and were put back.</param>
/// <param name="Duplicated">How many were published again but could not be removed, so they exist twice until the next replay.</param>
public sealed record ReplayReport(int Examined, int Replayed, int Skipped, int Failed, int Duplicated);

/// <summary>Moves dead letters back to a queue. It publishes first and removes second, so a crash duplicates a message and never loses one.</summary>
public interface IDeadLetterReplayer
{
    /// <summary>Replays the dead letters of a queue.</summary>
    /// <param name="queue">The source queue.</param>
    /// <param name="options">What to replay.</param>
    /// <param name="cancellationToken">Cancels the replay.</param>
    /// <returns>A report, or why the dead letters could not be read.</returns>
    Task<Result<ReplayReport, Error>> ReplayAsync(string queue, ReplayOptions options, CancellationToken cancellationToken = default);
}
