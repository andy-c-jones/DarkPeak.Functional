using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging;

/// <summary>
/// Logging helpers for <see cref="Option{T}"/> and <c>Task&lt;Option&lt;T&gt;&gt;</c>.
/// </summary>
/// <remarks>
/// The helpers log only when the option is <see cref="None{T}"/> and the log level is enabled,
/// then return the original option unchanged. The <c>message</c> is a message template with one
/// argument per placeholder, exactly as with <see cref="LoggerExtensions.LogInformation(ILogger, string?, object?[])"/>.
/// </remarks>
public static class OptionLoggingExtensions
{
    /// <summary>
    /// Logs the message at <see cref="LogLevel.Information"/> when the option is empty.
    /// An absent value is often an expected outcome, so the default level is lower than for failures.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="option">The option to inspect.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="message">The message template, for example <c>"No user found for {UserId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original option, unchanged.</returns>
    public static Option<T> LogOnNone<T>(
        this Option<T> option, ILogger logger, string message, params object?[] args) =>
        option.LogOnNone(logger, LogLevel.Information, message, args);

    /// <summary>
    /// Logs the message at the specified level when the option is empty.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="option">The option to inspect.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="logLevel">The level to log at.</param>
    /// <param name="message">The message template, for example <c>"No user found for {UserId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original option, unchanged.</returns>
    public static Option<T> LogOnNone<T>(
        this Option<T> option, ILogger logger, LogLevel logLevel, string message, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(option);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(message);

        if (option is None<T> && logger.IsEnabled(logLevel))
            logger.Log(logLevel, message, args ?? []);

        return option;
    }

    /// <summary>
    /// Awaits the option and logs the message at <see cref="LogLevel.Information"/> when it is empty.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="task">The task producing an option.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="message">The message template, for example <c>"No user found for {UserId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original option, unchanged.</returns>
    public static Task<Option<T>> LogOnNone<T>(
        this Task<Option<T>> task, ILogger logger, string message, params object?[] args) =>
        task.LogOnNone(logger, LogLevel.Information, message, args);

    /// <summary>
    /// Awaits the option and logs the message at the specified level when it is empty.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="task">The task producing an option.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="logLevel">The level to log at.</param>
    /// <param name="message">The message template, for example <c>"No user found for {UserId}"</c>.</param>
    /// <param name="args">One argument per placeholder in <paramref name="message"/>.</param>
    /// <returns>The original option, unchanged.</returns>
    public static Task<Option<T>> LogOnNone<T>(
        this Task<Option<T>> task, ILogger logger, LogLevel logLevel, string message, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(message);

        return LogAfterAwait(task, logger, logLevel, message, args);

        static async Task<Option<T>> LogAfterAwait(
            Task<Option<T>> task, ILogger logger, LogLevel logLevel, string message, object?[] args) =>
            (await task).LogOnNone(logger, logLevel, message, args);
    }
}
