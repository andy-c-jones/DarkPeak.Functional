# Object Storage

`IObjectStore` is a small key-based contract for whole objects with streaming reads and writes. Three native implementations sit behind it, each in its own package: a **local directory**, **Azure Blob Storage** and **Amazon S3**. Code written against the interface moves between them unchanged.

| Package | Contains | Depends on |
|---|---|---|
| `DarkPeak.Functional.Storage` | The contract, `StorageKey`/`StoragePrefix`, the local file system store, keyed DI, telemetry | `DarkPeak.Functional` only |
| `DarkPeak.Functional.Storage.AzureBlobs` | `AzureBlobObjectStore` | `Azure.Storage.Blobs` |
| `DarkPeak.Functional.Storage.S3` | `S3ObjectStore` | `AWSSDK.S3` |

```bash
dotnet add package DarkPeak.Functional.Storage
dotnet add package DarkPeak.Functional.Storage.AzureBlobs   # optional
dotnet add package DarkPeak.Functional.Storage.S3           # optional
```

## Quick start

Write a report straight into the store, with no intermediate buffer, and read it back:

```csharp
using System.Text;
using System.Text.Json;
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Storage;

// Create-only: a second publish of the same id is a ConflictError, never a silent overwrite.
// Nothing is published if the callback throws, even after it wrote bytes.
Task<Result<Unit, Error>> Publish(IObjectStore store, Report report, CancellationToken ct) =>
    StorageKey.Parse($"reports/{report.Id}.json").BindAsync(key => store.WriteAsync(
        key,
        WriteMode.CreateOnly,
        stream => JsonSerializer.SerializeAsync(stream, report, cancellationToken: ct),
        ct));

// ReadAsync disposes the content and its connection, so the reader leaves the stream open.
Task<Result<string, Error>> ReadText(IObjectStore store, string id, CancellationToken ct) =>
    StorageKey.Parse($"reports/{id}.json").BindAsync(key => store.ReadAsync(
        key,
        async content =>
        {
            using var reader = new StreamReader(
                content.Stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: -1, leaveOpen: true);

            return Result.Success<string, Error>(await reader.ReadToEndAsync(ct));
        },
        ct));
```

`Publish` and `ReadText` run unchanged against all three stores. Only the registration differs:

```csharp
using DarkPeak.Functional.Storage.AzureBlobs;
using DarkPeak.Functional.Storage.Local;
using DarkPeak.Functional.Storage.S3;

services
    .AddLocalObjectStore("uploads", options => options.RootPath = "/var/lib/app/uploads")
    .AddAzureBlobObjectStore("archive", provider => provider.GetRequiredKeyedService<BlobContainerClient>("archive"))
    .AddS3ObjectStore("exports", options =>
    {
        options.Bucket = "acme-exports";
        options.BasePrefix = StoragePrefix.Parse("v1/").GetValueOrThrow();
    });

// Consume a store by key.
public sealed class ReportArchive([FromKeyedServices("archive")] IObjectStore store) { /* ... */ }
```

