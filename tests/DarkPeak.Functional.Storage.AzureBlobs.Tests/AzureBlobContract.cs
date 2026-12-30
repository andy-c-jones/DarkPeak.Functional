using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// The shared object store contract plus what only Azure Blob Storage does (snapshots, a missing container, a base
/// prefix, the single-request boundary). A derived class supplies the container: the fake service, the Azurite
/// emulator or a real account.
/// </summary>
[InheritsTests]
public abstract class AzureBlobContract : ObjectStoreContract
{
    /// <summary>
    /// Forces listings to span several service pages. The service maximum (5,000) is above the shared suite's default
    /// of 1,100 keys, so the default page size would never page.
    /// </summary>
    protected const int ListPageSize = 100;

    /// <summary>Enough keys for <see cref="ListPageSize"/> to give three pages.</summary>
    protected const int ListPageKeys = 250;

    /// <summary>Gets whether the container is dedicated, so listing the root may be asserted.</summary>
    protected virtual bool IsolatedContainer => false;

    protected override StorageContractProfile Profile => new() { IsolatedRoot = IsolatedContainer, ListPageKeys = ListPageKeys };

    /// <summary>Gets the container the store writes to. A fixture that cannot run skips the test from here.</summary>
    protected abstract ValueTask<BlobContainerClient> GetContainerAsync();

    /// <summary>Gets a client for a container that does not exist, or null when the fixture cannot make one.</summary>
    protected virtual ValueTask<BlobContainerClient?> GetMissingContainerAsync() =>
        ValueTask.FromResult<BlobContainerClient?>(null);

    protected override async ValueTask<IObjectStore> GetStoreAsync() => CreateStore(await GetContainerAsync());

    private static AzureBlobObjectStore CreateStore(BlobContainerClient container, StoragePrefix? basePrefix = null) =>
        new(container, new AzureBlobObjectStoreOptions { ListPageSize = ListPageSize, BasePrefix = basePrefix ?? StoragePrefix.Root });

    private static async Task<byte[]> ReadAsync(IObjectStore store, StorageKey key) =>
        await Ok(store.ReadAsync(key, async content =>
            Result.Success<byte[], Error>(await ContractStreams.ReadAllAsync(content.Stream))));

    [Test]
    public async Task Azure_refuse_to_delete_an_object_that_has_snapshots_and_leave_it_in_place()
    {
        var container = await GetContainerAsync();
        var store = CreateStore(container);
        var key = Key("snapshotted");
        var data = ContractStreams.Bytes(100);
        await Ok(store.PutAsync(key, new MemoryStream(data), WriteMode.CreateOnly));
        var blob = container.GetBlobClient(key.Value);
        await blob.CreateSnapshotAsync();

        try
        {
            var error = await Fails<Unit, ConflictError>(store.DeleteAsync(key));

            await Assert.That(error.Code).IsEqualTo("SnapshotsPresent");
            await Assert.That(error.ConflictingResource).IsEqualTo(key.Value);
            await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(data);
        }
        finally
        {
            await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
        }
    }

    [Test]
    public async Task Azure_keep_the_snapshots_when_an_object_is_replaced()
    {
        var container = await GetContainerAsync();
        var store = CreateStore(container);
        var key = Key("replaced");
        var before = ContractStreams.Bytes(100, seed: 1);
        var after = ContractStreams.Bytes(40, seed: 2);
        await Ok(store.PutAsync(key, new MemoryStream(before), WriteMode.CreateOnly));
        var blob = container.GetBlobClient(key.Value);
        var snapshot = (await blob.CreateSnapshotAsync()).Value.Snapshot;

        try
        {
            await Ok(store.PutAsync(key, new MemoryStream(after), WriteMode.Replace));

            await Assert.That(await ReadAsync(store, key)).IsEquivalentTo(after);
            var kept = await blob.WithSnapshot(snapshot).DownloadContentAsync();
            await Assert.That(kept.Value.Content.ToArray()).IsEquivalentTo(before);
        }
        finally
        {
            await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
        }
    }

