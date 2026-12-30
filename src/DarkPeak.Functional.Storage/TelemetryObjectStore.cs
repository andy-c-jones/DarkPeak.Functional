using System.Diagnostics;
using System.Runtime.CompilerServices;
using DarkPeak.Functional.Extensions;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// Extension methods that add telemetry to an <see cref="IObjectStore"/>.
/// </summary>
public static class ObjectStoreTelemetryExtensions
{
    /// <summary>
    /// Wraps the store so every operation emits a <c>storage.&lt;operation&gt;</c> span and a duration measurement, and
    /// the bytes written and read are counted. Everything is emitted through the <c>DarkPeak.Functional</c> activity
    /// source and meter, so <c>WithDarkPeakFunctional()</c> from the OpenTelemetry package already subscribes to it.
    /// Keys are never recorded. While nothing listens, the wrapper hands every call straight to the store.
    /// </summary>
    /// <param name="store">The store to observe.</param>
    /// <param name="provider">The provider name recorded in the <c>darkpeak.functional.storage.provider</c> tag, such as <c>local</c>.</param>
    /// <returns>The wrapped store.</returns>
    public static IObjectStore WithTelemetry(this IObjectStore store, string provider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        return store is TelemetryObjectStore ? store : new TelemetryObjectStore(store, provider);
    }
}

internal sealed class TelemetryObjectStore(IObjectStore inner, string provider) : IObjectStore
{
    public Task<Result<Unit, Error>> PutAsync(
        StorageKey key, Stream content, WriteMode mode, long? contentLength = null, CancellationToken cancellationToken = default) =>
        StorageTelemetry.IsObserved
            ? PutObservedAsync(key, content, mode, contentLength, cancellationToken)
            : inner.PutAsync(key, content, mode, contentLength, cancellationToken);

    public Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default) =>
        StorageTelemetry.IsObserved
            ? OpenReadObservedAsync(key, cancellationToken)
            : inner.OpenReadAsync(key, cancellationToken);

    public Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default) =>
        StorageTelemetry.IsObserved
            ? MeasureAsync("find", () => inner.FindAsync(key, cancellationToken))
            : inner.FindAsync(key, cancellationToken);

    public Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default) =>
        StorageTelemetry.IsObserved
            ? MeasureAsync("delete", () => inner.DeleteAsync(key, cancellationToken))
            : inner.DeleteAsync(key, cancellationToken);

    public IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(StoragePrefix prefix, CancellationToken cancellationToken = default) =>
        StorageTelemetry.IsObserved
            ? ListObservedAsync(prefix, cancellationToken)
            : inner.ListAsync(prefix, cancellationToken);

    private async Task<Result<Unit, Error>> PutObservedAsync(
        StorageKey key, Stream content, WriteMode mode, long? contentLength, CancellationToken cancellationToken)
    {
        var counting = StorageTelemetry.Transferred.Enabled ? new CountingStream(content) : null;
        try
        {
            return await MeasureAsync("put", () => inner.PutAsync(key, counting ?? content, mode, contentLength, cancellationToken))
                .ConfigureAwait(false);
        }
        finally
        {
            if (counting is not null)
            {
                RecordTransferred("put", counting.BytesRead);
            }
        }
    }

    private async Task<Result<ObjectContent, Error>> OpenReadObservedAsync(StorageKey key, CancellationToken cancellationToken)
    {
        var result = await MeasureAsync("open_read", () => inner.OpenReadAsync(key, cancellationToken)).ConfigureAwait(false);
        if (result is not Success<ObjectContent, Error>(var content) || !StorageTelemetry.Transferred.Enabled)
        {
            return result;
        }

        var counting = new CountingStream(content.Stream, bytes => RecordTransferred("read", bytes));
        return Result.Success<ObjectContent, Error>(new ObjectContent(content.Info, counting, content));
    }

    private async IAsyncEnumerable<Result<ObjectInfo, Error>> ListObservedAsync(
        StoragePrefix prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var activity = Start("list");
        var started = Stopwatch.GetTimestamp();
        string? errorType = null;
        var enumerator = inner.ListAsync(prefix, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                Result<ObjectInfo, Error> item;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    item = enumerator.Current;
                }
                catch (Exception ex)
                {
                    errorType = RecordException(activity, ex);
                    throw;
                }

                if (item is Failure<ObjectInfo, Error>(var error))
                {
                    activity.RecordError(error);
                    errorType = error.GetType().Name;
                }

                yield return item;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            RecordDuration("list", started, errorType);
        }
    }

    private async Task<Result<T, Error>> MeasureAsync<T>(string operation, Func<Task<Result<T, Error>>> run)
    {
        using var activity = Start(operation);
        var started = Stopwatch.GetTimestamp();
        string? errorType = null;
        try
        {
            var result = await run().ConfigureAwait(false);
            if (result is Failure<T, Error>(var error))
            {
                activity.RecordError(error);
                errorType = error.GetType().Name;
            }

            return result;
        }
        catch (Exception ex)
        {
            errorType = RecordException(activity, ex);
            throw;
        }
        finally
        {
            RecordDuration(operation, started, errorType);
        }
    }

    private Activity? Start(string operation)
    {
        var activity = StorageTelemetry.Source.StartActivity("storage." + operation, ActivityKind.Client);
        if (activity is not null)
        {
            activity.SetTag(StorageTelemetry.OperationTag, operation);
            activity.SetTag(StorageTelemetry.ProviderTag, provider);
        }

        return activity;
    }

    // Caller cancellation is not a failure of the store: tag it, leave the status unset and let it propagate.
    private static string RecordException(Activity? activity, Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            activity?.SetTag(StorageTelemetry.ErrorTypeTag, nameof(OperationCanceledException));
            return nameof(OperationCanceledException);
        }

        var type = exception.GetType().FullName ?? exception.GetType().Name;
        activity?.SetStatus(ActivityStatusCode.Error);
        activity?.SetTag(StorageTelemetry.ErrorTypeTag, type);
        return type;
    }

    private void RecordDuration(string operation, long started, string? errorType)
    {
        if (!StorageTelemetry.OperationDuration.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { StorageTelemetry.OperationTag, operation },
            { StorageTelemetry.ProviderTag, provider },
        };
        if (errorType is not null)
        {
            tags.Add(StorageTelemetry.ErrorTypeTag, errorType);
        }

        StorageTelemetry.OperationDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
    }

    private void RecordTransferred(string operation, long bytes)
    {
        if (bytes > 0 && StorageTelemetry.Transferred.Enabled)
        {
            StorageTelemetry.Transferred.Add(
                bytes,
                new KeyValuePair<string, object?>(StorageTelemetry.OperationTag, operation),
                new KeyValuePair<string, object?>(StorageTelemetry.ProviderTag, provider));
        }
    }
}

/// <summary>
/// A pass-through read stream that counts the bytes read through it. It keeps the wrapped stream's seekability and
/// does not dispose it unless it is given an <c>onClose</c> callback, which marks the wrapper as the owner.
/// </summary>
internal sealed class CountingStream : Stream
{
    private readonly Stream _inner;
    private readonly Action<long>? _onClose;
    private long _count;
    private int _closed;

    internal CountingStream(Stream inner, Action<long>? onClose = null)
    {
        _inner = inner;
        _onClose = onClose;
    }

    internal long BytesRead => Interlocked.Read(ref _count);

    public override bool CanRead => _inner.CanRead;

    public override bool CanSeek => _inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        Interlocked.Add(ref _count, read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _count, read);
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _onClose is not null)
        {
            _inner.Dispose();
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _onClose(BytesRead);
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_onClose is not null)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _onClose(BytesRead);
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
