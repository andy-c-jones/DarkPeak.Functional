using System.Diagnostics;
using Mediator;
using Microsoft.Extensions.Logging;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Mediator.Tests;

// The behavior shares a static activity source and meter, so these tests must not overlap with any other
// test that sends a message while a listener is subscribed.
[NotInParallel]
public sealed class ResultTelemetryBehaviorShould
{
    private const string Duration = "darkpeak.functional.mediator.request.duration";
    private const string MessageTypeTag = "darkpeak.functional.mediator.message.type";

    private static readonly Error Missing = new NotFoundError { Message = "no such order" };

    private static MessageHandlerDelegate<TestCommand, Result<string, Error>> Returns(Result<string, Error> result) =>
        (_, _) => new ValueTask<Result<string, Error>>(result);

    private static MessageHandlerDelegate<TestCommand, Result<string, Error>> Throws(Exception exception) =>
        (_, _) => throw exception;

    // Behaviors run in registration order, outermost first.
    private static MessageHandlerDelegate<TestCommand, Result<string, Error>> Chain(
        IPipelineBehavior<TestCommand, Result<string, Error>> outer,
        IPipelineBehavior<TestCommand, Result<string, Error>> inner,
        MessageHandlerDelegate<TestCommand, Result<string, Error>> handler) =>
        (message, ct) => outer.Handle(message, (m, c) => inner.Handle(m, handler, c), ct);

    #region Span and metric

    [Test]
    public async Task Record_a_request_span_and_duration_for_a_successful_result()
    {
        using var capture = new TelemetryCapture();
        var expected = Result.Success<string, Error>("ok");
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>();

        var result = await sut.Handle(new TestCommand(), Returns(expected), CancellationToken.None);

        var span = capture.Span("mediator.request");
        var durations = capture.For(Duration);
        await Assert.That(result).IsSameReferenceAs(expected);
        await Assert.That(span.GetTagItem(MessageTypeTag)).IsEqualTo("TestCommand");
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(span.GetTagItem("error.type")).IsNull();
        await Assert.That(durations).Count().IsEqualTo(1);
        await Assert.That(durations[0].Unit).IsEqualTo("s");
        await Assert.That(durations[0].Value).IsGreaterThanOrEqualTo(0);
        await Assert.That(durations[0].Tags[MessageTypeTag]).IsEqualTo("TestCommand");
        await Assert.That(durations[0].Tags.ContainsKey("error.type")).IsFalse();
    }

    [Test]
    public async Task Mark_the_span_and_duration_with_the_error_type_for_a_failed_result()
    {
        using var capture = new TelemetryCapture();
        var expected = Result.Failure<string, Error>(Missing);
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>();

        var result = await sut.Handle(new TestCommand(), Returns(expected), CancellationToken.None);

        var span = capture.Span("mediator.request");
        var durations = capture.For(Duration);
        await Assert.That(result).IsSameReferenceAs(expected);
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("NotFoundError");
        await Assert.That(durations[0].Tags["error.type"]).IsEqualTo("NotFoundError");
    }

    [Test]
    public async Task Make_the_inner_work_a_child_of_the_request_span_and_restore_the_current_activity()
    {
        using var capture = new TelemetryCapture();
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>();
        var before = Activity.Current;
        string? seenInside = null;

        await sut.Handle(
            new TestCommand(),
            (_, _) =>
            {
                seenInside = Activity.Current?.OperationName;
                return new ValueTask<Result<string, Error>>(Result.Success<string, Error>("ok"));
            },
            CancellationToken.None);

        await Assert.That(seenInside).IsEqualTo("mediator.request");
        await Assert.That(Activity.Current).IsEqualTo(before);
    }

    #endregion

    #region Exceptions and ordering

    [Test]
    public async Task Record_an_exception_and_rethrow_it_unchanged_when_no_exception_handler_is_inside()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>(factory);
        var boom = new InvalidOperationException("boom");

        var thrown = await Assert.That(async () =>
            await sut.Handle(new TestCommand(), Throws(boom), CancellationToken.None)).Throws<InvalidOperationException>();

        var span = capture.Span("mediator.request");
        await Assert.That(thrown).IsSameReferenceAs(boom);
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("InvalidOperationException");
        await Assert.That(capture.For(Duration)[0].Tags["error.type"]).IsEqualTo("InvalidOperationException");

