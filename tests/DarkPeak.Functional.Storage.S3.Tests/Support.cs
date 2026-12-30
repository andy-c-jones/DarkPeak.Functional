using Amazon.S3;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>A store over a <see cref="FakeS3"/> and the real SDK client, with the knobs the tests turn.</summary>
internal sealed class S3Harness : IDisposable
{
    public S3Harness(
        Action<S3ObjectStoreOptions>? configureStore = null,
        Action<FakeS3>? configureFake = null,
        Action<AmazonS3Config>? configureClient = null)
    {
        Fake = new FakeS3();
        configureFake?.Invoke(Fake);
        Client = Fake.CreateClient(configureClient);
        var options = new S3ObjectStoreOptions { Client = Client, Bucket = Fake.Bucket };
        configureStore?.Invoke(options);
        Store = new S3ObjectStore(options);
    }

    public FakeS3 Fake { get; }

    public AmazonS3Client Client { get; }

    public S3ObjectStore Store { get; }

    /// <summary>
    /// A harness whose uploads go multipart with tiny parts: anything over <paramref name="partSize"/> bytes is a
    /// multipart upload, so a few kilobytes exercise what would otherwise take tens of megabytes.
    /// </summary>
    public static S3Harness WithTinyParts(
        int partSize = 1024,
        Action<S3ObjectStoreOptions>? configureStore = null,
        Action<FakeS3>? configureFake = null) =>
        new(
            options =>
            {
                options.MinimumPartSize = 1;
                options.PartSize = partSize;
                options.SinglePutThreshold = partSize;
                configureStore?.Invoke(options);
            },
            fake =>
            {
                fake.MinPartSize = 0;
                configureFake?.Invoke(fake);
            });

    public static StorageKey Key(string value) => StorageKey.Parse(value).GetValueOrThrow();

    public static StoragePrefix Prefix(string value) => StoragePrefix.Parse(value).GetValueOrThrow();

    public void Dispose() => Client.Dispose();
}

/// <summary>A read-only, non-seekable view of a stream that counts the bytes handed out.</summary>
internal sealed class CountingStream(Stream inner) : Stream
{
    private long _bytesRead;

    public long BytesRead => Interlocked.Read(ref _bytesRead);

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
        Interlocked.Add(ref _bytesRead, read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Interlocked.Add(ref _bytesRead, read);
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

internal static class ResultAssert
{
    public static async Task<T> Ok<T>(this Task<Result<T, Error>> operation)
    {
        var result = await operation;
        return result is Success<T, Error>(var value)
            ? value
            : throw new InvalidOperationException($"Expected success, got {((Failure<T, Error>)result).Error}.");
    }

    public static async Task<TError> Fails<T, TError>(this Task<Result<T, Error>> operation)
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

    public static async Task<List<Result<ObjectInfo, Error>>> ToResultsAsync(
        this IAsyncEnumerable<Result<ObjectInfo, Error>> source, CancellationToken cancellationToken = default)
    {
        var items = new List<Result<ObjectInfo, Error>>();
        await foreach (var item in source.WithCancellation(cancellationToken))
        {
            items.Add(item);
        }

        return items;
    }

    public static IEnumerable<string> KeysOf(this IEnumerable<Result<ObjectInfo, Error>> results) =>
        results.OfType<Success<ObjectInfo, Error>>().Select(s => s.Value.Key.Value);

    public static Stream Source(byte[] data) => new NonSeekableStream(data);
}
