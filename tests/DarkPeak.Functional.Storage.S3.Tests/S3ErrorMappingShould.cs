using System.Net;
using System.Net.Sockets;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>How a service answer, or a transport failure, becomes an <see cref="Error"/>.</summary>
public sealed class S3ErrorMappingShould
{
    private static async Task<Error> PutFailureAsync(Func<FakeRequest, HttpResponseMessage?> respond, Action<S3ObjectStoreOptions>? configure = null)
    {
        using var h = new S3Harness(configure, fake => fake.Intercept = (request, _) => Task.FromResult(respond(request)));
        var result = await h.Store.PutAsync(S3Harness.Key("k"), ResultAssert.Source([1, 2, 3]), WriteMode.Replace, 3);
        return result is Failure<Unit, Error>(var error) ? error : throw new InvalidOperationException("Expected a failure.");
    }

    private static Task<Error> Failing(HttpStatusCode status, string code, string? message = null) =>
        PutFailureAsync(_ => FakeS3.ErrorResponse(status, code, message));

    [Test]
    public async Task Report_access_denied_as_forbidden()
    {
        var error = await Failing(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied");

        await Assert.That(error).IsTypeOf<ForbiddenError>();
        await Assert.That(error.Code).IsEqualTo("AccessDenied");
    }

    [Test]
    [Arguments(HttpStatusCode.Forbidden, "SignatureDoesNotMatch")]
    [Arguments(HttpStatusCode.Forbidden, "InvalidAccessKeyId")]
    [Arguments(HttpStatusCode.BadRequest, "ExpiredToken")]
    [Arguments(HttpStatusCode.BadRequest, "InvalidToken")]
    [Arguments(HttpStatusCode.Unauthorized, "AccessDenied")]
    public async Task Report_a_rejected_credential_as_unauthorized(HttpStatusCode status, string code)
    {
        var error = await Failing(status, code);

        await Assert.That(error).IsTypeOf<UnauthorizedError>();
        await Assert.That(error.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(HttpStatusCode.ServiceUnavailable, "SlowDown")]
    [Arguments(HttpStatusCode.InternalServerError, "InternalError")]
    [Arguments(HttpStatusCode.BadGateway, "BadGateway")]
    [Arguments((HttpStatusCode)429, "TooManyRequests")]
    public async Task Report_throttling_and_server_failures_as_transient_storage_errors(HttpStatusCode status, string code)
    {
        var error = await Failing(status, code);

        var storage = (StorageError)error;
        await Assert.That(storage.IsTransient).IsTrue();
        await Assert.That(storage.StatusCode).IsEqualTo((int)status);
        await Assert.That(storage.Provider).IsEqualTo("s3");
        await Assert.That(storage.Code).IsEqualTo(code);
    }

    [Test]
    public async Task Report_a_rejected_request_as_a_storage_error_that_is_not_transient()
    {
        var error = await Failing(HttpStatusCode.BadRequest, "MalformedXML", "The XML you provided was not well-formed.");

        var storage = (StorageError)error;
        await Assert.That(storage.IsTransient).IsFalse();
        await Assert.That(storage.StatusCode).IsEqualTo(400);
    }

    [Test]
    public async Task Report_a_missing_bucket_as_a_scope_not_found_error()
    {
        var error = await Failing(HttpStatusCode.NotFound, "NoSuchBucket");

        var notFound = (NotFoundError)error;
        await Assert.That(notFound.ResourceType).IsEqualTo("bucket");
        await Assert.That(notFound.ResourceId).IsEqualTo(FakeS3.DefaultBucket);
    }

    [Test]
    [Arguments(HttpStatusCode.PreconditionFailed, "PreconditionFailed")]
    [Arguments(HttpStatusCode.Conflict, "ConditionalRequestConflict")]
    public async Task Report_a_failed_precondition_or_conflicting_write_as_a_conflict(HttpStatusCode status, string code)
    {
        var error = await Failing(status, code);

        var conflict = (ConflictError)error;
        await Assert.That(conflict.ConflictingResource).IsEqualTo("k");
        await Assert.That(conflict.Code).IsEqualTo(code);
    }

    [Test]
    public async Task Report_a_request_timeout_as_a_timeout()
    {
        var error = await Failing(HttpStatusCode.BadRequest, "RequestTimeout", "Your socket connection to the server was not read from or written to within the timeout period.");

        await Assert.That(error).IsTypeOf<TimeoutError>();
    }

    [Test]
    public async Task Carry_the_request_id_of_the_failed_call_as_metadata()
    {
        var error = await Failing(HttpStatusCode.ServiceUnavailable, "SlowDown");

        await Assert.That(error.Metadata).IsNotNull();
        await Assert.That(error.Metadata!["requestId"]).IsEqualTo("FAKEREQUEST");
    }

    [Test]
    public async Task Report_a_failed_connection_as_a_transient_storage_error()
    {
        using var h = new S3Harness(
            configureFake: fake => fake.Intercept = (_, _) =>
                throw new HttpRequestException("no route", new SocketException((int)SocketError.ConnectionRefused)));

        var result = await h.Store.PutAsync(S3Harness.Key("k"), ResultAssert.Source([1]), WriteMode.Replace, 1);

        var storage = (StorageError)((Failure<Unit, Error>)result).Error;
        await Assert.That(storage.IsTransient).IsTrue();
        await Assert.That(storage.Provider).IsEqualTo("s3");
    }

    [Test]
    public async Task Report_a_dropped_connection_as_a_transient_storage_error()
    {
        using var h = new S3Harness(
            configureFake: fake => fake.Intercept = (_, _) => throw new IOException("connection reset by peer"));

        var result = await h.Store.DeleteAsync(S3Harness.Key("k"));

        var storage = (StorageError)((Failure<Unit, Error>)result).Error;
        await Assert.That(storage.IsTransient).IsTrue();
    }

    [Test]
    public async Task Report_an_http_timeout_as_a_timeout_error()
    {
        using var h = new S3Harness(
            configureFake: fake => fake.Intercept = (_, _) =>
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException()));

        var result = await h.Store.DeleteAsync(S3Harness.Key("k"));

        await Assert.That(((Failure<Unit, Error>)result).Error).IsTypeOf<TimeoutError>();
    }

    [Test]
    public async Task Let_caller_cancellation_propagate_instead_of_reporting_it()
    {
        using var h = new S3Harness();
        using var cts = new CancellationTokenSource();
        h.Fake.Intercept = async (_, token) =>
        {
            await cts.CancelAsync();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            return null;
        };

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await h.Store.DeleteAsync(S3Harness.Key("k"), cts.Token));
    }

    [Test]
    public async Task Let_an_unknown_exception_propagate_instead_of_reporting_it()
    {
        using var h = new S3Harness(configureFake: fake => fake.Intercept = (_, _) => throw new InvalidProgramException("a bug"));

        await Assert.ThrowsAsync<InvalidProgramException>(async () => await h.Store.DeleteAsync(S3Harness.Key("k")));
    }
}
