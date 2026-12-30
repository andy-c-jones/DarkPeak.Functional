using System.Diagnostics;
using System.Diagnostics.Metrics;
using DarkPeak.Functional.Extensions;
using Mediator;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// Pipeline behavior that traces, measures and logs every message whose response is a
/// <see cref="Result{T, TError}"/>.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="TResponse">The response type, which must be a <see cref="Result{T, TError}"/> with an <see cref="Error"/> error.</typeparam>
/// <remarks>
/// <para>
/// Each message gets a <c>mediator.request</c> span tagged with <c>darkpeak.functional.mediator.message.type</c>
/// and an entry in the <c>darkpeak.functional.mediator.request.duration</c> histogram. A failed result sets the
/// span status to <c>Error</c> and the <c>error.type</c> attribute to the <see cref="Error"/> subtype name, the same
/// way the policies and pipelines do. Failures are logged at <see cref="LogLevel.Warning"/> and the start and
/// success of a request at <see cref="LogLevel.Debug"/>. Subscribe with <c>AddSource</c> and <c>AddMeter</c> using the
/// names in <see cref="FunctionalTelemetry"/>.
/// </para>
/// <para>
/// Register it with <see cref="ServiceCollectionExtensions.AddDarkPeakMediatorTelemetry"/> before
/// <see cref="ServiceCollectionExtensions.AddDarkPeakMediatorBehaviors"/>, so it is the outermost behavior and
/// also measures the others. What it sees for an exception depends on where <see cref="ResultExceptionHandler{TMessage, TResponse}"/>
/// sits relative to it. When the exception handler is registered inside it, the handler has already turned the
/// exception into a failed result, so the span carries <c>error.type</c> = <c>InternalError</c> and the log carries
/// the exception message; the original stack trace is no longer available. When no exception handler sits inside it,
/// the exception itself reaches this behavior, which records <c>error.type</c> = the exception type name, logs it
/// at <see cref="LogLevel.Error"/> with the exception attached, and rethrows it unchanged.
/// </para>
/// <para>
/// A cancelled request (an <see cref="OperationCanceledException"/> while the token is cancelled) is not an error:
/// the span status stays unset and both the span and the duration histogram carry
/// <c>error.type</c> = <c>OperationCanceledException</c>. The behavior logs the cancellation at
/// <see cref="LogLevel.Debug"/> and rethrows the exception. This holds on either side of
/// <see cref="ResultExceptionHandler{TMessage, TResponse}"/>, which does not convert the caller's cancellation.
/// </para>
/// <para>
/// The logger comes from an optional <see cref="ILoggerFactory"/>, so the behavior works without
/// <c>AddLogging()</c>. When nothing listens to the span or the histogram and no logger is enabled at warning level,
/// the message goes straight to the next behavior.
/// </para>
/// </remarks>
public sealed class ResultTelemetryBehavior<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse>
    where TMessage : notnull, IMessage
    where TResponse : IFailable<TResponse, Error>
{
    private const string CancelledErrorType = nameof(OperationCanceledException);

    private static readonly string MessageName = typeof(TMessage).Name;

    private readonly ILogger? _logger;

    /// <summary>
    /// Creates the behavior.
    /// </summary>
    /// <param name="loggerFactory">Optional factory used to create the logger. No logging happens without it.</param>
    public ResultTelemetryBehavior(ILoggerFactory? loggerFactory = null) =>
        _logger = loggerFactory?.CreateLogger(MediatorTelemetry.LoggerCategory);

    /// <summary>
    /// Runs the next step in the pipeline inside a <c>mediator.request</c> span and records its duration and outcome.
    /// </summary>
    /// <param name="message">The message being handled.</param>
    /// <param name="next">The next step in the pipeline.</param>
    /// <param name="cancellationToken">The cancellation token for the operation.</param>
    /// <returns>The result of <paramref name="next"/>, unchanged.</returns>
    public ValueTask<TResponse> Handle(
        TMessage message,
        MessageHandlerDelegate<TMessage, TResponse> next,
        CancellationToken cancellationToken) =>
        IsIdle()
            ? next(message, cancellationToken)
            : HandleObserved(message, next, cancellationToken);

    private bool IsIdle() =>
        !MediatorTelemetry.Source.HasListeners()
        && !MediatorTelemetry.RequestDuration.Enabled
        && (_logger is null || !_logger.IsEnabled(LogLevel.Warning));

    // The activity is started inside this async method so that Activity.Current is restored for the caller
    // when it completes; starting it in a non-async method would leave it set on the caller's context.
    private async ValueTask<TResponse> HandleObserved(
        TMessage message,
        MessageHandlerDelegate<TMessage, TResponse> next,
        CancellationToken cancellationToken)
    {
        using var activity = MediatorTelemetry.Source.StartActivity("mediator.request");
        activity?.SetTag(MediatorTelemetry.MessageTypeTag, MessageName);

        if (_logger is not null)
            MediatorLogMessages.RequestStarted(_logger, MessageName);

        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await next(message, cancellationToken);
            Complete(activity, result.TryGetError(out var failure) ? failure : null, Stopwatch.GetElapsedTime(started));
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            activity?.SetTag(MediatorTelemetry.ErrorTypeTag, CancelledErrorType);
            RecordDuration(elapsed, CancelledErrorType);
            if (_logger is not null)
                MediatorLogMessages.RequestCancelled(_logger, MessageName, elapsed.TotalMilliseconds);

            throw;
        }
        catch (Exception exception)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            var exceptionType = exception.GetType().Name;
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag(MediatorTelemetry.ErrorTypeTag, exceptionType);
            RecordDuration(elapsed, exceptionType);
            if (_logger is not null)
                MediatorLogMessages.RequestThrew(_logger, exception, MessageName, exceptionType, elapsed.TotalMilliseconds);

            throw;
        }
    }

    private void Complete(Activity? activity, Error? error, TimeSpan elapsed)
    {
        if (error is not null)
            activity.RecordError(error);

        RecordDuration(elapsed, error?.GetType().Name);

        if (_logger is null)
            return;

        if (error is null)
        {
            MediatorLogMessages.RequestSucceeded(_logger, MessageName, elapsed.TotalMilliseconds);
        }
        else
        {
            MediatorLogMessages.RequestFailed(
                _logger, MessageName, elapsed.TotalMilliseconds, error.GetType().Name, error.Message);
        }
    }

    private static void RecordDuration(TimeSpan elapsed, string? errorType)
    {
        if (!MediatorTelemetry.RequestDuration.Enabled)
            return;

        var tags = new TagList { { MediatorTelemetry.MessageTypeTag, MessageName } };
        if (errorType is not null)
            tags.Add(MediatorTelemetry.ErrorTypeTag, errorType);

        MediatorTelemetry.RequestDuration.Record(elapsed.TotalSeconds, tags);
    }
}
