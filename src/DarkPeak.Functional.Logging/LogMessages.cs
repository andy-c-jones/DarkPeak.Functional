using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging;

/// <summary>
/// Source-generated log messages for the resilience policy hooks, and the shared writers for the
/// Result, Option and Validation helpers.
/// </summary>
internal static partial class LogMessages
{
    [LoggerMessage(
        EventId = 1,
        EventName = "RetryAttemptFailed",
        Level = LogLevel.Warning,
        Message = "Attempt {Attempt} failed with {ErrorType}: {ErrorMessage}. Retrying in {DelayMs} ms")]
    internal static partial void RetryAttemptFailed(
        ILogger logger, int attempt, double delayMs, string errorType, string errorMessage);

    [LoggerMessage(
        EventId = 2,
        EventName = "CircuitBreakerStateChanged",
        Message = "Circuit breaker state changed from {PreviousState} to {NewState}")]
    internal static partial void CircuitBreakerStateChanged(
        ILogger logger, LogLevel level, CircuitBreakerState previousState, CircuitBreakerState newState);

    [LoggerMessage(
        EventId = 3,
        EventName = "BulkheadRejected",
        Level = LogLevel.Warning,
        Message = "Bulkhead rejected a request (max concurrency {MaxConcurrency}, max queue size {MaxQueueSize})")]
    internal static partial void BulkheadRejected(
        ILogger logger, int? maxConcurrency, int? maxQueueSize);

    [LoggerMessage(
        EventId = 4,
        EventName = "PipelineStepStarted",
        Level = LogLevel.Debug,
        Message = "Pipeline {PipelineName} step {StepName} (#{StepIndex}) started")]
    internal static partial void PipelineStepStarted(
        ILogger logger, string pipelineName, string stepName, int stepIndex);

    [LoggerMessage(
        EventId = 5,
        EventName = "PipelineStepSucceeded",
        Level = LogLevel.Debug,
        Message = "Pipeline {PipelineName} step {StepName} (#{StepIndex}) succeeded in {ElapsedMs} ms")]
    internal static partial void PipelineStepSucceeded(
        ILogger logger, string pipelineName, string stepName, int stepIndex, double elapsedMs);

    [LoggerMessage(
        EventId = 6,
        EventName = "PipelineStepFailed",
        Level = LogLevel.Warning,
        Message = "Pipeline {PipelineName} step {StepName} (#{StepIndex}) failed after {ElapsedMs} ms with {ErrorType}: {ErrorMessage}")]
    internal static partial void PipelineStepFailed(
        ILogger logger, string pipelineName, string stepName, int stepIndex, double elapsedMs,
        string errorType, string errorMessage);

    [LoggerMessage(
        EventId = 7,
        EventName = "CacheHit",
        Level = LogLevel.Debug,
        Message = "Cache {CacheName} hit in the {CacheLayer} layer")]
    internal static partial void CacheHit(ILogger logger, string cacheName, string cacheLayer);

    [LoggerMessage(
        EventId = 8,
        EventName = "CacheMiss",
        Level = LogLevel.Debug,
        Message = "Cache {CacheName} miss")]
    internal static partial void CacheMiss(ILogger logger, string cacheName);

    [LoggerMessage(
        EventId = 9,
        EventName = "CacheEntryDropped",
        Level = LogLevel.Information,
        Message = "Cache {CacheName} dropped an entry ({CacheEvictionReason})")]
    internal static partial void CacheEntryDropped(ILogger logger, string cacheName, string cacheEvictionReason);

    [LoggerMessage(
        EventId = 10,
        EventName = "RateLimitRejected",
        Level = LogLevel.Warning,
        Message = "Rate limit rejected a request ({ErrorCode}, retry after {RetryAfterMs} ms)")]
    internal static partial void RateLimitRejected(ILogger logger, string? errorCode, double? retryAfterMs);

    internal static string ErrorType(Error error) => error.GetType().Name;

    // The user's own message template is logged as written, with the error appended as structured
    // properties so providers that capture named properties (OpenTelemetry, Serilog, JSON console)
    // receive them without the caller repeating the error at every call site.
    internal static void Failure(ILogger logger, LogLevel level, string message, object?[] args, Error error)
    {
        var hasCode = error.Code is not null;
        var template = hasCode
            ? message + " ({ErrorType}: {ErrorMessage}, code {ErrorCode})"
            : message + " ({ErrorType}: {ErrorMessage})";

        var combined = new object?[args.Length + (hasCode ? 3 : 2)];
        args.CopyTo(combined, 0);
        combined[args.Length] = ErrorType(error);
        combined[args.Length + 1] = error.Message;
        if (hasCode)
            combined[args.Length + 2] = error.Code;

        logger.Log(level, template, combined);
    }

    internal static void Invalid<TError>(
        ILogger logger, LogLevel level, string message, object?[] args, IReadOnlyList<TError> errors)
        where TError : Error
    {
        var messages = new string[errors.Count];
        for (var i = 0; i < messages.Length; i++)
            messages[i] = errors[i].Message;

        var combined = new object?[args.Length + 2];
        args.CopyTo(combined, 0);
        combined[args.Length] = messages.Length;
        combined[args.Length + 1] = messages;

        logger.Log(level, message + " ({ErrorCount} validation errors: {Errors})", combined);
    }
}
