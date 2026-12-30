using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Mediator.Tests;

// These tests use the real Mediator source generator and a real service provider, because the behaviors
// are only useful if the container can close them for every message. Calling Handle directly cannot show that.
public sealed class MediatorPipelineShould
{
    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddMediator();
        services.AddDarkPeakMediatorBehaviors();
        return services.BuildServiceProvider();
    }

    [Test]
    public async Task Return_the_handler_result_for_a_valid_message()
    {
        await using var provider = BuildProvider();
        var sender = provider.GetRequiredService<ISender>();

        var result = await sender.SendResult(new Greet("Ada"));

        await Assert.That(result).IsTypeOf<Success<string, Error>>();
        await Assert.That(((Success<string, Error>)result).Value).IsEqualTo("Hello Ada");
    }

    [Test]
    public async Task Turn_an_exception_from_a_handler_into_an_internal_error()
    {
        await using var provider = BuildProvider();
        var sender = provider.GetRequiredService<ISender>();

        var result = await sender.SendResult(new Explode());

        await Assert.That(result).IsTypeOf<Failure<string, Error>>();
        var error = ((Failure<string, Error>)result).Error;
        await Assert.That(error).IsTypeOf<InternalError>();
        await Assert.That(error.Message).IsEqualTo("kaboom");
        await Assert.That(((InternalError)error).ExceptionType).IsEqualTo("InvalidOperationException");
    }

    [Test]
    public async Task Short_circuit_an_invalid_message_with_its_validation_error()
    {
        await using var provider = BuildProvider();
        var sender = provider.GetRequiredService<ISender>();

        var result = await sender.SendResult(new Greet(" "));

        await Assert.That(result).IsTypeOf<Failure<string, Error>>();
        var error = ((Failure<string, Error>)result).Error;
        await Assert.That(error).IsTypeOf<ValidationError>();
        await Assert.That(error.Message).IsEqualTo("Name is required");
    }

    [Test]
    public async Task Run_the_exception_handler_around_the_validation_behavior()
    {
        await using var provider = BuildProvider();
        var sender = provider.GetRequiredService<ISender>();

        var result = await sender.SendResult(new BrokenValidator());

        await Assert.That(result).IsTypeOf<Failure<string, Error>>();
        var error = ((Failure<string, Error>)result).Error;
        await Assert.That(error).IsTypeOf<InternalError>();
        await Assert.That(error.Message).IsEqualTo("validator blew up");
    }

    [Test]
    public async Task Pass_failed_results_from_messages_that_are_not_validated_through_untouched()
    {
        await using var provider = BuildProvider();
        var sender = provider.GetRequiredService<ISender>();

        var result = await sender.SendResult(new FindOrder(7));

        await Assert.That(result).IsTypeOf<Failure<int, Error>>();
        await Assert.That(((Failure<int, Error>)result).Error).IsTypeOf<NotFoundError>();
    }

    [Test]
    public async Task Apply_to_messages_that_return_a_unit_result()
    {
        await using var provider = BuildProvider();
        var sender = provider.GetRequiredService<ISender>();

        var result = await sender.SendResult(new Archive());

        await Assert.That(result).IsTypeOf<Success<Unit, Error>>();
    }

    [Test]
    public async Task Leave_messages_that_do_not_return_a_result_alone()
    {
        await using var provider = BuildProvider();
        var sender = provider.GetRequiredService<ISender>();

        var response = await sender.Send(new Echo("hi"));

        await Assert.That(response).IsEqualTo("echo hi");
    }

    [Test]
    public async Task Register_the_exception_handler_before_the_validation_behavior()
    {
        var services = new ServiceCollection();
        services.AddDarkPeakMediatorBehaviors();

        var implementations = services
            .Where(descriptor => descriptor.ServiceType == typeof(IPipelineBehavior<,>))
            .Select(descriptor => descriptor.ImplementationType!)
            .ToList();

        await Assert.That(implementations).IsEquivalentTo(
            [typeof(ResultExceptionHandler<,>), typeof(ResultValidationBehavior<,>)],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