        var entry = factory.Entries.Single(e => e.Level == LogLevel.Error);
        await Assert.That(entry.EventId.Id).IsEqualTo(104);
        await Assert.That(entry.Exception).IsSameReferenceAs(boom);
    }

    [Test]
    public async Task See_a_failed_result_with_an_internal_error_when_the_exception_handler_is_inside()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        var telemetry = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>(factory);
        var exceptionHandler = new ResultExceptionHandler<TestCommand, Result<string, Error>>();

        var result = await Chain(telemetry, exceptionHandler, Throws(new InvalidOperationException("boom")))(
            new TestCommand(), CancellationToken.None);

        var span = capture.Span("mediator.request");
        var failure = (Failure<string, Error>)result;
        await Assert.That(failure.Error).IsTypeOf<InternalError>();
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("InternalError");

        // The exception never reached the behavior, so it is a warning without a stack trace.
        await Assert.That(factory.Entries.Any(e => e.Level == LogLevel.Error)).IsFalse();
        var warning = factory.Entries.Single(e => e.Level == LogLevel.Warning);
        await Assert.That(warning.Exception).IsNull();
        await Assert.That(warning.Properties["ErrorType"]).IsEqualTo("InternalError");
        await Assert.That(warning.Properties["ErrorMessage"]).IsEqualTo("boom");
    }

    [Test]
    public async Task See_the_exception_itself_when_the_exception_handler_is_outside()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        var exceptionHandler = new ResultExceptionHandler<TestCommand, Result<string, Error>>();
        var telemetry = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>(factory);

        var result = await Chain(exceptionHandler, telemetry, Throws(new InvalidOperationException("boom")))(
            new TestCommand(), CancellationToken.None);

        var span = capture.Span("mediator.request");
        await Assert.That(((Failure<string, Error>)result).Error).IsTypeOf<InternalError>();
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("InvalidOperationException");
        await Assert.That(factory.Entries.Single(e => e.Level == LogLevel.Error).Exception).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task Treat_cancellation_as_neither_an_error_nor_a_warning()
    {
        using var capture = new TelemetryCapture();
        var factory = new TestLoggerFactory();
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>(factory);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(async () =>
            await sut.Handle(new TestCommand(), Throws(new OperationCanceledException(cts.Token)), cts.Token))
            .Throws<OperationCanceledException>();

        var span = capture.Span("mediator.request");
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("OperationCanceledException");
        await Assert.That(factory.Entries.Any(e => e.Level >= LogLevel.Warning)).IsFalse();
        await Assert.That(factory.Entries.Last().EventId.Id).IsEqualTo(105);
    }

    [Test]
    public async Task Record_an_operation_cancelled_exception_as_an_error_when_the_token_was_not_cancelled()
    {
        using var capture = new TelemetryCapture();
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>();

        await Assert.That(async () =>
            await sut.Handle(new TestCommand(), Throws(new OperationCanceledException()), CancellationToken.None))
            .Throws<OperationCanceledException>();

        await Assert.That(capture.Span("mediator.request").Status).IsEqualTo(ActivityStatusCode.Error);
    }

    #endregion

    #region Logging

    [Test]
    public async Task Log_the_start_and_success_at_debug_with_the_message_type()
    {
        var factory = new TestLoggerFactory();
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>(factory);

        await sut.Handle(new TestCommand(), Returns(Result.Success<string, Error>("ok")), CancellationToken.None);

        await Assert.That(factory.Category).IsEqualTo("DarkPeak.Functional.Mediator");
        await Assert.That(factory.Entries.Select(e => e.EventId.Id)).IsEquivalentTo([101, 102], CollectionOrdering.Matching);
        await Assert.That(factory.Entries.All(e => e.Level == LogLevel.Debug)).IsTrue();
        await Assert.That(factory.Entries[0].Message).IsEqualTo("Handling TestCommand");
        await Assert.That(factory.Entries[1].Properties["MessageType"]).IsEqualTo("TestCommand");
    }

    [Test]
    public async Task Log_a_failed_result_as_a_warning_with_the_error()
    {
        var factory = new TestLoggerFactory();
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>(factory);

        await sut.Handle(new TestCommand(), Returns(Result.Failure<string, Error>(Missing)), CancellationToken.None);

        var warning = factory.Entries.Single(e => e.Level == LogLevel.Warning);
        await Assert.That(warning.EventId.Id).IsEqualTo(103);
        await Assert.That(warning.EventId.Name).IsEqualTo("RequestFailed");
        await Assert.That(warning.Properties["MessageType"]).IsEqualTo("TestCommand");
        await Assert.That(warning.Properties["ErrorType"]).IsEqualTo("NotFoundError");
        await Assert.That(warning.Properties["ErrorMessage"]).IsEqualTo("no such order");
    }

    [Test]
    public async Task Work_without_a_logger_factory()
    {
        var sut = new ResultTelemetryBehavior<TestCommand, Result<string, Error>>();

        var result = await sut.Handle(
            new TestCommand(), Returns(Result.Success<string, Error>("ok")), CancellationToken.None);

        await Assert.That(result.IsSuccess).IsTrue();
    }

    #endregion

    public sealed record TestCommand : IResultCommand<string>;
}
