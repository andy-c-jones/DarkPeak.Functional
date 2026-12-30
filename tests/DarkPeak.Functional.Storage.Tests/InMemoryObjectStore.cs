using System.Collections.Concurrent;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.Tests;

/// <summary>
/// A small in-memory store written the way a provider is meant to be: it reads through <see cref="UploadSource"/>,
/// maps its own failures to <see cref="StorageError"/>s and publishes only at the end. It exists to prove the
/// contract suite itself, and doubles as a reference for provider authors.
/// </summary>
internal sealed class InMemoryObjectStore : IObjectStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (byte[] Bytes, DateTimeOffset Modified)> _objects = new(StringComparer.Ordinal);

    public async Task<Result<Unit, Error>> PutAsync(
        StorageKey key, Stream content, WriteMode mode, long? contentLength = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = new UploadSource(content, contentLength, cancellationToken);
        byte[] bytes;
        try
        {
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (source.VerifyComplete() is { } mismatch)
            {
                return Result.Failure<Unit, Error>(mismatch);
            }

            bytes = buffer.ToArray();
        }
        catch (Exception ex)
        {
            source.ThrowIfSourceFailed();
            if (source.LengthError is { } error)
            {
                return Result.Failure<Unit, Error>(error);
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            return Result.Failure<Unit, Error>(StorageErrors.Other("memory", ex.Message, isTransient: false));
        }

        lock (_gate)
        {
            if (mode == WriteMode.CreateOnly && _objects.ContainsKey(key.Value))
            {
                return Result.Failure<Unit, Error>(StorageErrors.Conflict(key));
            }

            _objects[key.Value] = (bytes, DateTimeOffset.UtcNow);
        }

        return Result.Success<Unit, Error>(Unit.Value);
    }

    public Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (byte[] Bytes, DateTimeOffset Modified) entry;
        lock (_gate)
        {
            if (!_objects.TryGetValue(key.Value, out entry))
            {
                return Task.FromResult(Result.Failure<ObjectContent, Error>(StorageErrors.ObjectNotFound(key)));
            }
        }

        var info = new ObjectInfo(key, entry.Bytes.Length, entry.Modified);
        var stream = new StorageReadStream(new MemoryStream(entry.Bytes, writable: false), _ => null);
        return Task.FromResult(Result.Success<ObjectContent, Error>(new ObjectContent(info, stream)));
    }

    public Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Option<ObjectInfo> found = _objects.TryGetValue(key.Value, out var entry)
                ? Option.Some(new ObjectInfo(key, entry.Bytes.Length, entry.Modified))
                : Option.None<ObjectInfo>();
            return Task.FromResult(Result.Success<Option<ObjectInfo>, Error>(found));
        }
    }

    public Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _objects.Remove(key.Value);
        }

        return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
    }

    public async IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(
        StoragePrefix prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<KeyValuePair<string, (byte[] Bytes, DateTimeOffset Modified)>> snapshot;
        lock (_gate)
        {
            snapshot = _objects.Where(pair => pair.Key.StartsWith(prefix.Value, StringComparison.Ordinal)).ToList();
        }

        foreach (var pair in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return StorageNaming.FromProviderName(StoragePrefix.Root, pair.Key)
                .Map(key => new ObjectInfo(key, pair.Value.Bytes.Length, pair.Value.Modified));
        }
    }
}

[InheritsTests]
public sealed class InMemoryObjectStoreContractShould : ObjectStoreContract
{
    private static readonly InMemoryObjectStore Store = new();

    protected override StorageContractProfile Profile => new() { IsolatedRoot = true };

    protected override ValueTask<IObjectStore> GetStoreAsync() => ValueTask.FromResult<IObjectStore>(Store);
}
