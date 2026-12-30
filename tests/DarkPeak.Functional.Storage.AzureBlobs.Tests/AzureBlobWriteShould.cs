using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// What the store sends to the service when it writes, seen through the real SDK against a fake service. These are
/// the guarantees an emulator cannot show: which request carries the create-only condition, and that no commit
/// request is ever sent for a write that must not publish.
/// </summary>
public class AzureBlobWriteShould
{
    private const int Block = 1024;

    private static AzureBlobObjectStore SmallBlocks(FakeBlobService service, int concurrency = 2) =>
        Fake.Store(service, o =>
        {
            o.BlockSize = Block;
            o.MaxConcurrency = concurrency;
        });

    [Test]
    public async Task Send_if_none_match_with_the_single_put_blob_for_a_small_create_only_write()
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service);

        await Expect.Ok(store.PutAsync(Fake.Key("a/small"), new MemoryStream(ContractStreams.Bytes(500)), WriteMode.CreateOnly));

        var put = await Assert.That(service.Writes).HasSingleItem();
        await Assert.That(put!.Operation).IsEqualTo("PutBlob");
        await Assert.That(put.Header("If-None-Match")).IsEqualTo("*");
        await Assert.That(put.BlobName).IsEqualTo("a/small");
    }

    [Test]
    public async Task Send_if_none_match_only_with_the_block_list_when_the_object_is_staged_in_blocks()
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        var data = ContractStreams.Bytes(5 * Block + 100);

        await Expect.Ok(store.PutAsync(Fake.Key("a/large"), new NonSeekableStream(data), WriteMode.CreateOnly));

        var blocks = service.Requests.Where(r => r.Operation == "PutBlock").ToList();
        var commit = await Assert.That(service.Commits).HasSingleItem();
        await Assert.That(blocks.Count).IsEqualTo(6);
        await Assert.That(blocks.All(b => b.Header("If-None-Match") is null)).IsTrue();
        await Assert.That(commit!.Operation).IsEqualTo("PutBlockList");
        await Assert.That(commit.Header("If-None-Match")).IsEqualTo("*");
        await Assert.That(service.Read("a/large")).IsEquivalentTo(data);
    }

    [Test]
    [Arguments(500)]
    [Arguments(5 * Block + 100)]
    public async Task Send_no_conditions_for_a_replace_write(int length)
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);

        await Expect.Ok(store.PutAsync(Fake.Key("a/replaced"), new NonSeekableStream(ContractStreams.Bytes(length)), WriteMode.Replace));

        await Assert.That(service.Requests.Any(r => r.Header("If-None-Match") is not null || r.Header("If-Match") is not null)).IsFalse();
        await Assert.That(service.Read("a/replaced")!.Length).IsEqualTo(length);
    }

    [Test]
    [Arguments(500)]
    [Arguments(5 * Block + 100)]
    public async Task Report_a_lost_create_only_race_as_a_conflict_and_leave_the_winner_in_place(int length)
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        var winner = ContractStreams.Bytes(77, seed: 9);
        service.Seed("a/taken", winner);

        var error = await Expect.Fails<Unit, ConflictError>(
            store.PutAsync(Fake.Key("a/taken"), new NonSeekableStream(ContractStreams.Bytes(length)), WriteMode.CreateOnly));

        await Assert.That(error.Code).IsEqualTo("BlobAlreadyExists");
        await Assert.That(error.ConflictingResource).IsEqualTo("a/taken");
        await Assert.That(service.Read("a/taken")).IsEquivalentTo(winner);
    }

    [Test]
    [Arguments(100)]
    [Arguments(5 * Block)]
    public async Task Never_send_a_commit_when_the_source_fails(int bytesBeforeFailure)
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        var failure = new InvalidOperationException("the source broke");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(Fake.Key("a/broken"), new FailingStream(bytesBeforeFailure, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(service.Commits).IsEmpty();
        await Assert.That(service.Names()).IsEmpty();
    }

    [Test]
    [Arguments(5000L, 1000, 1024)]
    [Arguments(1000L, 5000, 1024)]
    [Arguments(5000L, 4000, 1024)]
    [Arguments(4000L, 5000, 1024)]
    [Arguments(2048L, 2049, 1024)]
    [Arguments(2048L, 2047, 1024)]
    [Arguments(500L, 499, 1024)]
    [Arguments(500L, 501, 1024)]
    [Arguments(1L, 0, 1024)]
    [Arguments(0L, 1, 1024)]
    [Arguments(0L, 10, 1024)]
    public async Task Never_send_a_commit_when_the_source_does_not_match_the_declared_length(long declared, int actual, int block)
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service, o => o.BlockSize = block);

        var error = await Expect.Fails<Unit, ValidationError>(
            store.PutAsync(Fake.Key("a/wrong"), new NonSeekableStream(ContractStreams.Bytes(actual)), WriteMode.CreateOnly, declared));

        await Assert.That(error.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(service.Commits).IsEmpty();
        await Assert.That(service.Names()).IsEmpty();
    }

    [Test]
    public async Task Send_nothing_at_all_for_a_declared_length_of_zero_when_the_source_has_bytes()
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service);

        await Expect.Fails<Unit, ValidationError>(
            store.PutAsync(Fake.Key("a/zero"), new NonSeekableStream(ContractStreams.Bytes(10)), WriteMode.Replace, contentLength: 0));

        await Assert.That(service.Requests).IsEmpty();
    }

    [Test]
    public async Task Commit_an_empty_object_for_a_declared_length_of_zero_when_the_source_is_empty()
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service);

        await Expect.Ok(store.PutAsync(Fake.Key("a/empty"), new NonSeekableStream([]), WriteMode.CreateOnly, contentLength: 0));

        var commit = await Assert.That(service.Commits).HasSingleItem();
        await Assert.That(commit!.BodyLength).IsEqualTo(0L);
        await Assert.That(service.Read("a/empty")).IsEmpty();
    }

    [Test]
    [Arguments(0, false, 0)]
    [Arguments(Block - 1, false, 0)]
    [Arguments(Block, false, 0)]
    [Arguments(Block + 1, false, 2)]
    [Arguments(3 * Block, false, 3)]
    [Arguments(0, true, 0)]
    [Arguments(Block, true, 0)]
    [Arguments(Block + 1, true, 2)]
    public async Task Send_one_put_blob_up_to_a_block_and_stage_blocks_beyond_it(int length, bool declared, int blocks)
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        var data = ContractStreams.Bytes(length);

        await Expect.Ok(store.PutAsync(
            Fake.Key("a/sized"), new NonSeekableStream(data), WriteMode.CreateOnly, declared ? length : null));

        await Assert.That(service.Requests.Count(r => r.Operation == "PutBlock")).IsEqualTo(blocks);
        await Assert.That(service.Writes.Count).IsEqualTo(blocks == 0 ? 1 : blocks + 1);
        await Assert.That(service.Commits.Single().Operation).IsEqualTo(blocks == 0 ? "PutBlob" : "PutBlockList");
        await Assert.That(service.Read("a/sized")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Keep_the_old_value_when_a_replacing_write_fails_before_the_commit()
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        var original = ContractStreams.Bytes(300);
        service.Seed("a/kept", original);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(Fake.Key("a/kept"), new FailingStream(4 * Block, new InvalidOperationException()), WriteMode.Replace));

        await Assert.That(service.Read("a/kept")).IsEquivalentTo(original);
    }

    [Test]
    public async Task Never_send_a_commit_when_the_upload_is_cancelled()
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        using var cts = new CancellationTokenSource();
        var source = new EndlessStream(signalAfterBytes: 4 * Block);

        var put = store.PutAsync(Fake.Key("a/cancelled"), source, WriteMode.CreateOnly, cancellationToken: cts.Token);
        await source.Signalled;
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await put);
        await Assert.That(service.Commits).IsEmpty();
        await Assert.That(service.Names()).IsEmpty();
    }

    [Test]
    public async Task Send_nothing_for_a_token_that_is_already_cancelled()
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await store.PutAsync(Fake.Key("a/never"), new MemoryStream([1]), WriteMode.CreateOnly, cancellationToken: cts.Token));

        await Assert.That(service.Requests).IsEmpty();
    }

    [Test]
    public async Task Leave_the_callers_stream_open_and_unseekable_bytes_unrewound()
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        var source = new NonSeekableStream(ContractStreams.Bytes(3 * Block));

        await Expect.Ok(store.PutAsync(Fake.Key("a/owned"), source, WriteMode.CreateOnly));

        await Assert.That(source.IsDisposed).IsFalse();
    }

    [Test]
    public async Task Bound_the_read_ahead_and_the_parallelism_to_the_block_size_and_concurrency()
    {
        const int concurrency = 3;
        const long length = 64L * Block;
        var service = new FakeBlobService { BlockDelay = TimeSpan.FromMilliseconds(2) };
        var store = SmallBlocks(service, concurrency);
        var source = new CountingStream(new PatternStream(length));
        long maxAhead = 0;
        service.OnBlockStaged = staged => maxAhead = Math.Max(maxAhead, source.BytesRead - staged);

        await Expect.Ok(store.PutAsync(Fake.Key("a/bounded"), source, WriteMode.CreateOnly));

        await Assert.That(service.Read("a/bounded")!.Length).IsEqualTo((int)length);
        await Assert.That(service.MaxConcurrentBlocks).IsLessThanOrEqualTo(concurrency);
        await Assert.That(service.LargestUpload).IsLessThanOrEqualTo(Block);
        // The source is never more than the blocks in flight plus the block being filled ahead of what was staged.
        await Assert.That(maxAhead).IsLessThanOrEqualTo((concurrency + 2L) * Block);
    }

    [Test]
    public async Task Put_a_large_known_length_object_in_blocks_of_the_configured_size()
    {
        var service = new FakeBlobService();
        var store = SmallBlocks(service);
        var data = ContractStreams.Bytes(10 * Block);

        await Expect.Ok(store.PutAsync(Fake.Key("a/declared"), new NonSeekableStream(data), WriteMode.CreateOnly, data.Length));

        await Assert.That(service.Requests.Count(r => r.Operation == "PutBlock")).IsEqualTo(10);
        await Assert.That(service.Read("a/declared")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Put_under_the_base_prefix()
    {
        var service = new FakeBlobService();
        var store = Fake.Store(service, o => o.BasePrefix = Fake.Prefix("tenant-1/v2"));

        await Expect.Ok(store.PutAsync(Fake.Key("reports/a.txt"), new MemoryStream([1, 2, 3]), WriteMode.CreateOnly));

        await Assert.That(service.Names()).IsEquivalentTo(new[] { "tenant-1/v2/reports/a.txt" });
    }
}
