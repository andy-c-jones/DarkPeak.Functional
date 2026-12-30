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

    /// <summary>Handles one delivery, retrying it in place when the endpoint is ordered.</summary>
    internal async Task<Disposition> ProcessAsync(
        Delivery delivery,
        CancellationToken abort,
        Func<MessageContext, Task<Result<Unit, Error>>> handle,
        Func<Delivery, Error, Task>? onDeadLetter = null)
    {
        if (!await WaitUntilOpenAsync(abort))
            return new Redeliver(null);

        while (true)
        {
            var disposition = await ProcessOnceAsync(delivery, abort, handle, onDeadLetter);
            if (!options.Ordered || disposition is not Redeliver(var delay) || abort.IsCancellationRequested)
                return disposition;

            // Ordered: retry in place, so that no later message of the key overtakes this one.
            if (!await WaitInPlaceAsync(delay, abort))
                return new Redeliver(null);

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

    /// <summary>Waits out a backoff, then for the gate; <c>false</c> when the consumer is stopping.</summary>
    internal async Task<bool> WaitInPlaceAsync(TimeSpan? delay, CancellationToken abort)
    {
        try
        {
            await Task.Delay(delay ?? TimeSpan.Zero, time, abort);
            await gate.WaitUntilOpenAsync(abort);
            return true;
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<Disposition> ProcessOnceAsync(
        Delivery delivery,
        CancellationToken abort,
        Func<MessageContext, Task<Result<Unit, Error>>> handle,
        Func<Delivery, Error, Task>? onDeadLetter)
    {
        using var activity = MessagingTelemetry.StartProcess(system, delivery);
        var started = Stopwatch.GetTimestamp();
        var context = ContextOf(delivery);
        Disposition disposition;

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

            disposition = await ConcludeAsync(context, result, activity, error => onDeadLetter is null ? Task.CompletedTask : onDeadLetter(delivery, error));
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            // Shutdown is not the message's fault: hand it back, never dead-letter it.
            disposition = new Redeliver(null);
        }

        MessagingTelemetry.RecordProcess(system, delivery.Source, disposition, Stopwatch.GetElapsedTime(started));
        activity?.SetTag(MessagingTelemetry.DispositionTag, MessagingTelemetry.NameOf(disposition));
        return disposition;
    }

    /// <summary>
    /// Turns a handler's result into a disposition and carries out everything that goes with it: the log line, the dead-letter metric,
    /// the pause for an open circuit and stop-the-line.
    /// </summary>
    internal async Task<Disposition> ConcludeAsync(
        MessageContext context, Result<Unit, Error> result, Activity? activity, Func<Error, Task>? onDeadLetter = null)
    {
        if (result is not Failure<Unit, Error>(var failure))
        {
            MessagingLogMessages.MessageAcknowledged(logger, context.MessageId, context.Source, context.DeliveryAttempt);
            return new Acknowledge();
        }

        var cause = failure.Cause();
        activity.RecordError(cause);
        if (options.PauseWhenCircuitOpen && cause is CircuitBreakerOpenError { RetryAfter: { } after })
            gate.PauseForCircuit(after);

        var disposition = Dispositions.Decide(failure, context, options);
        switch (disposition)
        {
            case Redeliver(var delay):
                MessagingLogMessages.MessageRedelivered(
                    logger, context.MessageId, context.Source, context.DeliveryAttempt, cause.GetType().Name, (delay ?? TimeSpan.Zero).TotalMilliseconds);
                break;

            case DeadLetter(var reason, var error):
                MessagingTelemetry.RecordDeadLetter(system, context.Source, reason);
                MessagingLogMessages.MessageDeadLettered(logger, context.MessageId, context.Source, context.DeliveryAttempt, reason, error.GetType().Name);
                if (onDeadLetter is not null)
                    await onDeadLetter(error);

                if (options.PauseOnDeadLetter)
                {
                    gate.StopTheLine();
                    MessagingLogMessages.LineStopped(logger, options.ConsumerName, context.MessageId);
                }

                break;
        }

        return disposition;
    }
}
