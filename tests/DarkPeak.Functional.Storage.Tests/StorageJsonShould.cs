using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using DarkPeak.Functional.Storage.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage.Tests;

public sealed class StorageJsonShould
{
    [Test]
    public async Task Round_trip_a_storage_error_as_its_own_type()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddStorageErrorTypes();
        var error = StorageErrors.Other("s3", "slow down", "SlowDown", 503, isTransient: true);
        var result = Result.Failure<int, Error>(error);

        var json = JsonSerializer.Serialize(result, options);

        await Assert.That(json).Contains("\"$type\":\"storage\"");
        var back = (Failure<int, Error>)JsonSerializer.Deserialize<Result<int, Error>>(json, options)!;
        var storage = (StorageError)back.Error;
        await Assert.That(storage.Provider).IsEqualTo("s3");
        await Assert.That(storage.StatusCode).IsEqualTo(503);
        await Assert.That(storage.IsTransient).IsTrue();
        await Assert.That(storage.Code).IsEqualTo("SlowDown");
    }

    [Test]
    public async Task Round_trip_the_core_errors_the_stores_map_to()
    {
        var key = StorageKey.Parse("a/b").GetValueOrThrow();
        var errors = new Error[]
        {
            StorageErrors.ObjectNotFound(key, "BlobNotFound"),
            StorageErrors.ScopeNotFound("container", "uploads", "ContainerNotFound"),
            StorageErrors.Conflict(key),
            StorageErrors.Forbidden("denied", "uploads", "AuthorizationFailure"),
            StorageErrors.Unauthorized("expired", "ExpiredToken"),
            StorageErrors.Timeout("too slow", TimeSpan.FromSeconds(5), "RequestTimeout"),
            StorageErrors.KeyBudgetExceeded(key, "too long"),
            StorageErrors.ContentLengthMismatch(10, "9 bytes"),
            StorageErrors.UnrepresentableKey("a//b", "has an empty segment"),
            StorageErrors.CreateOnlyUnsupported("local", "hard links are not supported"),
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddStorageErrorTypes();

        foreach (var error in errors)
        {
            var json = JsonSerializer.Serialize(Result.Failure<int, Error>(error), options);
            var back = (Failure<int, Error>)JsonSerializer.Deserialize<Result<int, Error>>(json, options)!;

            await Assert.That(back.Error.GetType()).IsEqualTo(error.GetType());
            await Assert.That(back.Error.Message).IsEqualTo(error.Message);
            await Assert.That(back.Error.Code).IsEqualTo(error.Code);
        }
    }
}

public sealed class ObjectStoreRegistrationShould
{
    [Test]
    public async Task Resolve_stores_by_key_and_wrap_them_with_telemetry()
    {
        var inner = new InMemoryObjectStore();
        var services = new ServiceCollection()
            .AddObjectStore("uploads", "memory", _ => inner)
            .AddObjectStore("exports", "memory", _ => new InMemoryObjectStore())
            .BuildServiceProvider();

        var uploads = services.GetRequiredKeyedService<IObjectStore>("uploads");
        var exports = services.GetRequiredKeyedService<IObjectStore>("exports");

        await Assert.That(uploads).IsNotSameReferenceAs(exports);
        await Assert.That(uploads).IsSameReferenceAs(services.GetRequiredKeyedService<IObjectStore>("uploads"));
        await Assert.That(uploads).IsNotSameReferenceAs(inner);
        await Assert.That(uploads.WithTelemetry("memory")).IsSameReferenceAs(uploads);
    }
}

[NotInParallel(nameof(StorageTelemetryShould))]
public sealed class StorageTelemetryShould
{
    private static readonly StorageKey Key = StorageKey.Parse("telemetry/object").GetValueOrThrow();

    private sealed class Capture : IDisposable
    {
        private readonly MeterListener _meters = new();
        private readonly ActivityListener _activities;
        private readonly object _gate = new();

        public List<(string Name, double Value, Dictionary<string, object?> Tags)> Measurements { get; } = [];

        public List<Activity> Activities { get; } = [];

