using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// Extension methods for registering DarkPeak.Functional Mediator pipeline behaviors.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the DarkPeak.Functional Mediator pipeline behaviors in the recommended order:
    /// <list type="number">
    ///   <item><see cref="ResultExceptionHandler{TMessage, TResponse}"/> — outermost, catches unhandled exceptions (the caller's cancellation propagates)</item>
    ///   <item><see cref="ResultValidationBehavior{TMessage, TResponse}"/> — innermost, short-circuits invalid messages</item>
    /// </list>
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// Both behaviors are registered as open generics. The container closes them for every message that returns a
    /// <c>Result&lt;T, Error&gt;</c> (the validation behavior also needs the message to implement <see cref="IValidate"/>)
    /// and skips all other messages.
    /// </remarks>
    public static IServiceCollection AddDarkPeakMediatorBehaviors(this IServiceCollection services)
    {
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultExceptionHandler<,>));
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultValidationBehavior<,>));
        return services;
    }

    /// <summary>
    /// Registers <see cref="ResultTelemetryBehavior{TMessage, TResponse}"/>, which adds a span, a duration histogram
    /// and logging to every message that returns a <c>Result&lt;T, Error&gt;</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// Behaviors run in registration order, outermost first. Call this before <see cref="AddDarkPeakMediatorBehaviors"/>
    /// so the span also covers validation and exception handling; see <see cref="ResultTelemetryBehavior{TMessage, TResponse}"/>
    /// for what it records in each placement. Like the other behaviors it is an open generic that the container closes
    /// for every message returning a <c>Result&lt;T, Error&gt;</c> and skips for all other messages. It uses an
    /// <see cref="Microsoft.Extensions.Logging.ILoggerFactory"/> when one is registered and works without one.
    /// </remarks>
    public static IServiceCollection AddDarkPeakMediatorTelemetry(this IServiceCollection services)
    {
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultTelemetryBehavior<,>));
        return services;
    }
}
