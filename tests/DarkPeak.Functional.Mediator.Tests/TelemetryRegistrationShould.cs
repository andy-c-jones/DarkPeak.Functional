using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Mediator.Tests;

// Runs the telemetry behavior through the real Mediator source generator and a real service provider.
// The behavior shares a static activity source and meter, so these tests run one at a time.
[NotInParallel]
public sealed class TelemetryRegistrationShould
{
    private static ServiceProvider BuildProvider(
        bool exceptionHandlerAndValidation = true, ILoggerFactory? loggerFactory = null)
    {
        var services = new ServiceCollection();
        services.AddMediator();
        if (loggerFactory is not null)
            services.AddSingleton(loggerFactory);

        // Registration order is execution order, outermost first.
        services.AddDarkPeakMediatorTelemetry();
        if (exceptionHandlerAndValidation)
            services.AddDarkPeakMediatorBehaviors();

        return services.BuildServiceProvider();
    }

    [Test]
    public async Task Register_telemetry_outermost_before_the_exception_handler_and_validation()
    {
        var services = new ServiceCollection();
        services.AddDarkPeakMediatorTelemetry();
        services.AddDarkPeakMediatorBehaviors();

        var implementations = services
            .Where(descriptor => descriptor.ServiceType == typeof(IPipelineBehavior<,>))
            .Select(descriptor => descriptor.ImplementationType!)
            .ToList();

        await Assert.That(implementations).IsEquivalentTo(
            [typeof(ResultTelemetryBehavior<,>), typeof(ResultExceptionHandler<,>), typeof(ResultValidationBehavior<,>)],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trace_a_message_that_returns_a_result()
    {
        using var capture = new TelemetryCapture();
        await using var provider = BuildProvider();

        var result = await provider.GetRequiredService<ISender>().SendResult(new Greet("Ada"));

        var span = capture.Span("mediator.request");
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(span.GetTagItem("darkpeak.functional.mediator.message.type")).IsEqualTo("Greet");
        await Assert.That(span.Status).IsEqualTo(System.Diagnostics.ActivityStatusCode.Unset);
        await Assert.That(capture.For("darkpeak.functional.mediator.request.duration")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task See_an_invalid_message_as_a_failed_request_because_telemetry_is_outside_validation()
    {
        using var capture = new TelemetryCapture();
        await using var provider = BuildProvider();

        await provider.GetRequiredService<ISender>().SendResult(new Greet(" "));

        var span = capture.Span("mediator.request");
        await Assert.That(span.Status).IsEqualTo(System.Diagnostics.ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("ValidationError");
    }

    [Test]
    public async Task See_an_internal_error_not_the_exception_when_the_exception_handler_is_registered_inside()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        await using var provider = BuildProvider(loggerFactory: factory);

        var result = await provider.GetRequiredService<ISender>().SendResult(new Explode());

        var span = capture.Span("mediator.request");
        await Assert.That(((Failure<string, Error>)result).Error).IsTypeOf<InternalError>();
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("InternalError");
        await Assert.That(factory.Entries.Any(entry => entry.Level == LogLevel.Error)).IsFalse();
        await Assert.That(factory.Entries.Single(entry => entry.Level == LogLevel.Warning).Exception).IsNull();
    }

    [Test]
    public async Task Record_the_exception_and_rethrow_it_when_no_exception_handler_is_registered()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        await using var provider = BuildProvider(exceptionHandlerAndValidation: false, loggerFactory: factory);

        await Assert.That(async () => await provider.GetRequiredService<ISender>().SendResult(new Explode()))
            .Throws<InvalidOperationException>();

        var span = capture.Span("mediator.request");
        await Assert.That(span.Status).IsEqualTo(System.Diagnostics.ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("InvalidOperationException");
        await Assert.That(factory.Entries.Single(entry => entry.Level == LogLevel.Error).Exception)
            .IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task Propagate_a_cancelled_request_and_record_it_as_cancelled_rather_than_failed()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        await using var provider = BuildProvider(loggerFactory: factory);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(async () => await provider.GetRequiredService<ISender>().SendResult(new Abandon(), cts.Token))
            .Throws<OperationCanceledException>();

        var span = capture.Span("mediator.request");
        var eventIds = factory.Entries.Select(entry => entry.EventId.Id).ToList();
        await Assert.That(span.Status).IsEqualTo(System.Diagnostics.ActivityStatusCode.Unset);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("OperationCanceledException");
        await Assert.That(eventIds).Contains(105);
        await Assert.That(eventIds).DoesNotContain(103);
        await Assert.That(eventIds).DoesNotContain(104);
        await Assert.That(capture.For("darkpeak.functional.mediator.request.duration").Single().Tags["error.type"])
            .IsEqualTo("OperationCanceledException");
    }

    [Test]
    public async Task Propagate_a_cancelled_request_through_an_exception_handler_registered_outside_telemetry()
    {
        using var capture = new TelemetryCapture();
        var services = new ServiceCollection();
        services.AddMediator();
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultExceptionHandler<,>));
        services.AddDarkPeakMediatorTelemetry();
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(ResultValidationBehavior<,>));
        await using var provider = services.BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(async () => await provider.GetRequiredService<ISender>().SendResult(new Abandon(), cts.Token))
            .Throws<OperationCanceledException>();

        var span = capture.Span("mediator.request");
        await Assert.That(span.Status).IsEqualTo(System.Diagnostics.ActivityStatusCode.Unset);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("OperationCanceledException");
    }

    [Test]
    public async Task Turn_an_operation_cancelled_exception_into_an_internal_error_when_the_caller_did_not_cancel()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        await using var provider = BuildProvider(loggerFactory: factory);

        var result = await provider.GetRequiredService<ISender>().SendResult(new Abandon(), CancellationToken.None);

        var error = (InternalError)((Failure<string, Error>)result).Error;
        await Assert.That(error.ExceptionType).IsEqualTo("OperationCanceledException");
        await Assert.That(capture.Span("mediator.request").GetTagItem("error.type")).IsEqualTo("InternalError");
        await Assert.That(factory.Entries.Select(entry => entry.EventId.Id)).Contains(103);
    }

    [Test]
    public async Task Still_turn_other_exceptions_into_an_internal_error_when_the_caller_cancelled()
    {
        using var capture = new TelemetryCapture();
        await using var provider = BuildProvider();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await provider.GetRequiredService<ISender>().SendResult(new Explode(), cts.Token);

        var error = (InternalError)((Failure<string, Error>)result).Error;
        await Assert.That(error.ExceptionType).IsEqualTo("InvalidOperationException");
        await Assert.That(capture.Span("mediator.request").GetTagItem("error.type")).IsEqualTo("InternalError");
    }

    [Test]
    public async Task Leave_messages_that_do_not_return_a_result_alone()
    {
        using var capture = new TelemetryCapture();
        await using var provider = BuildProvider();

        var response = await provider.GetRequiredService<ISender>().Send(new Echo("hi"));

        await Assert.That(response).IsEqualTo("echo hi");
        await Assert.That(capture.Activities).IsEmpty();
    }

    [Test]
    public async Task Use_the_logger_factory_registered_in_the_container()
    {
        var factory = new TestLoggerFactory();
        await using var provider = BuildProvider(loggerFactory: factory);

        await provider.GetRequiredService<ISender>().SendResult(new Greet("Ada"));

        await Assert.That(factory.Category).IsEqualTo("DarkPeak.Functional.Mediator");
        await Assert.That(factory.Entries.Select(entry => entry.EventId.Id)).Contains(102);
    }
}
