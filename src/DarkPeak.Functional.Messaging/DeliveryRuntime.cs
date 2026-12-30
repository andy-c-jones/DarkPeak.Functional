using System.Diagnostics;
using DarkPeak.Functional.Extensions;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Delivery in, <see cref="Disposition"/> out: the part of a consumer that is the same for one message, a batch and a request. Everything
/// except the handler call is pure or a log, a metric or a pause.
/// </summary>
internal sealed class DeliveryRuntime(ConsumerOptions options, string system, ConsumerGate gate, TimeProvider time, ILogger logger)
{
    internal ConsumerOptions Options => options;

    internal string System => system;

    internal ConsumerGate Gate => gate;

    internal TimeProvider Time => time;

    internal ILogger Logger => logger;

    internal static MessageContext ContextOf(Delivery delivery) => new()
    {
        MessageId = delivery.MessageId,
        Type = delivery.Type,
        CorrelationId = delivery.CorrelationId,
        Source = delivery.Source,
        DeliveryAttempt = delivery.DeliveryAttempt,
        EnqueuedAt = delivery.EnqueuedAt,
        OrderingKey = delivery.OrderingKey,
        Headers = delivery.Headers,
    };

    /// <summary>
    /// Handles one delivery. A retry that does not need the broker happens in place: on an ordered endpoint every redelivery (so that no later
    /// message of the key overtakes this one), and on any endpoint a failure that an outage caused (see <see cref="ConsumerOptions.IsOutage"/>),
    /// which is not an attempt: the delivery stays with this consumer, keeps its attempt number, and waits for the gate to open.
    /// </summary>
    internal async Task<Disposition> ProcessAsync(
        Delivery delivery,
        CancellationToken abort,
        Func<MessageContext, Task<Result<Unit, Error>>> handle,
        Func<Delivery, Error, Task<Result<Unit, Error>>>? onDeadLetter = null)
    {
        if (!await WaitUntilOpenAsync(abort))
            return new Redeliver(null);

        while (true)
        {
            var (disposition, held) = await ProcessOnceAsync(delivery, abort, handle, onDeadLetter);
            if (disposition is not Redeliver(var delay) || !(held || options.Ordered) || abort.IsCancellationRequested)
                return disposition;

            if (!await WaitInPlaceAsync(delay, abort, uncounted: held))
                return new Redeliver(null);

            if (!held)
                delivery = delivery with { DeliveryAttempt = delivery.DeliveryAttempt + 1 };
        }
    }

