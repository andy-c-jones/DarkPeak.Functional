using System.Net;
using System.Net.Http;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// How what the service and the transport answer becomes an error, through the real SDK.
/// </summary>
public class AzureBlobErrorMappingShould
{
    private static readonly StorageKey Key = Fake.Key("a/object");

    private static AzureBlobObjectStore Scripted(HttpStatusCode status, string code, bool hasBody = true, int maxRetries = 0)
    {
        var service = new FakeBlobService
        {
            Interceptor = _ => FakeBlobService.Error(status, code, "scripted failure", hasBody),
        };
        return Fake.Store(service, maxRetries: maxRetries);
    }

    private static Task<Result<Unit, Error>> Put(AzureBlobObjectStore store) =>
        store.PutAsync(Key, new MemoryStream([1, 2, 3]), WriteMode.CreateOnly);

    [Test]
    [Arguments(HttpStatusCode.Conflict, "BlobAlreadyExists")]
    [Arguments(HttpStatusCode.PreconditionFailed, "ConditionNotMet")]
    [Arguments(HttpStatusCode.PreconditionFailed, "LeaseIdMissing")]
    [Arguments(HttpStatusCode.Conflict, "BlobImmutableDueToPolicy")]
    public async Task Map_a_collision_to_a_conflict_that_carries_the_provider_code(HttpStatusCode status, string code)
    {
        var error = await Expect.Fails<Unit, ConflictError>(Put(Scripted(status, code)));

        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(error.ConflictingResource).IsEqualTo("a/object");
    }

    [Test]
    [Arguments(HttpStatusCode.Unauthorized, "InvalidAuthenticationInfo")]
    [Arguments(HttpStatusCode.Forbidden, "AuthenticationFailed")]
    [Arguments(HttpStatusCode.Unauthorized, "NoAuthenticationInformation")]
    public async Task Map_missing_or_failed_authentication_to_unauthorized(HttpStatusCode status, string code)
    {
        var error = await Expect.Fails<Unit, UnauthorizedError>(Put(Scripted(status, code)));

        await Assert.That(error.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("AuthorizationFailure")]
    [Arguments("AuthorizationPermissionMismatch")]
    [Arguments("AccountIsDisabled")]
    public async Task Map_an_authenticated_caller_that_is_not_allowed_to_forbidden(string code)
    {
        var error = await Expect.Fails<Unit, ForbiddenError>(Put(Scripted(HttpStatusCode.Forbidden, code)));

        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(error.Resource).IsEqualTo("a/object");
    }

    [Test]
    public async Task Map_a_missing_container_to_a_missing_scope()
    {
        var error = await Expect.Fails<Unit, NotFoundError>(Put(Scripted(HttpStatusCode.NotFound, "ContainerNotFound")));

        await Assert.That(error.ResourceType).IsEqualTo("container");
        await Assert.That(error.ResourceId).IsEqualTo(FakeBlobService.ContainerName);
    }

    [Test]
    [Arguments(HttpStatusCode.RequestTimeout, "RequestTimeout")]
    [Arguments(HttpStatusCode.InternalServerError, "OperationTimedOut")]
    public async Task Map_a_service_timeout_to_a_timeout(HttpStatusCode status, string code)
    {
        var error = await Expect.Fails<Unit, TimeoutError>(Put(Scripted(status, code)));

        await Assert.That(error.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(HttpStatusCode.ServiceUnavailable, "ServerBusy", true)]
    [Arguments(HttpStatusCode.InternalServerError, "InternalError", true)]
    [Arguments(HttpStatusCode.BadGateway, "BadGateway", true)]
    [Arguments(HttpStatusCode.TooManyRequests, "TooManyRequests", true)]
    [Arguments(HttpStatusCode.BadRequest, "InvalidHeaderValue", false)]
    [Arguments(HttpStatusCode.Conflict, "ContainerBeingDeleted", false)]
    [Arguments(HttpStatusCode.RequestedRangeNotSatisfiable, "InvalidRange", false)]
    public async Task Map_everything_else_to_a_storage_error_that_says_whether_to_repeat(HttpStatusCode status, string code, bool transient)
    {
        var error = await Expect.Fails<Unit, StorageError>(Put(Scripted(status, code)));

        await Assert.That(error.Provider).IsEqualTo("azure-blob");
        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(error.StatusCode).IsEqualTo((int)status);
        await Assert.That(error.IsTransient).IsEqualTo(transient);
    }

    [Test]
    public async Task Map_an_invalid_blob_name_to_a_validation_error()
    {
        var error = await Expect.Fails<Unit, ValidationError>(Put(Scripted(HttpStatusCode.BadRequest, "InvalidResourceName")));

        await Assert.That(error.Code).IsEqualTo("InvalidResourceName");
    }

    [Test]
    public async Task Keep_only_the_first_line_of_the_service_message()
    {
        var error = await Expect.Fails<Unit, StorageError>(Put(Scripted(HttpStatusCode.BadRequest, "InvalidHeaderValue")));

        await Assert.That(error.Message).IsEqualTo("scripted failure");
    }

    [Test]
    public async Task Map_a_head_failure_that_has_no_body_from_its_status_and_error_code_header()
    {
        var store = Scripted(HttpStatusCode.Forbidden, "AuthorizationFailure", hasBody: false);

        var error = await Expect.Fails<Option<ObjectInfo>, ForbiddenError>(store.FindAsync(Key));

        await Assert.That(error.Code).IsEqualTo("AuthorizationFailure");
    }

    [Test]
    public async Task Treat_a_404_without_an_error_code_as_a_missing_blob()
    {
        var service = new FakeBlobService
        {
            Interceptor = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) },
        };
        var store = Fake.Store(service);

        var found = await Expect.Ok(store.FindAsync(Key));
        await Expect.Ok(store.DeleteAsync(Key));
        var open = await Expect.Fails<ObjectContent, NotFoundError>(store.OpenReadAsync(Key));

        await Assert.That(found.IsNone).IsTrue();
        await Assert.That(open.ResourceType).IsEqualTo("object");
    }

