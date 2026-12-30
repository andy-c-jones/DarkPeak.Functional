using System.Text.Json;
using DarkPeak.Functional.Storage;
using DarkPeak.Functional.Storage.Local;
using Examples.Storage;

namespace DarkPeak.Functional.Skill.Tests;

/// <summary>
/// Runs the storage skill example against a real local store, so the code the skill quotes is executed, not only
/// compiled.
/// </summary>
public sealed class StorageExamplesShould
{
    private static async Task<T> Ok<T>(Task<Result<T, Error>> operation) =>
        await operation is Success<T, Error>(var value) ? value : throw new InvalidOperationException("Expected success.");

    [Test]
    public async Task Publish_read_list_and_remove_a_report_and_refuse_to_overwrite_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "darkpeak-skill-storage-" + Guid.NewGuid().ToString("N"));
        try
        {
            IObjectStore store = new LocalObjectStore(root);
            var report = new Report("2026-q1", "Quarterly", ["first", "second"]);

            await Ok(ReportArchive.PublishAsync(store, report, CancellationToken.None));
            var again = await ReportArchive.PublishAsync(store, report, CancellationToken.None);
            var text = await Ok(ReportArchive.ReadTextAsync(store, "2026-q1", CancellationToken.None));
            var retried = await Ok(ReportArchive.ReadTextWithRetryAsync(store, "2026-q1", CancellationToken.None));
            var listed = await Ok(ReportArchive.ListAsync(store, CancellationToken.None));

            await Assert.That(again is Failure<Unit, Error>(ConflictError)).IsTrue();
            await Assert.That(ReportArchive.Describe(again)).IsEqualTo("already exists");
            await Assert.That(JsonSerializer.Deserialize<Report>(text)!.Lines.Count).IsEqualTo(2);
            await Assert.That(retried).IsEqualTo(text);
            await Assert.That(listed.Select(info => info.Key.Value).ToArray()).IsEquivalentTo(new[] { "reports/2026-q1.json" });
            await Assert.That(await Ok(ReportArchive.ExistsAsync(store, "2026-q1", CancellationToken.None))).IsTrue();

            await Ok(ReportArchive.RemoveAsync(store, "2026-q1", CancellationToken.None));
            await Ok(ReportArchive.RemoveAsync(store, "2026-q1", CancellationToken.None));
            await Assert.That(await Ok(ReportArchive.ExistsAsync(store, "2026-q1", CancellationToken.None))).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Publish_a_non_seekable_body_with_a_known_length_and_reject_a_wrong_length()
    {
        var root = Path.Combine(Path.GetTempPath(), "darkpeak-skill-storage-" + Guid.NewGuid().ToString("N"));
        try
        {
            IObjectStore store = new LocalObjectStore(root);
            await using var good = new ForwardOnlyStream([.. "hello"u8]);
            await using var short_ = new ForwardOnlyStream([.. "hi"u8]);

            await Ok(ReportArchive.PublishDocumentAsync(store, "a", good, contentLength: 5, CancellationToken.None));
            var mismatch = await ReportArchive.PublishDocumentAsync(store, "b", short_, contentLength: 5, CancellationToken.None);

            await Assert.That(await Ok(ReportArchive.ReadTextAsync(store, "a", CancellationToken.None))).IsEqualTo("hello");
            await Assert.That(mismatch is Failure<Unit, Error>(ValidationError)).IsTrue();
            await Assert.That(await Ok(ReportArchive.ExistsAsync(store, "b", CancellationToken.None))).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Report_a_missing_object_as_not_found_and_describe_the_outcomes()
    {
        var root = Path.Combine(Path.GetTempPath(), "darkpeak-skill-storage-" + Guid.NewGuid().ToString("N"));
        IObjectStore store = new LocalObjectStore(root);

        var missing = await ReportArchive.ReadTextAsync(store, "nothing", CancellationToken.None);

        await Assert.That(missing is Failure<string, Error>(NotFoundError)).IsTrue();
        await Assert.That(ReportArchive.Describe(Result.Failure<Unit, Error>(new ForbiddenError { Message = "no" }))).IsEqualTo("access denied");
        await Assert.That(ReportArchive.Describe(Result.Success<Unit, Error>(Unit.Value))).IsEqualTo("stored");
        await Assert.That(Directory.Exists(root)).IsFalse();
    }

    [Test]
    public async Task Round_trip_a_storage_error_through_json()
    {
        var error = new StorageError { Message = "slow", Code = "throttled", Provider = "s3", StatusCode = 503, IsTransient = true };
        var options = StorageWiring.StorageJson();

        var json = JsonSerializer.Serialize<Error>(error, options);
        var back = JsonSerializer.Deserialize<Error>(json, options);

        await Assert.That(back).IsEqualTo(error);
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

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

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
