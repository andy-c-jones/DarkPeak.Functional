using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging;

/// <summary>
/// Logging helpers for <see cref="Validation{T, TError}"/> and <c>Task&lt;Validation&lt;T, TError&gt;&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// The helpers log only when the validation is <see cref="Invalid{T, TError}"/> and the log level is enabled,
/// then return the original validation unchanged.
/// </para>
/// <para>
/// The <c>message</c> is a message template with one argument per placeholder, exactly as with
/// <see cref="LoggerExtensions.LogWarning(ILogger, string?, object?[])"/>. The accumulated errors are appended to
/// the message and exposed as the structured properties <c>ErrorCount</c> and <c>Errors</c> (the error messages).
/// </para>
/// </remarks>
public static class ValidationLoggingExtensions
{
    /// <summary>
    /// Logs the accumulated errors at <see cref="LogLevel.Warning"/> when the validation is invalid.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="validation">The validation to inspect.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="message">The message template, for example <c>"Order {OrderId} is invalid"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original validation, unchanged.</returns>
    public static Validation<T, TError> LogOnInvalid<T, TError>(
        this Validation<T, TError> validation, ILogger logger, string message, params object?[] args)
        where TError : Error =>
        validation.LogOnInvalid(logger, LogLevel.Warning, message, args);

    /// <summary>
    /// Logs the accumulated errors at the specified level when the validation is invalid.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="validation">The validation to inspect.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="logLevel">The level to log at.</param>
    /// <param name="message">The message template, for example <c>"Order {OrderId} is invalid"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original validation, unchanged.</returns>
    public static Validation<T, TError> LogOnInvalid<T, TError>(
        this Validation<T, TError> validation, ILogger logger, LogLevel logLevel, string message, params object?[] args)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(validation);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(message);

        if (validation is Invalid<T, TError>(var errors) && logger.IsEnabled(logLevel))
            LogMessages.Invalid(logger, logLevel, message, args ?? [], errors);

        return validation;
    }

    /// <summary>
    /// Awaits the validation and logs the accumulated errors at <see cref="LogLevel.Warning"/> when it is invalid.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a validation.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="message">The message template, for example <c>"Order {OrderId} is invalid"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original validation, unchanged.</returns>
    public static Task<Validation<T, TError>> LogOnInvalid<T, TError>(
        this Task<Validation<T, TError>> task, ILogger logger, string message, params object?[] args)
        where TError : Error =>
        task.LogOnInvalid(logger, LogLevel.Warning, message, args);

    /// <summary>
    /// Awaits the validation and logs the accumulated errors at the specified level when it is invalid.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a validation.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="logLevel">The level to log at.</param>
    /// <param name="message">The message template, for example <c>"Order {OrderId} is invalid"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original validation, unchanged.</returns>
    public static Task<Validation<T, TError>> LogOnInvalid<T, TError>(
        this Task<Validation<T, TError>> task, ILogger logger, LogLevel logLevel, string message, params object?[] args)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(message);

        return LogAfterAwait(task, logger, logLevel, message, args);

        static async Task<Validation<T, TError>> LogAfterAwait(
            Task<Validation<T, TError>> task, ILogger logger, LogLevel logLevel, string message, object?[] args) =>
            (await task).LogOnInvalid(logger, logLevel, message, args);
    }
}
