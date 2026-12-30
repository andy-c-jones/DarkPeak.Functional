using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging;

/// <summary>
/// Logging helpers for <see cref="Result{T, TError}"/> and <c>Task&lt;Result&lt;T, TError&gt;&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// The helpers log only when the result is a <see cref="Failure{T, TError}"/> and the log level is enabled,
/// then return the original result unchanged so they can be dropped into any railway chain.
/// </para>
/// <para>
/// The <c>message</c> is a message template with one argument per placeholder, exactly as with
/// <see cref="LoggerExtensions.LogWarning(ILogger, string?, object?[])"/>. The failure is appended to the
/// message and exposed as the structured properties <c>ErrorType</c> (the <see cref="Error"/> subtype name),
/// <c>ErrorMessage</c> and, when the error has a <see cref="Error.Code"/>, <c>ErrorCode</c>.
/// </para>
/// </remarks>
public static class ResultLoggingExtensions
{
    /// <summary>
    /// Logs the error at <see cref="LogLevel.Warning"/> when the result is a failure.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="result">The result to inspect.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="message">The message template, for example <c>"Failed to fetch user {UserId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original result, unchanged.</returns>
    public static Result<T, TError> LogOnFailure<T, TError>(
        this Result<T, TError> result, ILogger logger, string message, params object?[] args)
        where TError : Error =>
        result.LogOnFailure(logger, LogLevel.Warning, message, args);

    /// <summary>
    /// Logs the error at the specified level when the result is a failure.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="result">The result to inspect.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="logLevel">The level to log at.</param>
    /// <param name="message">The message template, for example <c>"Payment failed for order {OrderId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original result, unchanged.</returns>
    public static Result<T, TError> LogOnFailure<T, TError>(
        this Result<T, TError> result, ILogger logger, LogLevel logLevel, string message, params object?[] args)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(message);

        if (result is Failure<T, TError>(var error) && logger.IsEnabled(logLevel))
            LogMessages.Failure(logger, logLevel, message, args ?? [], error);

        return result;
    }

    /// <summary>
    /// Awaits the result and logs the error at <see cref="LogLevel.Warning"/> when it is a failure.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="message">The message template, for example <c>"Failed to fetch user {UserId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original result, unchanged.</returns>
    public static Task<Result<T, TError>> LogOnFailure<T, TError>(
        this Task<Result<T, TError>> task, ILogger logger, string message, params object?[] args)
        where TError : Error =>
        task.LogOnFailure(logger, LogLevel.Warning, message, args);

    /// <summary>
    /// Awaits the result and logs the error at the specified level when it is a failure.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="logLevel">The level to log at.</param>
    /// <param name="message">The message template, for example <c>"Payment failed for order {OrderId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original result, unchanged.</returns>
    public static Task<Result<T, TError>> LogOnFailure<T, TError>(
        this Task<Result<T, TError>> task, ILogger logger, LogLevel logLevel, string message, params object?[] args)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(message);

        return LogAfterAwait(task, logger, logLevel, message, args);

        static async Task<Result<T, TError>> LogAfterAwait(
            Task<Result<T, TError>> task, ILogger logger, LogLevel logLevel, string message, object?[] args) =>
            (await task).LogOnFailure(logger, logLevel, message, args);
    }
}
