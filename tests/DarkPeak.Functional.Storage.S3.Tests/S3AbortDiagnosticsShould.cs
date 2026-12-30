using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

// The abort failure counter and span event are process-wide, so every test that makes an abort fail lives here and the
// tests run one at a time.
[NotInParallel(nameof(S3AbortDiagnosticsShould))]
public sealed class S3AbortDiagnosticsShould
{
    private const string CounterName = "darkpeak.functional.storage.multipart.abort.failures";
    private const string EventName = "storage.multipart_abort_failed";
    private const string ProviderTag = "darkpeak.functional.storage.provider";
    private const string ForeignSourceName = "DarkPeak.Functional.Storage.S3.Tests.Foreign";

    private static readonly ActivitySource Foreign = new(ForeignSourceName);

    private sealed class Capture : IDisposable
    {
        private readonly MeterListener _meters = new();
        private readonly ActivityListener _activities;
        private readonly object _gate = new();

        public List<(long Value, Dictionary<string, object?> Tags)> Failures { get; } = [];

        public List<Activity> Activities { get; } = [];

        public Capture()
        {
            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == FunctionalTelemetry.MeterName && instrument.Name == CounterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _meters.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var copy = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
                lock (_gate)
                {
                    Failures.Add((value, copy));
                }
            });
            _meters.Start();
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name is FunctionalTelemetry.ActivitySourceName or ForeignSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (_gate)
                    {
                        Activities.Add(activity);
                    }
                },
            };
            ActivitySource.AddActivityListener(_activities);
        }

        // The events about a failed abort, wherever they were recorded.
        public List<ActivityEvent> AbortEvents() =>
            [.. Activities.SelectMany(a => a.Events).Where(e => e.Name == EventName)];

        public void Dispose()
        {
            _meters.Dispose();
            _activities.Dispose();
        }
    }

    private static S3Harness FailingAbortHarness(HttpStatusCode status, string code, Action<S3ObjectStoreOptions>? configure = null)
    {
        var harness = S3Harness.WithTinyParts(partSize: 1024, configureStore: configure);
        harness.Fake.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Operation == FakeOperation.AbortMultipart
                ? FakeS3.ErrorResponse(status, code, "Refused for fake-bucket/stuck/key in upload-1")
                : null);
        return harness;
    }

    private static string[] Values(IEnumerable<KeyValuePair<string, object?>> tags) =>
        [.. tags.Select(t => Convert.ToString(t.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)];

    [Test]
    [Arguments(HttpStatusCode.Forbidden, "AccessDenied", nameof(ForbiddenError))]
    [Arguments(HttpStatusCode.ServiceUnavailable, "SlowDown", nameof(StorageError))]
    public async Task Keep_the_original_failure_and_report_an_abort_that_fails(HttpStatusCode status, string code, string errorType)
    {
        using var h = FailingAbortHarness(status, code);
        var store = h.Store.WithTelemetry("s3");
        var failure = new InvalidOperationException("the source broke");
        using var capture = new Capture();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(S3Harness.Key("stuck/key"), new FailingStream(5_000, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(h.Fake.Operations[^1]).IsEqualTo("AbortMultipart");
        await Assert.That(h.Fake.OpenUploads.Count).IsEqualTo(1);

        var (value, counterTags) = capture.Failures.Single();
        await Assert.That(value).IsEqualTo(1L);
        await Assert.That(counterTags.Count).IsEqualTo(2);
        await Assert.That(counterTags[ProviderTag]).IsEqualTo("s3");
        await Assert.That(counterTags["error.type"]).IsEqualTo(errorType);

        var span = capture.Activities.Single(a => a.OperationName == "storage.put" && a.Events.Any(e => e.Name == EventName));
        var abortEvent = span.Events.Single(e => e.Name == EventName);
        var eventTags = abortEvent.Tags.ToDictionary(t => t.Key, t => t.Value);
        await Assert.That(eventTags.Count).IsEqualTo(4);
        await Assert.That(eventTags[ProviderTag]).IsEqualTo("s3");
        await Assert.That(eventTags["error.type"]).IsEqualTo(errorType);
        await Assert.That(eventTags["http.response.status_code"]).IsEqualTo((int)status);
        await Assert.That(eventTags["darkpeak.functional.storage.provider_code"]).IsEqualTo(code);

        // Neither the key, the bucket, the upload id nor the service's message is recorded.
        var recorded = string.Join('|', Values(counterTags).Concat(Values(abortEvent.Tags)));
        await Assert.That(recorded).DoesNotContain("stuck");
        await Assert.That(recorded).DoesNotContain("fake-bucket");
        await Assert.That(recorded).DoesNotContain("upload-");
        await Assert.That(recorded).DoesNotContain("Refused");
    }

    [Test]
    public async Task Report_an_abort_that_runs_out_of_time_as_a_timeout()
    {
        using var h = S3Harness.WithTinyParts(
            partSize: 1024,
            configureStore: o => o.AbortTimeout = TimeSpan.FromMilliseconds(100));
        h.Fake.Intercept = async (request, cancellationToken) =>
        {
            if (request.Operation == FakeOperation.AbortMultipart)
            {
                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            }

            return null;
        };
        var failure = new InvalidOperationException("the source broke");
        using var capture = new Capture();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await h.Store.PutAsync(S3Harness.Key("slow"), new FailingStream(5_000, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        var (_, tags) = capture.Failures.Single();
        await Assert.That(tags["error.type"]).IsEqualTo(nameof(TimeoutError));
    }

    [Test]
    public async Task Return_the_length_error_and_report_an_abort_that_fails_after_it()
    {
        using var h = FailingAbortHarness(HttpStatusCode.Forbidden, "AccessDenied");
        using var capture = new Capture();

        var error = await h.Store.PutAsync(
            S3Harness.Key("short"), ResultAssert.Source(ContractStreams.Bytes(3_000)), WriteMode.CreateOnly, 5_000)
            .Fails<Unit, ValidationError>();

        await Assert.That(error.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(h.Fake.Operations).DoesNotContain("CompleteMultipart");
        await Assert.That(capture.Failures.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Keep_the_cancellation_and_report_an_abort_that_fails_after_it()
    {
        using var h = FailingAbortHarness(HttpStatusCode.Forbidden, "AccessDenied");
        using var cts = new CancellationTokenSource();
        var partSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refuse = h.Fake.Intercept!;
        h.Fake.Intercept = (request, cancellationToken) =>
        {
            if (request.Operation == FakeOperation.UploadPart)
            {
                partSeen.TrySetResult();
            }

            return refuse(request, cancellationToken);
        };
        using var capture = new Capture();

        var put = h.Store.PutAsync(
            S3Harness.Key("cancelled"), new EndlessStream(signalAfterBytes: 1), WriteMode.CreateOnly, cancellationToken: cts.Token);
        await partSeen.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await put);
        await Assert.That(capture.Failures.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Stay_silent_when_the_abort_succeeds()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var store = h.Store.WithTelemetry("s3");
        using var capture = new Capture();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(S3Harness.Key("tidy"), new FailingStream(5_000, new InvalidOperationException("the source broke")), WriteMode.CreateOnly));

        await Assert.That(h.Fake.OpenUploads).IsEmpty();
        await Assert.That(capture.Failures).IsEmpty();
        await Assert.That(capture.AbortEvents()).IsEmpty();
    }

    [Test]
    public async Task Stay_silent_when_the_upload_is_already_gone()
    {
        using var h = FailingAbortHarness(HttpStatusCode.NotFound, "NoSuchUpload");
        var store = h.Store.WithTelemetry("s3");
        var failure = new InvalidOperationException("the source broke");
        using var capture = new Capture();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(S3Harness.Key("gone"), new FailingStream(5_000, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(h.Fake.Operations[^1]).IsEqualTo("AbortMultipart");
        await Assert.That(capture.Failures).IsEmpty();
        await Assert.That(capture.AbortEvents()).IsEmpty();
    }

    [Test]
    public async Task Count_the_failure_without_touching_a_span_that_is_not_from_this_library()
    {
        using var h = FailingAbortHarness(HttpStatusCode.Forbidden, "AccessDenied");
        using var capture = new Capture();
        var failure = new InvalidOperationException("the source broke");

        using (var foreign = Foreign.StartActivity("foreign"))
        {
            await Assert.That(foreign).IsNotNull();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await h.Store.PutAsync(S3Harness.Key("plain"), new FailingStream(5_000, failure), WriteMode.CreateOnly));
        }

        await Assert.That(capture.Failures.Count).IsEqualTo(1);
        await Assert.That(capture.Activities.Single(a => a.OperationName == "foreign").Events).IsEmpty();
    }
}
