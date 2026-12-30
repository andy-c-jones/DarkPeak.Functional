using DarkPeak.Functional.Storage.Local;
using DarkPeak.Functional.Storage.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage.Tests;

/// <summary>
/// A temporary directory that is deleted with the test class.
/// </summary>
internal sealed class TempRoot : IDisposable
{
    public TempRoot()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "darkpeak-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Objects => System.IO.Path.Combine(Path, "objects");

    public string Staging => System.IO.Path.Combine(Path, "staging");

    public string[] StagingFiles() =>
        Directory.Exists(Staging) ? Directory.GetFiles(Staging) : [];

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail a test run.
        }
    }
}

[InheritsTests]
public sealed class LocalObjectStoreContractShould : ObjectStoreContract
{
    private static readonly TempRoot Root = new();
    private static readonly LocalObjectStore Store = new(Root.Path);

    protected override StorageContractProfile Profile => new() { IsolatedRoot = true, EnforcesPrefixConflict = true };

    protected override ValueTask<IObjectStore> GetStoreAsync() => ValueTask.FromResult<IObjectStore>(Store);

    [After(Class)]
    public static void Cleanup() => Root.Dispose();
}

// The same contract through the hard-link publish that Linux and macOS use, run here on any system with hard links.
[InheritsTests]
public sealed class LocalObjectStoreHardLinkContractShould : ObjectStoreContract
{
    private static readonly TempRoot Root = new();
    private static readonly LocalObjectStore Store = new(Root.Path) { HardLinkPublish = true };

    protected override StorageContractProfile Profile => new() { IsolatedRoot = true, EnforcesPrefixConflict = true };

    protected override ValueTask<IObjectStore> GetStoreAsync() => ValueTask.FromResult<IObjectStore>(Store);

    [After(Class)]
    public static void Cleanup() => Root.Dispose();
}

public sealed class LocalObjectStoreShould
{
    private static StorageKey Key(string value) => StorageKey.Parse(value).GetValueOrThrow();

    private static Stream Source(int length, byte seed = 1) => new NonSeekableStream(ContractStreams.Bytes(length, seed));

    private static async Task<T> Ok<T>(Task<Result<T, Error>> operation) =>
        (await operation) is Success<T, Error>(var value) ? value : throw new InvalidOperationException("Expected success.");

    [Test]
    public async Task Leave_no_staging_file_behind_after_a_success_or_any_kind_of_failure()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        await Ok(store.PutAsync(Key("taken"), Source(10), WriteMode.CreateOnly));

