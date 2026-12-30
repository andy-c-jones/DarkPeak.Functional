using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// Source-generated log messages for <see cref="ResultTelemetryBehavior{TMessage, TResponse}"/>. The event IDs start at
/// 101 so they never collide with the ones in <c>DarkPeak.Functional.Logging</c>.
/// </summary>
internal static partial class MediatorLogMessages
{
    [LoggerMessage(
        EventId = 101,
        EventName = "RequestStarted",
        Level = LogLevel.Debug,
        Message = "Handling {MessageType}")]
    internal static partial void RequestStarted(ILogger logger, string messageType);

    [LoggerMessage(
        EventId = 102,
        EventName = "RequestSucceeded",
        Level = LogLevel.Debug,
        Message = "Handled {MessageType} in {ElapsedMs} ms")]
    internal static partial void RequestSucceeded(ILogger logger, string messageType, double elapsedMs);

    [LoggerMessage(
        EventId = 103,
        EventName = "RequestFailed",
        Level = LogLevel.Warning,
        Message = "{MessageType} failed after {ElapsedMs} ms with {ErrorType}: {ErrorMessage}")]
    internal static partial void RequestFailed(
        ILogger logger, string messageType, double elapsedMs, string errorType, string errorMessage);

    [LoggerMessage(
        EventId = 104,
        EventName = "RequestThrew",
        Level = LogLevel.Error,
        Message = "{MessageType} threw {ExceptionType} after {ElapsedMs} ms")]
    internal static partial void RequestThrew(
        ILogger logger, Exception exception, string messageType, string exceptionType, double elapsedMs);

    [LoggerMessage(
        EventId = 105,
        EventName = "RequestCancelled",
        Level = LogLevel.Debug,
        Message = "{MessageType} was cancelled after {ElapsedMs} ms")]
    internal static partial void RequestCancelled(ILogger logger, string messageType, double elapsedMs);
}