    [Test]
    public async Task Azure_keep_two_base_prefixes_in_one_container_apart()
    {
        var container = await GetContainerAsync();
        var one = CreateStore(container, StoragePrefix.Parse(TestPrefix.Value + "tenant-one/").GetValueOrThrow());
        var two = CreateStore(container, StoragePrefix.Parse(TestPrefix.Value + "tenant-two/").GetValueOrThrow());
        var key = StorageKey.Parse("shared/name").GetValueOrThrow();
        var first = ContractStreams.Bytes(10, seed: 1);
        var second = ContractStreams.Bytes(20, seed: 2);

        await Ok(one.PutAsync(key, new MemoryStream(first), WriteMode.CreateOnly));
        await Ok(two.PutAsync(key, new MemoryStream(second), WriteMode.CreateOnly));

        await Assert.That(await ReadAsync(one, key)).IsEquivalentTo(first);
        await Assert.That(await ReadAsync(two, key)).IsEquivalentTo(second);
        var listed = new List<string>();
        await foreach (var item in one.ListAsync(StoragePrefix.Root))
        {
            listed.Add(item is Success<ObjectInfo, Error>(var info) ? info.Key.Value : throw new InvalidOperationException($"{item}"));
        }

        await Assert.That(listed.ToArray()).IsEquivalentTo(new[] { "shared/name" });
        await Assert.That((await container.GetBlobClient(TestPrefix.Value + "tenant-two/shared/name").ExistsAsync()).Value).IsTrue();
    }

    [Test]
    public async Task Azure_report_a_missing_container_as_a_missing_scope_for_every_operation()
    {
        var missing = await GetMissingContainerAsync();
        if (missing is null)
        {
            Skip.Test("This fixture cannot address a container that does not exist.");
            return;
        }

        var store = CreateStore(missing);
        var key = Key("object");

        var errors = new[]
        {
            await Fails<Unit, NotFoundError>(store.PutAsync(key, new MemoryStream([1]), WriteMode.CreateOnly)),
            await Fails<ObjectContent, NotFoundError>(store.OpenReadAsync(key)),
            await Fails<Option<ObjectInfo>, NotFoundError>(store.FindAsync(key)),
            await Fails<Unit, NotFoundError>(store.DeleteAsync(key)),
        };
        var listed = new List<Result<ObjectInfo, Error>>();
        await foreach (var item in store.ListAsync(StoragePrefix.Root))
        {
            listed.Add(item);
        }

        foreach (var error in errors)
        {
            await Assert.That(error.ResourceType).IsEqualTo("container");
            await Assert.That(error.ResourceId).IsEqualTo(missing.Name);
            await Assert.That(error.Code).IsEqualTo("ContainerNotFound");
        }

        var failure = await Assert.That(listed).HasSingleItem();
        await Assert.That(failure is Failure<ObjectInfo, Error>(NotFoundError { ResourceType: "container" })).IsTrue();
    }

    // The store sends one Put Blob up to the block size and stages blocks beyond it, so both sides of the boundary
    // have to round trip against the real service.
    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(1)]
    public async Task Azure_round_trip_objects_on_either_side_of_the_single_request_boundary(int offsetFromBlockSize)
    {
        var store = await GetStoreAsync();
        var length = (long)new AzureBlobObjectStoreOptions().BlockSize + offsetFromBlockSize;
        var key = Key($"boundary-{length}");

        await Ok(store.PutAsync(key, new PatternStream(length), WriteMode.CreateOnly));

        await Assert.That((await Ok(store.FindAsync(key))).GetValueOrThrow().Length).IsEqualTo(length);
        var hash = await Ok(store.ReadAsync(key, async content =>
            Result.Success<string, Error>(await ContractStreams.HashAsync(content.Stream))));
        await Assert.That(hash).IsEqualTo(await PatternStream.HashOfAsync(length));
    }
}
