using System.Net;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsErrorsShould
{
    private static AmazonSQSException Service(string code, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        new($"The service said something about https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue ({code})", ErrorType.Sender, code, "request-1", status);

    private static async Task ExpectAsync(IEnumerable<(string Case, string Actual, string Expected)> results)
    {
        var mismatches = results.Where(static result => result.Actual != result.Expected).Select(static result => $"{result.Case}: {result.Actual} instead of {result.Expected}").ToList();
        await Assert.That(mismatches).IsEmpty();
    }

    [Test]
    public async Task Report_a_queue_that_does_not_exist_whichever_way_the_service_says_so() =>
        await ExpectAsync(
            [
                ("typed", SqsErrors.CodeOf(new QueueDoesNotExistException("gone")), "QUEUE_NOT_FOUND"),
                ("query code", SqsErrors.CodeOf(Service("AWS.SimpleQueueService.NonExistentQueue")), "QUEUE_NOT_FOUND"),
                ("json code", SqsErrors.CodeOf(Service("QueueDoesNotExist")), "QUEUE_NOT_FOUND"),
            ]);

    [Test]
    public async Task Report_a_refusal_for_every_way_the_service_denies_access() =>
        await ExpectAsync(
            [
                ("403", SqsErrors.CodeOf(Service("Whatever", HttpStatusCode.Forbidden)), "ACCESS_DENIED"),
                ("401", SqsErrors.CodeOf(Service("Whatever", HttpStatusCode.Unauthorized)), "ACCESS_DENIED"),
                ("AccessDenied", SqsErrors.CodeOf(Service("AccessDenied")), "ACCESS_DENIED"),
                ("AccessDeniedException", SqsErrors.CodeOf(Service("AccessDeniedException")), "ACCESS_DENIED"),
                ("ExpiredToken", SqsErrors.CodeOf(Service("ExpiredToken")), "ACCESS_DENIED"),
                ("InvalidClientTokenId", SqsErrors.CodeOf(Service("InvalidClientTokenId")), "ACCESS_DENIED"),
                ("SignatureDoesNotMatch", SqsErrors.CodeOf(Service("SignatureDoesNotMatch")), "ACCESS_DENIED"),
            ]);

    [Test]
    public async Task Report_throttling_for_every_way_the_service_asks_for_less() =>
        await ExpectAsync(
            [
                ("typed", SqsErrors.CodeOf(new RequestThrottledException("slow down")), "THROTTLED"),
                ("over limit", SqsErrors.CodeOf(new OverLimitException("too many")), "THROTTLED"),
                ("429", SqsErrors.CodeOf(Service("Whatever", HttpStatusCode.TooManyRequests)), "THROTTLED"),
                ("code", SqsErrors.CodeOf(Service("ThrottlingException")), "THROTTLED"),
                ("code in the middle", SqsErrors.CodeOf(Service("RequestThrottled")), "THROTTLED"),
                ("over limit code", SqsErrors.CodeOf(Service("OverLimit")), "THROTTLED"),
                ("typed with the 403 SQS answers throttling with", SqsErrors.CodeOf(new RequestThrottledException("slow down", null, ErrorType.Sender, "RequestThrottled", "request-1", HttpStatusCode.Forbidden)), "THROTTLED"),
                ("ThrottlingException at 403", SqsErrors.CodeOf(Service("ThrottlingException", HttpStatusCode.Forbidden)), "THROTTLED"),
                ("RequestThrottled at 403", SqsErrors.CodeOf(Service("RequestThrottled", HttpStatusCode.Forbidden)), "THROTTLED"),
                ("OverLimit at 403", SqsErrors.CodeOf(Service("OverLimit", HttpStatusCode.Forbidden)), "THROTTLED"),
            ]);

    [Test]
    public async Task Never_take_throttling_for_a_denial_although_SQS_answers_it_with_403()
    {
        var throttled = new Exception[]
        {
            Service("ThrottlingException", HttpStatusCode.Forbidden),
            Service("RequestThrottled", HttpStatusCode.Forbidden),
            Service("OverLimit", HttpStatusCode.Forbidden),
            new RequestThrottledException("slow down", null, ErrorType.Sender, "RequestThrottled", "request-1", HttpStatusCode.Forbidden),
            new OverLimitException("too many", null, ErrorType.Sender, "OverLimit", "request-1", HttpStatusCode.Forbidden),
        };

        var mistaken = throttled.Where(static exception => SqsErrors.IsAccessDenied(exception) || !SqsErrors.IsThrottled(exception) || SqsErrors.IsRefused(exception))
            .Select(static exception => $"{exception.GetType().Name} {((AmazonServiceException)exception).ErrorCode}")
            .ToList();

        await Assert.That(mistaken).IsEmpty();
        await Assert.That(SqsErrors.IsAccessDenied(Service("AccessDenied", HttpStatusCode.Forbidden))).IsTrue();
        await Assert.That(SqsErrors.IsAccessDenied(Service("InvalidClientTokenId", HttpStatusCode.Forbidden))).IsTrue();
        await Assert.That(SqsErrors.IsAccessDenied(Service("OptInRequired", HttpStatusCode.Forbidden))).IsTrue();
    }

    [Test]
    public async Task Report_any_other_code_the_service_gives_with_only_safe_characters_and_at_most_64_of_them() =>
        await ExpectAsync(
            [
                ("plain", SqsErrors.CodeOf(Service("InternalError", HttpStatusCode.InternalServerError)), "InternalError"),
                ("dotted", SqsErrors.CodeOf(Service("AWS.SimpleQueueService.InvalidParameterValue")), "AWS.SimpleQueueService.InvalidParameterValue"),
                ("odd characters", SqsErrors.CodeOf(Service("Some Code! at https://x")), "Some_Code__at_https___x"),
                ("too long", SqsErrors.CodeOf(Service(new string('x', 100))), new string('x', 64)),
                ("sanitized directly", SqsErrors.Sanitized("a b/c"), "a_b_c"),
                ("empty", SqsErrors.Sanitized(string.Empty), string.Empty),
            ]);

    [Test]
    public async Task Report_a_client_failure_and_a_service_failure_when_there_is_no_code() =>
        await ExpectAsync(
            [
                ("client", SqsErrors.CodeOf(new AmazonClientException("no route to host")), "SQS_CLIENT_ERROR"),
                ("timeout", SqsErrors.CodeOf(new TimeoutException("slow")), "SQS_ERROR"),
                ("other", SqsErrors.CodeOf(new InvalidOperationException("odd")), "SQS_ERROR"),
                ("empty code", SqsErrors.CodeOf(Service(string.Empty)), "SQS_ERROR"),
            ]);

    [Test]
    public async Task Turn_a_missing_queue_into_a_not_found_error_that_names_the_queue()
    {
        var error = SqsErrors.ToError(new QueueDoesNotExistException("gone: https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue"), "starting a consumer", "orders");

        var notFound = (NotFoundError)error;
        await Assert.That(notFound.Code).IsEqualTo("QUEUE_NOT_FOUND");
        await Assert.That(notFound.ResourceType).IsEqualTo("queue");
        await Assert.That(notFound.ResourceId).IsEqualTo("orders");
        await Assert.That(notFound.Message).Contains("orders");
        await Assert.That(notFound.Message).DoesNotContain("secret-queue");
    }

    [Test]
    public async Task Turn_a_denial_into_a_forbidden_error_that_names_the_operation()
    {
        var error = SqsErrors.ToError(Service("AccessDenied", HttpStatusCode.Forbidden), "CreateQueue", "orders");

        var forbidden = (ForbiddenError)error;
        await Assert.That(forbidden.Code).IsEqualTo("ACCESS_DENIED");
        await Assert.That(forbidden.Resource).IsEqualTo("orders");
        await Assert.That(forbidden.Message).Contains("CreateQueue");
        await Assert.That(forbidden.Message).DoesNotContain("secret-queue");
    }

    [Test]
    [Arguments("InternalError", HttpStatusCode.InternalServerError, "InternalError")]
    [Arguments("Throttling", HttpStatusCode.BadRequest, "THROTTLED")]
    [Arguments("InvalidParameterValue", HttpStatusCode.BadRequest, "InvalidParameterValue")]
    public async Task Turn_any_other_failure_into_an_external_service_error_with_the_code_and_not_the_text_of_the_service(string code, HttpStatusCode status, string expected)
    {
        var error = SqsErrors.ToError(Service(code, status), "CreateQueue", "orders");

        var external = (ExternalServiceError)error;
        await Assert.That(external.Code).IsEqualTo(expected);
        await Assert.That(external.ServiceName).IsEqualTo("aws_sqs");
        await Assert.That(external.Message).Contains("CreateQueue");
        await Assert.That(external.Message).Contains(expected);
        await Assert.That(external.Message).DoesNotContain("secret-queue");
        await Assert.That(external.Message).DoesNotContain("123456789012");
    }

    [Test]
    public async Task Turn_a_failed_send_into_a_publish_error_for_the_destination()
    {
        var missing = SqsErrors.ToPublishError(new QueueDoesNotExistException("gone"), "orders");
        var denied = SqsErrors.ToPublishError(Service("AccessDenied", HttpStatusCode.Forbidden), "orders");
        var throttled = SqsErrors.ToPublishError(new RequestThrottledException("slow down"), "orders");
        var failed = SqsErrors.ToPublishError(new InvalidOperationException("odd"), "orders");
        var coded = SqsErrors.ToPublishError(Service("InvalidParameterValue"), "orders");

        await Assert.That(missing.Code).IsEqualTo("QUEUE_NOT_FOUND");
        await Assert.That(denied.Code).IsEqualTo("ACCESS_DENIED");
        await Assert.That(throttled.Code).IsEqualTo("THROTTLED");
        await Assert.That(failed.Code).IsEqualTo("SEND_FAILED");
        await Assert.That(coded.Code).IsEqualTo("InvalidParameterValue");
        foreach (var error in new[] { missing, denied, throttled, failed, coded })
        {
            await Assert.That(error.Destination).IsEqualTo("orders");
            await Assert.That(error.Message).Contains("orders");
            await Assert.That(error.Message).DoesNotContain("secret-queue");
        }
    }

    [Test]
    public async Task Tell_a_settlement_that_is_done_from_one_that_is_gone_from_one_to_try_again()
    {
        await ExpectAsync(
            [
                ("no failure", SqsErrors.Classify(null).ToString(), "Done"),
                ("sender fault", SqsErrors.Classify(new BatchResultErrorEntry { Code = "InvalidParameterValue", SenderFault = true }).ToString(), "Gone"),
                ("invalid receipt", SqsErrors.Classify(new BatchResultErrorEntry { Code = "ReceiptHandleIsInvalid", SenderFault = false }).ToString(), "Gone"),
                ("not in flight", SqsErrors.Classify(new BatchResultErrorEntry { Code = "AWS.SimpleQueueService.MessageNotInflight" }).ToString(), "Gone"),
                ("service fault", SqsErrors.Classify(new BatchResultErrorEntry { Code = "ServiceUnavailable", SenderFault = false }).ToString(), "Retry"),
                ("no code", SqsErrors.Classify(new BatchResultErrorEntry()).ToString(), "Retry"),
            ]);
    }

    [Test]
    public async Task Report_a_cancellation_that_nobody_asked_for_as_a_timeout() =>
        await ExpectAsync(
            [
                ("task cancelled", SqsErrors.CodeOf(new TaskCanceledException("The HttpClient timed out")), "TIMEOUT"),
                ("operation cancelled", SqsErrors.CodeOf(new OperationCanceledException()), "TIMEOUT"),
            ]);

    [Test]
    public async Task Take_a_cancellation_as_the_callers_own_only_when_the_caller_asked_for_it()
    {
        using var cancel = new CancellationTokenSource();
        var cancelled = new TaskCanceledException("cancelled");

        await Assert.That(SqsErrors.IsCancelledBy(cancelled, cancel.Token)).IsFalse();

        await cancel.CancelAsync();

        await Assert.That(SqsErrors.IsCancelledBy(cancelled, cancel.Token)).IsTrue();
        await Assert.That(SqsErrors.IsCancelledBy(new OperationCanceledException(), cancel.Token)).IsTrue();
        await Assert.That(SqsErrors.IsCancelledBy(new InvalidOperationException("something else"), cancel.Token)).IsFalse();
    }

    [Test]
    public async Task Recognise_a_receipt_that_is_no_longer_good_and_a_batch_that_is_too_long()
    {
        await Assert.That(SqsErrors.IsReceiptGone(new ReceiptHandleIsInvalidException("old"))).IsTrue();
        await Assert.That(SqsErrors.IsReceiptGone(new MessageNotInflightException("visible"))).IsTrue();
        await Assert.That(SqsErrors.IsReceiptGone(Service("ReceiptHandleIsInvalid"))).IsTrue();
        await Assert.That(SqsErrors.IsReceiptGone(Service("InternalError"))).IsFalse();

        // A FIFO queue answers a handle that has expired with a plain InvalidParameterValue, and the message says what is wrong with it.
        await Assert.That(SqsErrors.IsReceiptGone(new AmazonSQSException(
            "Value AQEB for parameter ReceiptHandle is invalid. Reason: The receipt handle has expired.",
            ErrorType.Sender,
            "InvalidParameterValue",
            "request-1",
            HttpStatusCode.BadRequest))).IsTrue();
        await Assert.That(SqsErrors.IsReceiptGone(new AmazonSQSException(
            "Value 99999 for parameter VisibilityTimeout is invalid.",
            ErrorType.Sender,
            "InvalidParameterValue",
            "request-1",
            HttpStatusCode.BadRequest))).IsFalse();
        await Assert.That(SqsErrors.IsBatchTooLong(new BatchRequestTooLongException("big"))).IsTrue();
        await Assert.That(SqsErrors.IsBatchTooLong(Service("AWS.SimpleQueueService.BatchRequestTooLong"))).IsTrue();
        await Assert.That(SqsErrors.IsBatchTooLong(Service("InternalError"))).IsFalse();
    }

    [Test]
    public async Task Call_a_request_refused_only_when_the_service_answered_with_a_client_error_that_is_not_throttling()
    {
        await Assert.That(SqsErrors.IsRefused(Service("AccessDenied", HttpStatusCode.Forbidden))).IsTrue();
        await Assert.That(SqsErrors.IsRefused(Service("InvalidParameterValue", HttpStatusCode.BadRequest))).IsTrue();
        await Assert.That(SqsErrors.IsRefused(Service("Throttling", HttpStatusCode.BadRequest))).IsFalse();
        await Assert.That(SqsErrors.IsRefused(Service("Whatever", HttpStatusCode.TooManyRequests))).IsFalse();
        await Assert.That(SqsErrors.IsRefused(new RequestThrottledException("slow down"))).IsFalse();
        await Assert.That(SqsErrors.IsRefused(Service("InternalError", HttpStatusCode.InternalServerError))).IsFalse();
        await Assert.That(SqsErrors.IsRefused(Service("ServiceUnavailable", HttpStatusCode.ServiceUnavailable))).IsFalse();
        await Assert.That(SqsErrors.IsRefused(new AmazonClientException("no route to host"))).IsFalse();
        await Assert.That(SqsErrors.IsRefused(new TimeoutException("slow"))).IsFalse();
    }
}