Every registration is a keyed singleton wrapped with [telemetry](#telemetry). The caller owns the Azure `BlobContainerClient` and the S3 `IAmazonS3` (and their credentials): the stores never create, dispose or delete them.

## The contract

`IObjectStore` has five operations, all returning `Result<_, Error>`:

| Operation | Returns | Notes |
|---|---|---|
| `PutAsync(key, stream, mode, contentLength?, ct)` | `Result<Unit, Error>` | Stores an existing stream from its current position to the end |
| `OpenReadAsync(key, ct)` | `Result<ObjectContent, Error>` | You must dispose the `ObjectContent` |
| `FindAsync(key, ct)` | `Result<Option<ObjectInfo>, Error>` | A missing key is `None`, not an error. `ObjectInfo` has `Key`, `Length`, `LastModified` |
| `DeleteAsync(key, ct)` | `Result<Unit, Error>` | Succeeds whether or not the key held an object |
| `ListAsync(prefix, ct)` | `IAsyncEnumerable<Result<ObjectInfo, Error>>` | Recursive, unordered, paging hidden |

Two extension methods cover the common shapes: `ReadAsync(key, consumer, ct)` opens, runs your consumer and always disposes; `WriteAsync(key, mode, callback, ct)` gives your callback a write-only stream and publishes when it returns.

### Why a key store, not a file system

The contract is the part the three backends genuinely share: whole objects addressed by a flat key. It deliberately has **no append, in-place update, rename, locking or directories**. Azure has append blobs and S3 Express directory buckets support append, but there are no uniform portable semantics for them, so a portable contract cannot promise them. It is also not a generic I/O monad: operations return the library's ordinary `Result`, so everything composes with the rest of the library.

### Keys and prefixes

`StorageKey.Parse(text)` and `StoragePrefix.Parse("reports/")` return `Result<_, Error>`. A key is 1 to 1,024 UTF-8 bytes in Unicode NFC, with `/` separating segments. Parsing checks **syntax only**: no empty segment, no `.` or `..`, no control character or `\ : * ? " < > |`, no trailing `.` or space, no Windows device name. Provider-specific limits (the base prefix, Azure's segment limits, local path length) are checked when the key is used, and an over-budget key fails with a `StorageError` instead of being rewritten.

A prefix always aligns on whole segments: `reports/` never matches `reports-old/x`. The store maps a key to a place with its scope: the **root directory** for local, the **container** for Azure and the **bucket** for S3, each below an optional `BasePrefix`.

### Writing

`WriteMode` has no default. Say what you mean:

- `CreateOnly` stores only if the key is free and otherwise fails with `ConflictError`. It uses the provider's atomic conditional write (`If-None-Match: *` on Azure and S3; a no-replace move or hard link on a local disk). Where that cannot be guaranteed, the write fails with a `StorageError` coded `create_only_unsupported`. There is never a check-then-overwrite fallback.
- `Replace` overwrites.

**No partial object.** After a write the key holds the old object or the complete new one, also when the callback or source stream fails after producing bytes, when `contentLength` is wrong or when the caller cancels. On a cloud store a failed or cancelled write may still have committed, because its acknowledgement can be lost, and `FindAsync` cannot say whose object it is. The same is true of any retry of a failed write: a retried `CreateOnly` can conflict with its own earlier success, so retry **reads**, not writes.

**Stream ownership.**

- With `WriteAsync` the callback's stream is write-only, cannot seek and belongs to the store: do not keep it after the callback returns. The object is complete when the returned task completes.
- With `PutAsync` you own the stream. The store reads from the current position to the end, never rewinds or disposes it, and does not need `CanSeek`. Afterwards the position is unspecified, so a retry has to reopen the source. A non-seekable source is buffered in bounded pieces, never as a whole. `contentLength` is optional, lets a store pick its upload strategy without buffering, and is checked: a source that produces a different number of bytes fails with a `ValidationError` coded `content_length_mismatch` and publishes nothing.
- Success carries no metadata, because reading it back after the write can race other writers. Call `FindAsync` for the stored length.

### Reading

`OpenReadAsync` returns an `ObjectContent` whose `Stream` is yours to dispose; prefer `ReadAsync`, which does it for you. A read can fail after it opened (a connection drops mid-stream): the stream throws a `StorageStreamException` carrying the `StorageError`, and `ReadAsync` turns it into a `Failure`. A reader keeps a consistent view while the object is replaced or deleted on the local store. On Azure a blob replaced mid-read surfaces as `412 ConditionNotMet`.

### Errors

| Situation | Error |
|---|---|
| Missing object | `NotFoundError` (`ResourceType` `object`) on open; `None` on find |
| Missing container, bucket or directory | `NotFoundError` with another `ResourceType` |
| Key taken on `CreateOnly` | `ConflictError` |
| Access denied | `ForbiddenError` / `UnauthorizedError` |
| Throttling, timeouts, 5xx | `StorageError` with `IsTransient` set |
| Anything else from the provider | `StorageError` with `Provider` (`local`, `azure-blob` or `s3`) and the provider's code in `Code` |

S3 answers 403 rather than 404 for a missing key when the caller lacks list permission, so `FindAsync` returns `ForbiddenError` there; the store never guesses. Register the error with `new JsonSerializerOptions().AddStorageErrorTypes()` to serialize results carrying it (discriminator `storage`).

**Cancellation is not a failure.** Cancelling throws `OperationCanceledException`; so do exceptions from your own callback or source stream, which propagate unchanged and are never reported as a storage outage.

### Delete

`DeleteAsync` succeeds whether or not the key held an object, so it is safe to repeat. It removes the current object only and never silently deletes history: an Azure blob with snapshots returns a `ConflictError` coded `SnapshotsPresent` and stays; a versioned S3 bucket gets a delete marker.

### Listing

`ListAsync` is recursive, unordered and hides paging. It never skips an entry silently. An entry that cannot be a key (a name that breaks the key syntax, a zero-length "folder" marker, a link) arrives as a non-terminal `Failure` (a `ValidationError` coded `unrepresentable_key`, or a `ForbiddenError` for a link) and the listing continues. Set `FolderMarkers = FolderMarkerHandling.Ignore` on a cloud store to skip only folder markers. A service failure ends the stream as its last element. There is no order and no snapshot across pages: treat a listing as eventually consistent while writers are active.

```csharp
Task<Result<IReadOnlyList<ObjectInfo>, Error>> List(IObjectStore store, CancellationToken ct) =>
    StoragePrefix.Parse("reports/")
        .BindAsync(prefix => store.ListAsync(prefix, ct).SequenceAsync(ct));
```

### Retrying reads

```csharp
Task<Result<string, Error>> ReadTextWithRetry(IObjectStore store, string id, CancellationToken ct) =>
    Retry.WithMaxAttempts(3)
        .WithRetryWhen(error => error is StorageError { IsTransient: true })
        .ExecuteAsync(token => ReadText(store, id, token), ct);
```

The caller's token goes to `Retry` itself, so cancelling also ends the wait between attempts.

## Providers

| | Local | Azure Blob | S3 |
|---|---|---|---|
| Store type | `LocalObjectStore` | `AzureBlobObjectStore` | `S3ObjectStore` |
| Scope | `RootPath` directory | the supplied `BlobContainerClient` | `Bucket` and the supplied `IAmazonS3` |
| Create-only | no-replace move (Windows) or hard link (Linux, macOS) | `If-None-Match: *` on Put Blob / Put Block List | `If-None-Match: *` on `PutObject` / `CompleteMultipartUpload` |
| Memory per write | one copy buffer | about `BlockSize` × (`MaxConcurrency` + 1), 40 MiB by default | one part (`PartSize`, 8 MiB by default); see [S3](#amazon-s3) for rounding |
| Prefix conflict (`a` and `a/b`) | refused with `ConflictError` | allowed | allowed |
| Case | insensitive on Windows and default macOS | sensitive | sensitive |

Provider behaviours are not identical and the contract does not pretend they are: entity tags, versioning, listing consistency and conditional-write support differ per service and per S3-compatible product. Run the contract suite against the service you deploy to.

### Local

`LocalObjectStoreOptions.RootPath` is a directory **dedicated to the store**. Objects live in `<root>/objects` and uploads are staged in `<root>/staging`, then published atomically:

- `objects` and `staging` must be real directories on **one volume**. A link, junction or mount point in either place is refused, because moving a file across volumes copies it and would break atomic publication.
- Symbolic links and junctions below `objects` are never followed, and are reported by listing as a `ForbiddenError`.
- Create-only is a no-replace move on Windows and a hard link on Linux and macOS. On Linux and macOS the first create-only write probes that the file system supports hard links; if it does not, create-only fails with `create_only_unsupported` instead of falling back.
- A killed writer leaves a staging file, never a published object. The store sweeps staging files older than `StaleStagingAge` (one day by default, `null` keeps them) once, on the first write.
- A key may not be a whole-segment prefix of another key (`a` and `a/b`), because a file cannot also be a directory. The local store refuses the second write with a `ConflictError`; the cloud stores accept both, so code that works on S3 can fail locally. Keys that differ only by case are the same file on Windows and default macOS.
- A segment is at most 255 UTF-8 bytes; the whole path must also fit the operating system's limit.

### Azure Blob Storage

```csharp
services.AddAzureBlobObjectStore(
    "archive",
    provider => provider.GetRequiredKeyedService<BlobContainerClient>("archive"),
    options => options.BasePrefix = StoragePrefix.Parse("v1/").GetValueOrThrow());
```

| Option | Default | Notes |
|---|---|---|
| `BasePrefix` | the root | Prepended to every key |
| `ListPageSize` | service default (`null`) | At most 5,000 |
| `FolderMarkers` | `Report` | `Ignore` skips zero-length "folder" blobs |
| `BlockSize` | 8 MiB | At most 1 GiB |
| `MaxConcurrency` | 4 | Concurrent staged blocks |

An object under one block is buffered and sent as one Put Blob. A larger or unknown-length object is staged as blocks and committed with `If-None-Match: *` on Put Block List only (staging blocks cannot conflict), so create-only holds at the commit. Peak memory is about `BlockSize` × (`MaxConcurrency` + 1).

The Azure SDK resumes an interrupted download by itself, about five times, pinned to the ETag the download opened with; a blob replaced in the meantime fails the read with `412 ConditionNotMet`. Deleting a blob that has snapshots is a `ConflictError` coded `SnapshotsPresent`. Accounts with a hierarchical namespace are untested.

### Amazon S3

```csharp
services.AddS3ObjectStore("exports", options =>
{
    options.Bucket = "acme-exports";
    options.BasePrefix = StoragePrefix.Parse("v1/").GetValueOrThrow();
});
```

The store uses `options.Client` or an unkeyed `IAmazonS3` from the container; an `(provider, options)` overload lets you resolve the client yourself.

| Option | Default | Notes |
|---|---|---|
| `Client` | the registered `IAmazonS3` | |
| `Bucket` | required | |
| `BasePrefix` | the root | Prepended to every key |
| `FolderMarkers` | `Report` | `Ignore` skips zero-length "folder" objects |
| `ListPageSize` | 1,000 | At most 1,000 |
| `PartSize` | 8 MiB | 5 MiB to 1 GiB; at most 10,000 parts |
| `MultipartChecksum` | CRC32 | Part checksum, named explicitly |
| `ExpectedBucketOwner` | none | The account that must own the bucket; sent on every request, so a bucket owned by someone else is refused with `ForbiddenError` |

**Uploads.** Input of unknown length that fits one part is sent with a bounded single `PutObject`. Anything larger, or a known length above the single-request limit, uses a multipart upload with create-only enforced when the upload completes (`If-None-Match: *` on `CompleteMultipartUpload`).

- **Size limits.** A known length that needs more than 10,000 parts gets larger parts automatically, up to 1 GiB each. Input of unknown length is limited to 10,000 × `PartSize` (about 78 GiB by default), because the store cannot choose a larger part once it has started. A declared length above the cap is refused with a `ValidationError` coded `content_too_large` before anything is sent, and bytes beyond the unknown-length limit fail the write with the same error; nothing is published either way. `S3ObjectStoreOptions.MaximumObjectSizeBytes` (10,000 GiB) is the provider's own cap, not the AWS quota: S3 allows larger objects, but the store buffers each part in memory.
- **Memory.** A write holds one part in memory at a time, but the buffer comes from the shared array pool, which rounds its size up to a power of two: budget up to twice `PartSize`, never more than 1 GiB. The first part of an unknown length is read into a buffer that grows by doubling, so a short object does not rent a whole part, and the old and the new buffer exist together for a moment while it grows. `PartSize` is the unit of memory, not a hard ceiling.
- **Failed multipart uploads.** After a failure or cancellation the store makes a best-effort attempt to abort the upload so its parts stop costing money. If the abort itself fails, the original error is still what the caller gets, and the store records the failure: the counter `darkpeak.functional.storage.multipart.abort.failures` (tags `darkpeak.functional.storage.provider` and `error.type`) and a `storage.multipart_abort_failed` event on the write's span. Neither carries a key, bucket, upload id or message. Add an [`AbortIncompleteMultipartUpload` lifecycle rule](https://docs.aws.amazon.com/AmazonS3/latest/userguide/mpu-abort-incomplete-mpu-lifecycle-config.html) to the bucket as the backstop for uploads that could not be aborted, for example after a crash.

**Missing key or missing bucket.** A `HEAD` answer of 404 has no body, so it cannot say whether the key or the bucket is missing. `FindAsync` then makes one `ListObjectsV2` request (`MaxKeys` of 1, the exact key as prefix) to tell them apart: a missing bucket is a `NotFoundError` with `ResourceType` `bucket`, and a denied or failed listing is an error, never "not found". The probe runs only for that ambiguous 404, never after a successful `HEAD` or a 403.

S3-compatible services differ in conditional writes, checksums and key rules. The repository's emulator run uses SDK default checksums against a local S3-compatible server; services that reject them can break multipart uploads, so run the contract suite against yours.

## Telemetry

Every registered store is wrapped with `WithTelemetry` (also available directly). Each operation starts a `storage.<operation>` span (tags `darkpeak.functional.storage.operation` and `darkpeak.functional.storage.provider`) and records the `darkpeak.functional.storage.operation.duration` histogram, with counters for transferred bytes (`darkpeak.functional.storage.transferred`) and ignored listing entries (`darkpeak.functional.storage.list.ignored`). They share the `DarkPeak.Functional` meter and activity source, so the [OpenTelemetry](telemetry.md) package subscribes to them with the rest. Keys and content are never recorded, and nothing is computed while no listener is subscribed. The S3 store adds the multipart abort counter and span event described [above](#amazon-s3) on the same meter and source.

## Testing

The shared contract suite lives in `tests/Shared/Storage` and is linked into every provider's test project, so the three providers are held to the same behaviour:

- **Local** runs everywhere, against a temporary root. The suite also runs the Unix publish path on Windows, and proves create-only across processes with a helper executable, including a writer killed mid-upload.
- **Azure Blob** runs against [Azurite](https://learn.microsoft.com/azure/storage/common/storage-use-azurite) when `DARKPEAK_AZURITE_BLOB_CONNECTION_STRING` is set (start Azurite with `--skipApiVersionCheck` unless its version supports the SDK's service version).
- **S3** runs against an S3-compatible emulator when `DARKPEAK_S3_EMULATOR_ENDPOINT` is set (and `DARKPEAK_S3_EMULATOR_PREFIX_CONFLICT=1` for one that refuses a prefix conflict, like a file-system-backed one). Leave `DARKPEAK_S3_EMULATOR_WHEN_REQUIRED` unset.
- **Real-cloud parity** is opt-in and never runs by default: set `DARKPEAK_STORAGE_PARITY=1` and `DARKPEAK_STORAGE_PARITY_RUN_ID` with `DARKPEAK_AZURE_BLOB_CONTAINER_URL` (Azure; a container URL with a SAS token is used as it is, any other URL with `DefaultAzureCredential`) and/or `DARKPEAK_S3_PARITY_BUCKET` (with optional `DARKPEAK_S3_PARITY_REGION`; credentials come from the SDK's default chain). Enabling parity without its inputs fails loudly, and every test writes under `parity/<run id>/`, which the suite deletes afterwards. The repository's manual `storage-parity.yml` workflow runs it.

Skipped fixtures show as skipped, not passed, in the test report. The repository's CI runs the local suite on Linux, macOS and Windows, the Azure suite against Azurite and the S3 suite against an S3-compatible gateway (versitygw); the opt-in parity workflow is started by hand.

## Notes

- **Emulators prove the contract, not the service.** A pass against Azurite or an S3-compatible emulator does not prove a real account behaves the same way; that is what opt-in parity is for.
- **Do not store a key that is a whole-segment prefix of another** if the code may run on a local disk.
- **Do not hand-roll** temp-file-then-rename, `Exists`-then-write, `MemoryStream` buffering to get a length, or paging loops: `PutAsync`, `WriteAsync`, `WriteMode.CreateOnly`, `contentLength` and `ListAsync` already do it correctly.