    [Test]
    public async Task Map_a_transport_failure_to_a_transient_storage_error()
    {
        var service = new FakeBlobService { Interceptor = _ => throw new HttpRequestException("name resolution failed") };
        var store = Fake.Store(service);

        var error = await Expect.Fails<Unit, StorageError>(Put(store));

        await Assert.That(error.Code).IsEqualTo("io_error");
        await Assert.That(error.IsTransient).IsTrue();
        await Assert.That(error.Provider).IsEqualTo("azure-blob");
    }

    [Test]
    public async Task Report_the_last_attempt_when_the_sdk_gives_up_after_retries()
    {
        var attempts = 0;
        var service = new FakeBlobService
        {
            Interceptor = _ => ++attempts < 3
                ? throw new HttpRequestException("connection refused")
                : FakeBlobService.Error(HttpStatusCode.ServiceUnavailable, "ServerBusy", "The server is busy."),
        };
        var store = Fake.Store(service, maxRetries: 2);

        var error = await Expect.Fails<Unit, StorageError>(Put(store));

        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(error.Code).IsEqualTo("ServerBusy");
        await Assert.That(error.IsTransient).IsTrue();
    }

    [Test]
    public async Task Map_a_network_timeout_that_is_not_the_callers_cancellation_to_a_timeout()
    {
        var service = new FakeBlobService { Interceptor = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.") };
        var store = Fake.Store(service);

        var error = await Expect.Fails<Unit, TimeoutError>(Put(store));

        await Assert.That(error.Code).IsEqualTo("timeout");
    }

    [Test]
    public async Task Propagate_the_callers_cancellation_even_when_the_service_was_failing()
    {
        using var cts = new CancellationTokenSource();
        var service = new FakeBlobService
        {
            Interceptor = _ =>
            {
                cts.Cancel();
                return FakeBlobService.Error(HttpStatusCode.ServiceUnavailable, "ServerBusy");
            },
        };
        var store = Fake.Store(service);

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await store.PutAsync(Key, new MemoryStream([1]), WriteMode.CreateOnly, cancellationToken: cts.Token));
    }

    [Test]
    public async Task Let_an_exception_that_is_not_a_service_failure_propagate_with_its_type()
    {
        var bug = new InvalidOperationException("a bug in the transport");
        var service = new FakeBlobService { Interceptor = _ => throw bug };
        var store = Fake.Store(service);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Put(store));

        await Assert.That(thrown).IsSameReferenceAs(bug);
    }

    [Test]
    public async Task Never_turn_a_caller_stream_failure_into_a_storage_error_even_when_the_transport_also_failed()
    {
        var failure = new InvalidOperationException("the source broke");
        using var sourceFailed = new ManualResetEventSlim();
        // The staged blocks fail only once the source has failed, so both failures are in flight together.
        var service = new FakeBlobService
        {
            BeforeRespond = request => request.Operation == "PutBlock"
                ? Task.Run(() => sourceFailed.Wait(TimeSpan.FromSeconds(10)))
                : Task.CompletedTask,
            Interceptor = request => request.Operation == "PutBlock" ? throw new HttpRequestException("also down") : null,
        };
        var store = Fake.Store(service, o =>
        {
            o.BlockSize = 1024;
            o.MaxConcurrency = 4;
        });

        Exception? thrown = null;
        try
        {
            var result = await store.PutAsync(Key, new SignalsOnFailureStream(new FailingStream(2500, failure), sourceFailed), WriteMode.CreateOnly);
            thrown = new InvalidOperationException($"returned {result}");
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        await Assert.That(thrown?.ToString()).IsEqualTo(failure.ToString());
    }

    private sealed class SignalsOnFailureStream(Stream inner, ManualResetEventSlim signal) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch
            {
                signal.Set();
                throw;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken);
            }
            catch
            {
                signal.Set();
                throw;
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Test]
    public async Task Round_trip_every_error_it_produces_through_json()
    {
        var options = new System.Text.Json.JsonSerializerOptions().AddStorageErrorTypes();
        Error[] errors =
        [
            await Expect.Fails<Unit, StorageError>(Put(Scripted(HttpStatusCode.ServiceUnavailable, "ServerBusy"))),
            await Expect.Fails<Unit, ConflictError>(Put(Scripted(HttpStatusCode.Conflict, "BlobAlreadyExists"))),
            await Expect.Fails<Unit, NotFoundError>(Put(Scripted(HttpStatusCode.NotFound, "ContainerNotFound"))),
            await Expect.Fails<Unit, ForbiddenError>(Put(Scripted(HttpStatusCode.Forbidden, "AuthorizationFailure"))),
            await Expect.Fails<Unit, UnauthorizedError>(Put(Scripted(HttpStatusCode.Unauthorized, "InvalidAuthenticationInfo"))),
            await Expect.Fails<Unit, TimeoutError>(Put(Scripted(HttpStatusCode.RequestTimeout, "RequestTimeout"))),
        ];

        foreach (var error in errors)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(error, options);
            var back = System.Text.Json.JsonSerializer.Deserialize<Error>(json, options);

            await Assert.That(back).IsEqualTo(error);
        }
    }
}
