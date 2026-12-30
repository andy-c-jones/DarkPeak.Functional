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
    ///   <item><see cref="ResultExceptionHandler{TMessage, TResponse}"/> — outermost, catches unhandled exceptions</item>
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
}