    /// <summary>Waits until the gate is open; <c>false</c> when the wait was abandoned because the consumer is stopping.</summary>
    internal async Task<bool> WaitUntilOpenAsync(CancellationToken abort)
    {
        try
        {
            await gate.WaitUntilOpenAsync(abort);
            return true;
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// How long a held delivery waits at the very least before the handler sees it again. An outage that gives no delay (a circuit with no
    /// <see cref="CircuitBreakerOpenError.RetryAfter"/> and no backoff) would otherwise retry with no await that really yields, so a handler that fails
    /// synchronously would spin a thread for as long as the outage lasts, with nothing counting the attempts to stop it.
    /// </summary>
    internal static readonly TimeSpan HeldRetryFloor = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Waits out a backoff, then for the gate; <c>false</c> when the consumer is stopping. A retry that no attempt counter bounds
    /// (<paramref name="uncounted"/>, an outage that is held) waits at least <see cref="HeldRetryFloor"/>.
    /// </summary>
    internal async Task<bool> WaitInPlaceAsync(TimeSpan? delay, CancellationToken abort, bool uncounted)
    {
        try
        {
            var wait = delay ?? TimeSpan.Zero;
            await Task.Delay(uncounted && wait < HeldRetryFloor ? HeldRetryFloor : wait, time, abort);
            await gate.WaitUntilOpenAsync(abort);
            return true;
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<(Disposition Disposition, bool Held)> ProcessOnceAsync(
        Delivery delivery,
        CancellationToken abort,
        Func<MessageContext, Task<Result<Unit, Error>>> handle,
        Func<Delivery, Error, Task<Result<Unit, Error>>>? onDeadLetter)
    {
        using var activity = MessagingTelemetry.StartProcess(system, delivery);
        var started = Stopwatch.GetTimestamp();
        var context = ContextOf(delivery);
        Conclusion conclusion;

        try
        {
            Result<Unit, Error> result;
            try
            {
                result = await handle(context);
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The routes guard the handler, so this is a bug in the runtime or in a custom route: still never lose the message.
                MessagingLogMessages.DispositionFailed(logger, exception, delivery.MessageId, delivery.Source);
                result = Result.Failure<Unit, Error>(new InternalError { Message = exception.Message, ExceptionType = exception.GetType().Name });
            }

            conclusion = await ConcludeAsync(
                context, result, activity, onDeadLetter is null ? null : error => onDeadLetter(delivery, error));
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            // Shutdown is not the message's fault: hand it back, never dead-letter it.
            conclusion = new Conclusion(new Redeliver(null), Held: false);
        }

        MessagingTelemetry.RecordProcess(system, delivery.Source, conclusion.Disposition, Stopwatch.GetElapsedTime(started));
        activity?.SetTag(MessagingTelemetry.DispositionTag, MessagingTelemetry.NameOf(conclusion.Disposition));
        return (conclusion.Disposition, conclusion.Held);
    }

    /// <summary>
    /// Turns a handler's result into a conclusion and carries out everything that goes with it: the log line, the dead-letter metric,
    /// the pause for an open circuit and stop-the-line. A conclusion is <see cref="Conclusion.Held"/> when the failure was an outage: the
    /// retry belongs to this consumer, which keeps the delivery and does not count the attempt.
    /// </summary>
    /// <param name="context">The delivery's context.</param>
    /// <param name="result">What the handler returned.</param>
    /// <param name="activity">The processing span, if any.</param>
    /// <param name="onDeadLetter">
    /// Tells whoever waits for the message that it is dead-lettered (a requester, for a request). It is observed, never trusted: a failed or
    /// cancelled notification is logged and the dead letter stands.
    /// </param>
    internal async Task<Conclusion> ConcludeAsync(
        MessageContext context, Result<Unit, Error> result, Activity? activity, Func<Error, Task<Result<Unit, Error>>>? onDeadLetter = null)
    {
        if (result is not Failure<Unit, Error>(var failure))
        {
            MessagingLogMessages.MessageAcknowledged(logger, context.MessageId, context.Source, context.DeliveryAttempt);
            return new Conclusion(new Acknowledge(), Held: false);
        }

        var cause = failure.Cause();
        activity.RecordError(cause);
        if (options.PauseWhenCircuitOpen && cause is CircuitBreakerOpenError { RetryAfter: { } after })
            gate.PauseForCircuit(after);

        var disposition = Dispositions.Decide(failure, context, options);
        var held = false;
        switch (disposition)
        {
            case Redeliver(var delay):
                held = options.IsOutage(cause);
                MessagingLogMessages.MessageRedelivered(
                    logger, context.MessageId, context.Source, context.DeliveryAttempt, cause.GetType().Name, (delay ?? TimeSpan.Zero).TotalMilliseconds);
                break;

            case DeadLetter(var reason, var error):
                MessagingTelemetry.RecordDeadLetter(system, context.Source, reason);
                MessagingLogMessages.MessageDeadLettered(logger, context.MessageId, context.Source, context.DeliveryAttempt, reason, error.GetType().Name);
                if (onDeadLetter is not null)
                    await NotifyAsync(context, error, onDeadLetter);

                if (options.PauseOnDeadLetter)
                {
                    gate.StopTheLine();
                    MessagingLogMessages.LineStopped(logger, options.ConsumerName, context.MessageId);
                }

                break;
        }

        return new Conclusion(disposition, held);
    }

    // A message that is dead-lettered stays dead-lettered whether or not the notification gets through.
    private async Task NotifyAsync(MessageContext context, Error error, Func<Error, Task<Result<Unit, Error>>> notify)
    {
        try
        {
            if (await notify(error) is Failure<Unit, Error>(var notFailed))
                MessagingLogMessages.DeadLetterNotificationFailed(logger, context.MessageId, context.Source, notFailed.GetType().Name);
        }
        catch (Exception exception)
        {
            MessagingLogMessages.DeadLetterNotificationFailed(logger, context.MessageId, context.Source, exception.GetType().Name);
        }
    }
}

/// <summary>What a delivery's failure or success leads to. <paramref name="Held"/> means the retry stays with this consumer.</summary>
internal readonly record struct Conclusion(Disposition Disposition, bool Held);