        public Capture()
        {
            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == FunctionalTelemetry.MeterName && instrument.Name.StartsWith("darkpeak.functional.storage.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
            _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
            _meters.Start();
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name == FunctionalTelemetry.ActivitySourceName,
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

        private void Add(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
            lock (_gate)
            {
                Measurements.Add((name, value, copy));
            }
        }

        public void Dispose()
        {
            _meters.Dispose();
            _activities.Dispose();
        }
    }

    [Test]
    public async Task Record_a_span_a_duration_and_the_bytes_for_each_operation_without_the_key()
    {
        var store = new InMemoryObjectStore().WithTelemetry("memory");
        using var capture = new Capture();
        var data = ContractStreams.Bytes(5_000);

        await store.PutAsync(Key, new MemoryStream(data), WriteMode.CreateOnly);
        await store.ReadAsync(Key, async content => Result.Success<int, Error>((await ContractStreams.ReadAllAsync(content.Stream)).Length));
        await store.FindAsync(Key);
        await store.DeleteAsync(Key);
        await foreach (var _ in store.ListAsync(StoragePrefix.Root))
        {
        }

        var spans = capture.Activities.Where(a => a.OperationName.StartsWith("storage.", StringComparison.Ordinal)).Select(a => a.OperationName).ToArray();
        await Assert.That(spans).IsEquivalentTo(new[] { "storage.put", "storage.open_read", "storage.find", "storage.delete", "storage.list" });
        var durations = capture.Measurements.Where(m => m.Name == "darkpeak.functional.storage.operation.duration").ToList();
        await Assert.That(durations.Select(d => (string)d.Tags["darkpeak.functional.storage.operation"]!).Order().ToArray())
            .IsEquivalentTo(new[] { "delete", "find", "list", "open_read", "put" });
        await Assert.That(durations.All(d => (string)d.Tags["darkpeak.functional.storage.provider"]! == "memory")).IsTrue();
        await Assert.That(durations.All(d => !d.Tags.ContainsKey("error.type"))).IsTrue();
        var transferred = capture.Measurements.Where(m => m.Name == "darkpeak.functional.storage.transferred").ToList();
        await Assert.That(transferred.Single(m => (string)m.Tags["darkpeak.functional.storage.operation"]! == "put").Value).IsEqualTo(5_000);
        await Assert.That(transferred.Single(m => (string)m.Tags["darkpeak.functional.storage.operation"]! == "read").Value).IsEqualTo(5_000);
        var everything = capture.Activities.SelectMany(a => a.Tags).Concat(capture.Measurements.SelectMany(m => m.Tags.Select(t => KeyValuePair.Create(t.Key, t.Value?.ToString()))));
        await Assert.That(everything.Any(t => t.Value?.Contains("telemetry/object") == true)).IsFalse();
    }

    [Test]
    public async Task Tag_failures_with_the_error_type_and_set_the_span_status_only_for_real_errors()
    {
        var store = new InMemoryObjectStore().WithTelemetry("memory");
        await store.PutAsync(Key, new MemoryStream([1]), WriteMode.CreateOnly);
        using var capture = new Capture();

        await store.PutAsync(Key, new MemoryStream([2]), WriteMode.CreateOnly);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.FindAsync(Key, cts.Token));

        var conflict = capture.Activities.Single(a => a.OperationName == "storage.put");
        await Assert.That(conflict.GetTagItem("error.type")).IsEqualTo(nameof(ConflictError));
        await Assert.That(conflict.Status).IsEqualTo(ActivityStatusCode.Error);
        var cancelled = capture.Activities.Single(a => a.OperationName == "storage.find");
        await Assert.That(cancelled.GetTagItem("error.type")).IsEqualTo(nameof(OperationCanceledException));
        await Assert.That(cancelled.Status).IsEqualTo(ActivityStatusCode.Unset);
    }

    [Test]
    public async Task Hand_calls_straight_through_while_nothing_listens()
    {
        var inner = new InMemoryObjectStore();
        var store = inner.WithTelemetry("memory");
        var source = new NonSeekableStream(ContractStreams.Bytes(10));

        await store.PutAsync(Key, source, WriteMode.CreateOnly);
        var content = (Success<ObjectContent, Error>)await store.OpenReadAsync(Key);
        await content.Value.DisposeAsync();

        await Assert.That(source.IsDisposed).IsFalse();
        await Assert.That((await inner.FindAsync(Key)).GetValueOrThrow().IsSome).IsTrue();
    }
}
