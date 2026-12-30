using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// Builds clients and stores that talk to a <see cref="FakeBlobService"/> through the real SDK pipeline.
/// </summary>
internal static class Fake
{
    /// <summary>
    /// A container client wired to <paramref name="service"/>. Retries are off unless asked for, so a scripted failure
    /// is seen once and a test never waits; when on, they have no delay.
    /// </summary>
    public static BlobContainerClient Container(FakeBlobService service, int maxRetries = 0)
    {
        var options = new BlobClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(service, disposeHandler: false)),
        };
        options.Retry.MaxRetries = maxRetries;
        options.Retry.Mode = RetryMode.Fixed;
        options.Retry.Delay = TimeSpan.Zero;
        return new BlobContainerClient(FakeBlobService.ContainerUri, options);
    }

    public static AzureBlobObjectStore Store(
        FakeBlobService service, Action<AzureBlobObjectStoreOptions>? configure = null, int maxRetries = 0)
    {
        var options = new AzureBlobObjectStoreOptions();
        configure?.Invoke(options);
        return new AzureBlobObjectStore(Container(service, maxRetries), options);
    }

    public static StorageKey Key(string value) => StorageKey.Parse(value).GetValueOrThrow();

    public static StoragePrefix Prefix(string value) => StoragePrefix.Parse(value).GetValueOrThrow();
}

/// <summary>
/// Reads a result as a test expects it, and fails the test with what it got instead.
/// </summary>
internal static class Expect
{
    public static async Task<T> Ok<T>(Task<Result<T, Error>> operation)
    {
        var result = await operation;
        return result is Success<T, Error>(var value)
            ? value
            : throw new InvalidOperationException($"Expected success, got {((Failure<T, Error>)result).Error}.");
    }

    public static async Task<TError> Fails<T, TError>(Task<Result<T, Error>> operation)
        where TError : Error
    {
        var result = await operation;
        return result switch
        {
            Failure<T, Error>(TError error) => error,
            Failure<T, Error>(var other) => throw new InvalidOperationException($"Expected {typeof(TError).Name}, got {other}."),
            _ => throw new InvalidOperationException($"Expected {typeof(TError).Name}, got success."),
        };
    }

    public static async Task<List<Result<ObjectInfo, Error>>> Listed(IObjectStore store, StoragePrefix prefix)
    {
        var items = new List<Result<ObjectInfo, Error>>();
        await foreach (var item in store.ListAsync(prefix))
        {
            items.Add(item);
        }

        return items;
    }

    public static string[] Keys(IEnumerable<Result<ObjectInfo, Error>> listed) =>
        [.. listed.OfType<Success<ObjectInfo, Error>>().Select(s => s.Value.Key.Value).Order(StringComparer.Ordinal)];
}

/// <summary>
/// Counts what a source produced, so a test can see how far ahead of the upload the store read.
/// </summary>
internal sealed class CountingStream(Stream inner) : Stream
{
    private long _read;

    public long BytesRead => Interlocked.Read(ref _read);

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

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Interlocked.Add(ref _read, read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Interlocked.Add(ref _read, read);
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