        await Ok(store.PutAsync(Key("fine"), Source(10), WriteMode.CreateOnly));
        await store.PutAsync(Key("taken"), Source(10), WriteMode.CreateOnly);
        await store.PutAsync(Key("short"), Source(10), WriteMode.CreateOnly, contentLength: 50);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PutAsync(Key("broken"), new FailingStream(100_000, new InvalidOperationException()), WriteMode.CreateOnly));
        using var cts = new CancellationTokenSource();
        var endless = new EndlessStream(1);
        var cancelled = store.PutAsync(Key("cancelled"), endless, WriteMode.CreateOnly, cancellationToken: cts.Token);
        await endless.Signalled;
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelled);

        await Assert.That(root.StagingFiles()).IsEmpty();
    }

    [Test]
    public async Task Publish_nothing_while_an_upload_is_still_in_flight_and_nothing_after_it_is_abandoned()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var key = Key("in/flight");
        using var cts = new CancellationTokenSource();
        var endless = new EndlessStream(256 * 1024);

        var put = store.PutAsync(key, endless, WriteMode.CreateOnly, cancellationToken: cts.Token);
        await endless.Signalled;

        // Mid-upload: bytes are staged, but the object does not exist for any reader.
        await Assert.That(root.StagingFiles().Length).IsEqualTo(1);
        await Assert.That((await Ok(store.FindAsync(key))).IsNone).IsTrue();
        await Assert.That(File.Exists(Path.Combine(root.Objects, "in", "flight"))).IsFalse();

        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await put);
        await Assert.That(root.StagingFiles()).IsEmpty();
        await Assert.That((await Ok(store.FindAsync(key))).IsNone).IsTrue();
    }

    [Test]
    public async Task Sweep_old_staging_files_once_and_keep_recent_ones()
    {
        using var root = new TempRoot();
        Directory.CreateDirectory(root.Staging);
        var old = Path.Combine(root.Staging, "old.tmp");
        var recent = Path.Combine(root.Staging, "recent.tmp");
        await File.WriteAllBytesAsync(old, [1]);
        await File.WriteAllBytesAsync(recent, [1]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));

        await Ok(new LocalObjectStore(root.Path).PutAsync(Key("a"), Source(5), WriteMode.CreateOnly));

        await Assert.That(File.Exists(old)).IsFalse();
        await Assert.That(File.Exists(recent)).IsTrue();
    }

    [Test]
    public async Task Keep_staging_files_when_sweeping_is_turned_off()
    {
        using var root = new TempRoot();
        Directory.CreateDirectory(root.Staging);
        var old = Path.Combine(root.Staging, "old.tmp");
        await File.WriteAllBytesAsync(old, [1]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-30));
        var store = new LocalObjectStore(new LocalObjectStoreOptions { RootPath = root.Path, StaleStagingAge = null });

        await Ok(store.PutAsync(Key("a"), Source(5), WriteMode.CreateOnly));

        await Assert.That(File.Exists(old)).IsTrue();
    }

    [Test]
    public async Task Prune_empty_directories_after_a_delete_but_not_ones_that_are_still_used()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        await Ok(store.PutAsync(Key("a/b/c"), Source(1), WriteMode.CreateOnly));
        await Ok(store.PutAsync(Key("a/sibling"), Source(1), WriteMode.CreateOnly));

        await Ok(store.DeleteAsync(Key("a/b/c")));

        await Assert.That(Directory.Exists(Path.Combine(root.Objects, "a", "b"))).IsFalse();
        await Assert.That(Directory.Exists(Path.Combine(root.Objects, "a"))).IsTrue();
        await Ok(store.DeleteAsync(Key("a/sibling")));
        await Assert.That(Directory.Exists(Path.Combine(root.Objects, "a"))).IsFalse();
        await Assert.That(Directory.Exists(root.Objects)).IsTrue();
    }

    [Test]
    public async Task Create_the_root_on_the_first_write_and_report_a_missing_root_on_reads()
    {
        using var temp = new TempRoot();
        var rootPath = Path.Combine(temp.Path, "not", "yet");
        var store = new LocalObjectStore(rootPath);

        var open = await store.OpenReadAsync(Key("a"));
        var find = await store.FindAsync(Key("a"));
        var delete = await store.DeleteAsync(Key("a"));
        var listed = await store.ListAsync(StoragePrefix.Root).ToListAsync();

        await Assert.That(open is Failure<ObjectContent, Error>(NotFoundError)).IsTrue();
        await Assert.That(find is Failure<Option<ObjectInfo>, Error>(NotFoundError)).IsTrue();
        await Assert.That(delete is Failure<Unit, Error>(NotFoundError)).IsTrue();
        await Assert.That(listed.Count).IsEqualTo(1);
        await Assert.That(listed[0] is Failure<ObjectInfo, Error>(NotFoundError)).IsTrue();
        await Assert.That(Directory.Exists(rootPath)).IsFalse();

        await Ok(store.PutAsync(Key("a"), Source(3), WriteMode.CreateOnly));

        await Assert.That(Directory.Exists(rootPath)).IsTrue();
    }

    [Test]
    public async Task Refuse_a_file_name_longer_than_the_file_system_allows_with_a_validation_error()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var key = Key("dir/" + new string('a', 256));

        var put = await store.PutAsync(key, Source(1), WriteMode.CreateOnly);
        var find = await store.FindAsync(key);

        await Assert.That(put is Failure<Unit, Error>(ValidationError { Code: StorageErrors.KeyBudgetExceededCode })).IsTrue();
        await Assert.That(find is Failure<Option<ObjectInfo>, Error>(ValidationError { Code: StorageErrors.KeyBudgetExceededCode })).IsTrue();
        await Assert.That(root.StagingFiles()).IsEmpty();
    }

    [Test]
    public async Task Allow_a_file_name_of_exactly_255_bytes()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var key = Key(new string('a', 255));

        await Ok(store.PutAsync(key, Source(7), WriteMode.CreateOnly));

        await Assert.That((await Ok(store.FindAsync(key))).GetValueOrThrow().Length).IsEqualTo(7L);
    }

    [Test]
    public async Task Keep_a_reader_valid_while_the_object_is_replaced_or_deleted()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var key = Key("shared");
        var original = ContractStreams.Bytes(200_000, seed: 1);
        await Ok(store.PutAsync(key, new MemoryStream(original), WriteMode.CreateOnly));
        var reader = await Ok(store.OpenReadAsync(key));
        var first = new byte[1000];
        await reader.Stream.ReadExactlyAsync(first);

        await Ok(store.PutAsync(key, Source(300, seed: 2), WriteMode.Replace));
        var rest = await ContractStreams.ReadAllAsync(reader.Stream);
        await reader.DisposeAsync();

        await Assert.That(first.Concat(rest).ToArray()).IsEquivalentTo(original);
        var reopened = await Ok(store.OpenReadAsync(key));
        await Assert.That(reopened.Info.Length).IsEqualTo(300L);
        await reopened.DisposeAsync();

        var again = await Ok(store.OpenReadAsync(key));
        await Ok(store.DeleteAsync(key));
        await Assert.That((await ContractStreams.ReadAllAsync(again.Stream)).Length).IsEqualTo(300);
        await again.DisposeAsync();
        await Assert.That((await Ok(store.FindAsync(key))).IsNone).IsTrue();
    }

    [Test]
    public async Task Report_a_file_that_cannot_be_a_key_when_listing_instead_of_skipping_it()
    {
        if (OperatingSystem.IsMacOS())
        {
            Skip.Test("macOS file systems normalize file names, so a non-NFC name cannot be created.");
        }

        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        await Ok(store.PutAsync(Key("good"), Source(1), WriteMode.CreateOnly));
        await File.WriteAllBytesAsync(Path.Combine(root.Objects, "cafe\u0301.txt"), [1, 2]);

        var listed = await store.ListAsync(StoragePrefix.Root).ToListAsync();

        await Assert.That(listed.Count).IsEqualTo(2);
        var failure = listed.OfType<Failure<ObjectInfo, Error>>().Single();
        await Assert.That(failure.Error).IsTypeOf<ValidationError>();
        await Assert.That(failure.Error.Code).IsEqualTo(StorageErrors.UnrepresentableKeyCode);
        await Assert.That(listed.OfType<Success<ObjectInfo, Error>>().Single().Value.Key.Value).IsEqualTo("good");
    }

    [Test]
    public async Task Refuse_to_follow_a_symbolic_link_out_of_the_store()
    {
        using var root = new TempRoot();
        using var outside = new TempRoot();
        await File.WriteAllBytesAsync(Path.Combine(outside.Path, "secret.txt"), [1, 2, 3]);
        var store = new LocalObjectStore(root.Path);
        await Ok(store.PutAsync(Key("inside/file"), Source(1), WriteMode.CreateOnly));
        var link = Path.Combine(root.Objects, "escape");
        try
        {
            Directory.CreateSymbolicLink(link, outside.Path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Skip.Test("Creating a symbolic link needs a privilege this account does not have.");
        }

        var read = await store.OpenReadAsync(Key("escape/secret.txt"));
        var find = await store.FindAsync(Key("escape/secret.txt"));
        var write = await store.PutAsync(Key("escape/planted.txt"), Source(1), WriteMode.CreateOnly);
        var delete = await store.DeleteAsync(Key("escape/secret.txt"));
        var listed = await store.ListAsync(StoragePrefix.Root).ToListAsync();

        await Assert.That(read is Failure<ObjectContent, Error>(ForbiddenError)).IsTrue();
        await Assert.That(find is Failure<Option<ObjectInfo>, Error>(ForbiddenError)).IsTrue();
        await Assert.That(write is Failure<Unit, Error>(ForbiddenError)).IsTrue();
        await Assert.That(delete is Failure<Unit, Error>(ForbiddenError)).IsTrue();
        await Assert.That(File.Exists(Path.Combine(outside.Path, "secret.txt"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(outside.Path, "planted.txt"))).IsFalse();
        await Assert.That(listed.OfType<Failure<ObjectInfo, Error>>().Count(f => f.Error is ForbiddenError)).IsEqualTo(1);
        await Assert.That(listed.OfType<Success<ObjectInfo, Error>>().Select(s => s.Value.Key.Value).ToArray())
            .IsEquivalentTo(new[] { "inside/file" });
    }

    [Test]
    public async Task Refuse_to_use_an_objects_or_staging_directory_that_is_a_link()
    {
        foreach (var managed in new[] { "objects", "staging" })
        {
            using var root = new TempRoot();
            using var elsewhere = new TempRoot();
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root.Path, managed), elsewhere.Path);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Skip.Test("Creating a symbolic link needs a privilege this account does not have.");
            }

            var store = new LocalObjectStore(root.Path);
            var key = Key("some/object");

            var write = await store.PutAsync(key, Source(10), WriteMode.Replace);
            await Assert.That(write is Failure<Unit, Error>(ForbiddenError)).IsTrue();
            if (managed == "objects")
            {
                await Assert.That(await store.OpenReadAsync(key) is Failure<ObjectContent, Error>(ForbiddenError)).IsTrue();
                await Assert.That(await store.FindAsync(key) is Failure<Option<ObjectInfo>, Error>(ForbiddenError)).IsTrue();
                await Assert.That(await store.DeleteAsync(key) is Failure<Unit, Error>(ForbiddenError)).IsTrue();
                var listed = await store.ListAsync(StoragePrefix.Root).ToListAsync();
                await Assert.That(listed.Count).IsEqualTo(1);
                await Assert.That(listed[0] is Failure<ObjectInfo, Error>(ForbiddenError)).IsTrue();
            }

            // Nothing was written, staged or swept through the link.
            await Assert.That(Directory.GetFileSystemEntries(elsewhere.Path)).IsEmpty();
        }
    }

    [Test]
    public async Task Describe_the_opened_file_when_reading()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var key = Key("described");
        await Ok(store.PutAsync(key, Source(1234), WriteMode.CreateOnly));
        var expected = File.GetLastWriteTimeUtc(Path.Combine(root.Objects, "described"));

        var content = await Ok(store.OpenReadAsync(key));
        await using (content)
        {
            await Assert.That(content.Info.Length).IsEqualTo(1234L);
            await Assert.That(content.Info.LastModified.UtcDateTime).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Stop_listing_a_large_directory_as_soon_as_it_is_cancelled()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        Directory.CreateDirectory(root.Objects);
        foreach (var i in Enumerable.Range(0, 3000))
        {
            await File.WriteAllBytesAsync(Path.Combine(root.Objects, $"file-{i}"), [1]);
        }

        using var cancellation = new CancellationTokenSource();
        var seen = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in store.ListAsync(StoragePrefix.Root, cancellation.Token))
            {
                if (++seen == 5)
                {
                    await cancellation.CancelAsync();
                }
            }
        });

        await Assert.That(seen).IsEqualTo(5);
    }

    [Test]
    public async Task Report_an_object_in_use_as_a_transient_failure_and_keep_the_old_value()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Only Windows lets an open file block a replace.");
        }

        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var key = Key("busy");
        await Ok(store.PutAsync(key, Source(10, seed: 1), WriteMode.CreateOnly));
        var path = Path.Combine(root.Objects, "busy");

        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var blocked = await store.PutAsync(key, Source(20, seed: 2), WriteMode.Replace);

            await Assert.That(blocked is Failure<Unit, Error>(StorageError { IsTransient: true, Code: "sharing_violation" })).IsTrue();
            await Assert.That(root.StagingFiles()).IsEmpty();
        }

        await Ok(store.PutAsync(key, Source(20, seed: 2), WriteMode.Replace));
        await Assert.That((await Ok(store.FindAsync(key))).GetValueOrThrow().Length).IsEqualTo(20L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Pick_exactly_one_winner_in_every_round_of_a_create_only_race(bool forceHardLink)
    {
        // The platform's own publish (a move on Windows, a hard link elsewhere) and, forced on, the hard link: the
        // move is not an atomic no-replace on Unix, so it is never run there.
        using var root = new TempRoot();
        var store = forceHardLink
            ? new LocalObjectStore(root.Path) { HardLinkPublish = true }
            : new LocalObjectStore(root.Path);

        for (var round = 0; round < 40; round++)
        {
            var key = Key($"race/{round}");
            using var go = new ManualResetEventSlim();
            var attempts = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
            {
                go.Wait();
                return await store.PutAsync(key, Source(5_000 + i, seed: (byte)(i + 1)), WriteMode.CreateOnly);
            })).ToArray();
            go.Set();
            var results = await Task.WhenAll(attempts);

            await Assert.That(results.Count(r => r is Success<Unit, Error>)).IsEqualTo(1);
            await Assert.That(results.Count(r => r is Failure<Unit, Error>(ConflictError))).IsEqualTo(11);

            // The object is exactly the winner's upload, not a mix or a loser's.
            var winner = Array.FindIndex(results, r => r is Success<Unit, Error>);
            await using var content = await Ok(store.OpenReadAsync(key));
            var stored = await ContractStreams.ReadAllAsync(content.Stream);
            await Assert.That(stored).IsEquivalentTo(ContractStreams.Bytes(5_000 + winner, seed: (byte)(winner + 1)));
        }

        await Assert.That(root.StagingFiles()).IsEmpty();
    }

    [Test]
    public async Task Survive_writes_and_deletes_racing_over_the_same_directories()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var failures = new List<string>();

        // Many keys in one hot directory: it is created and pruned over and over while other writers use it.
        await Parallel.ForEachAsync(Enumerable.Range(0, 6000), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
        {
            var key = Key($"hot/dir/{i}");
            var put = await store.PutAsync(key, Source(100), WriteMode.Replace, cancellationToken: ct);
            var delete = await store.DeleteAsync(key, ct);
            if (put is Failure<Unit, Error>(var putError))
            {
                lock (failures)
                {
                    failures.Add("put: " + putError.GetType().Name + " " + putError.Message);
                }
            }

            if (delete is Failure<Unit, Error>(var deleteError))
            {
                lock (failures)
                {
                    failures.Add("delete: " + deleteError.GetType().Name + " " + deleteError.Message);
                }
            }
        });

        await Assert.That(failures).IsEmpty();
        await Assert.That(root.StagingFiles()).IsEmpty();
    }

    [Test]
    public async Task Leave_exactly_one_complete_value_when_writers_replace_the_same_key_at_once()
    {
        using var root = new TempRoot();
        var store = new LocalObjectStore(root.Path);
        var key = Key("contended");
        var payloads = Enumerable.Range(0, 6).Select(i => ContractStreams.Bytes(50_000 + i, seed: (byte)(i + 1))).ToArray();

        for (var round = 0; round < 10; round++)
        {
            using var go = new ManualResetEventSlim();
            var attempts = payloads.Select(payload => Task.Run(async () =>
            {
                go.Wait();
                return await store.PutAsync(key, new NonSeekableStream(payload), WriteMode.Replace);
            })).ToArray();
            go.Set();
            var results = await Task.WhenAll(attempts);

            // Contention is allowed to cost a retry, and when the retries run out the failure is transient.
            await Assert.That(results.Count(r => r is Success<Unit, Error>)).IsGreaterThanOrEqualTo(1);
            foreach (var failure in results.OfType<Failure<Unit, Error>>())
            {
                await Assert.That(failure.Error is StorageError { IsTransient: true } or ForbiddenError).IsTrue();
            }

            var content = await Ok(store.OpenReadAsync(key));
            var stored = await ContractStreams.ReadAllAsync(content.Stream);
            await content.DisposeAsync();
            await Assert.That(payloads.Count(p => p.AsSpan().SequenceEqual(stored))).IsEqualTo(1);
        }

        await Assert.That(root.StagingFiles()).IsEmpty();
    }

    [Test]
    public async Task Register_by_key_through_dependency_injection()
    {
        using var root = new TempRoot();
        var services = new ServiceCollection()
            .AddLocalObjectStore("local", options => options.RootPath = root.Path)
            .BuildServiceProvider();

        var store = services.GetRequiredKeyedService<IObjectStore>("local");
        await Ok(store.PutAsync(Key("di/object"), Source(4), WriteMode.CreateOnly));

        await Assert.That((await Ok(store.FindAsync(Key("di/object")))).IsSome).IsTrue();
        await Assert.That(Directory.Exists(Path.Combine(root.Path, "objects", "di"))).IsTrue();
    }

    [Test]
    public async Task Require_a_root_path()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Task.Run(() => new LocalObjectStore(new LocalObjectStoreOptions())));
    }
}
