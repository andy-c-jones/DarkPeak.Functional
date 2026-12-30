# Object storage (local files, Azure Blob Storage, Amazon S3)

Use when code stores, reads, lists or deletes whole objects by key and may run on a local directory, Azure Blob Storage or Amazon S3. `IObjectStore` is one small key-based contract with streaming reads and writes, and the three providers implement it natively, each in its own package. Code written against the interface moves between them without changes.

Add: `dotnet add package DarkPeak.Functional.Storage` (contract and local store), then `DarkPeak.Functional.Storage.AzureBlobs` and/or `DarkPeak.Functional.Storage.S3` for the cloud providers. The cloud packages bring their SDK; the core package depends on nothing but `DarkPeak.Functional`.

| Need | API | Notes |
|---|---|---|
| Build a key or prefix | `StorageKey.Parse(text)`, `StoragePrefix.Parse("reports/")`, `StoragePrefix.Root` | Both return `Result<_, Error>`. Parsing checks syntax only (1 to 1,024 UTF-8 bytes, NFC, no empty segment, no `.`/`..`, no control character or `\ : * ? " < > \|`, no trailing `.` or space, no Windows device name). Provider limits (base prefix, Azure segments, local path length) are checked when the key is used and fail with a `ValidationError` coded `key_budget_exceeded` |
| Write from a callback | `store.WriteAsync(key, WriteMode, async (stream, token) => ..., ct)` | The stream is write-only and cannot seek; the object is complete when the task completes. Nothing is published if the callback throws |
| Write an existing stream | `store.PutAsync(key, stream, WriteMode, contentLength, ct)` | The store reads from the current position to the end and never rewinds or disposes it. Non-seekable input is fine and is buffered in bounded pieces. `contentLength` is optional and checked |
| Read | `store.ReadAsync(key, async content => ..., ct)` | Opens, runs your consumer and always disposes. `OpenReadAsync` returns an `ObjectContent` you must dispose |
| Look up without reading | `store.FindAsync(key, ct)` | `Result<Option<ObjectInfo>, Error>`: a missing key is `None`, not an error |
| Delete | `store.DeleteAsync(key, ct)` | Succeeds whether or not the key held an object, so it is safe to repeat |
| List | `store.ListAsync(prefix, ct)` | `IAsyncEnumerable<Result<ObjectInfo, Error>>`, recursive, unordered, paging hidden. Collect with `SequenceAsync` |
| Register | `AddLocalObjectStore(key, ...)`, `AddAzureBlobObjectStore(key, ...)`, `AddS3ObjectStore(key, ...)` | Keyed singletons, wrapped with telemetry. Resolve with `[FromKeyedServices("name")]` or `GetRequiredKeyedService<IObjectStore>(key)` |
| Errors as JSON | `new JsonSerializerOptions().AddStorageErrorTypes()` | Registers `StorageError` (`storage`) next to the core errors |

`WriteMode` has no default: `CreateOnly` stores only if the key is free and otherwise fails with `ConflictError`; `Replace` replaces. Say which one you mean.

```csharp
// Create-only: a second publish of the same id is a ConflictError, never a silent overwrite.
// The callback writes straight into the store, so the JSON is never held in memory as a whole.
// Nothing is published if the callback throws, even after it wrote bytes.
public static Task<Result<Unit, Error>> PublishAsync(
    IObjectStore store, Report report, CancellationToken cancellationToken) =>
    KeyFor(report.Id).BindAsync(key => store.WriteAsync(
        key,
        WriteMode.CreateOnly,
        stream => JsonSerializer.SerializeAsync(stream, report, cancellationToken: cancellationToken),
        cancellationToken));
```

```csharp
// A body that already is a stream, such as an HTTP request: pass its length when it is known. The store reads
// from the current position to the end and never disposes the stream.
public static Task<Result<Unit, Error>> PublishDocumentAsync(
    IObjectStore store, string reportId, Stream document, long? contentLength, CancellationToken cancellationToken) =>
    KeyFor(reportId).BindAsync(key => store.PutAsync(key, document, WriteMode.CreateOnly, contentLength, cancellationToken));
```

```csharp
// ReadAsync disposes the content and its connection, so the reader leaves the stream open.
public static Task<Result<string, Error>> ReadTextAsync(
    IObjectStore store, string reportId, CancellationToken cancellationToken) =>
    KeyFor(reportId).BindAsync(key => store.ReadAsync(
        key,
        async content =>
        {
            using var reader = new StreamReader(
                content.Stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: -1, leaveOpen: true);

            return Result.Success<string, Error>(await reader.ReadToEndAsync(cancellationToken));
        },
        cancellationToken));
```

```csharp
// A missing object is an Option, not an error.
public static Task<Result<bool, Error>> ExistsAsync(
    IObjectStore store, string reportId, CancellationToken cancellationToken) =>
    KeyFor(reportId)
        .BindAsync(key => store.FindAsync(key, cancellationToken))
        .Map(found => found.IsSome);

// Listing is a stream of Results; SequenceAsync stops at the first failure.
public static Task<Result<IReadOnlyList<ObjectInfo>, Error>> ListAsync(
    IObjectStore store, CancellationToken cancellationToken) =>
    StoragePrefix.Parse("reports/")
        .BindAsync(prefix => store.ListAsync(prefix, cancellationToken).SequenceAsync(cancellationToken));

// Deleting a key that holds nothing succeeds, so removal is safe to repeat.
public static Task<Result<Unit, Error>> RemoveAsync(
    IObjectStore store, string reportId, CancellationToken cancellationToken) =>
    KeyFor(reportId).BindAsync(key => store.DeleteAsync(key, cancellationToken));
```

```csharp
// Only reads are retried: they are idempotent, and a retried create-only write could conflict with its own earlier
// success. A request that times out is a TimeoutError, not a StorageError, so the predicate names both. The caller's
// token goes to Retry itself, so cancelling also ends the wait between attempts.
public static Task<Result<string, Error>> ReadTextWithRetryAsync(
    IObjectStore store, string reportId, CancellationToken cancellationToken) =>
    Retry.WithMaxAttempts(3)
        .WithRetryWhen(error => error is TimeoutError or StorageError { IsTransient: true })
        .ExecuteAsync(token => ReadTextAsync(store, reportId, token), cancellationToken);

public static string Describe(Result<Unit, Error> result) => result switch
{
    Success<Unit, Error> => "stored",
    Failure<Unit, Error>(ConflictError) => "already exists",
    Failure<Unit, Error>(NotFoundError) => "the container or bucket is missing",
    Failure<Unit, Error>(ForbiddenError or UnauthorizedError) => "access denied",
    Failure<Unit, Error>(TimeoutError) => "the request timed out",
        Failure<Unit, Error>(StorageError { IsTransient: true }) => "try again later",
    Failure<Unit, Error>(var error) => error.Message,
};
```

```csharp
// One keyed registration per store. ReportArchive does not change when the store does.
public static class StorageWiring
{
    public static IServiceCollection AddStores(this IServiceCollection services) => services
        .AddLocalObjectStore("uploads", options => options.RootPath = "/var/lib/app/uploads")
        .AddAzureBlobObjectStore("archive", provider => provider.GetRequiredKeyedService<BlobContainerClient>("archive"))
        .AddS3ObjectStore("exports", options =>
        {
            options.Bucket = "acme-exports";
            options.BasePrefix = StoragePrefix.Parse("v1/").GetValueOrThrow();
        });
```

## What the contract promises

- **No partial object.** After a write, the key holds the old object or the complete new one, also when the source fails after producing bytes, the declared length is wrong or the caller cancels. After a failed or cancelled write on a cloud store the write may still have committed, because its acknowledgement can be lost, and `FindAsync` cannot say whose object it is.
- **Create-only is atomic or it fails.** `CreateOnly` uses the provider's conditional write (`If-None-Match: *` on Azure and S3, a no-replace move or hard link on a local disk). Where that cannot be guaranteed the write fails with a `StorageError` coded `create_only_unsupported`; there is never a check-then-overwrite fallback.
- **Cancellation is not a failure, and your exceptions are not the store's.** When your token is cancelled the operation throws `OperationCanceledException`. An exception your own source stream or callback throws propagates unchanged, including an `OperationCanceledException` it throws by itself while your token is live; neither becomes a `Failure`. A request to the service that times out is a `TimeoutError` failure, not a `StorageError`.
- **Not found versus access denied.** A missing object is `NotFoundError` (`ResourceType` `object`) on open and `None` on find; a missing container, bucket or directory is `NotFoundError` with another `ResourceType`. Without list permission S3 answers 403 for a missing key, so `FindAsync` returns `ForbiddenError` there.
- **A read can fail after it opened.** The stream throws `StorageStreamException` carrying a `StorageError`; `ReadAsync` turns that into a `Failure`.
- **Listing never skips silently.** An entry that cannot be a key (a name that breaks the key syntax, a zero-length "folder" marker, a link) arrives as a non-terminal `Failure` (`ValidationError` coded `unrepresentable_key`, or `ForbiddenError` for a link) and listing continues. Set `FolderMarkers = FolderMarkerHandling.Ignore` to skip only folder markers. A service failure ends the stream as its last element.
- **Delete never deletes history.** It removes the current object only: a blob with snapshots returns a `ConflictError` coded `SnapshotsPresent` and stays; a versioned S3 bucket gets a delete marker.

## Providers

| | Local (`LocalObjectStore`) | Azure Blob (`AzureBlobObjectStore`) | S3 (`S3ObjectStore`) |
|---|---|---|---|
| Provider name (`StorageError.Provider`) | `local` | `azure-blob` | `s3` |
| Scope | root directory (`RootPath`) | the `BlobContainerClient` you supply | the bucket in `S3ObjectStoreOptions.Bucket` and the `IAmazonS3` you supply |
| `BasePrefix` | none: `RootPath` is the scope | optional | optional |
| Client and credentials | none | yours; the store never creates, disposes or deletes it | yours; the store never creates, disposes or deletes it |
| Create-only | no-replace move (Windows) or hard link (Linux, macOS) | `If-None-Match: *` on Put Blob / Put Block List | `If-None-Match: *` on `PutObject` / `CompleteMultipartUpload` |
| Memory per write (a budget, not a hard ceiling) | one copy buffer | on the order of `BlockSize` x (`MaxConcurrency` + 1), plus a pooled first-block buffer | about one part (`PartSize`) in a pooled buffer that the array pool rounds up |
| Prefix conflict (`a` and `a/b`) | refused with `ConflictError` | allowed | allowed |
| Case | case-insensitive on Windows and default macOS | case-sensitive | case-sensitive |

- **Local:** dedicate the root to the store. Objects live in `<root>/objects` and uploads are staged in `<root>/staging` on the same volume, then published atomically; a killed writer leaves only a staging file, swept after `StaleStagingAge` (one day by default). `objects` and `staging` must be real directories on one volume, because moving a file across volumes copies it. A symbolic link or junction there is refused, but a mount point or bind mount cannot be detected: keeping both on one volume is a requirement of a trusted deployment. Symbolic links and junctions under `objects` are never followed. A segment is at most 255 UTF-8 bytes. A reader keeps a consistent view while the object is replaced or deleted.
- **Azure:** an object that fits in one block (up to and including `BlockSize`, 8 MiB by default) is buffered and sent as one Put Blob, declared length or not (unknown-length input is read up to one block plus one byte to tell); a larger one is staged as blocks and committed with `If-None-Match: *` on Put Block List only. The SDK resumes an interrupted download itself, pinned to the blob's ETag, so a blob replaced mid-read surfaces as `412 ConditionNotMet`. Hierarchical-namespace accounts are untested. `AddAzureBlobObjectStore(serviceKey, containerFactory, configure)` takes the container from a factory.
- **S3:** input of unknown length that fits one part is sent with a bounded single `PutObject`; anything larger, or a known length above the single-request limit, uses a multipart upload, with the part checksum named explicitly (`MultipartChecksum`, CRC32 by default) and create-only enforced at completion. A known length that needs more than 10,000 parts gets larger parts (up to 1 GiB); an unknown length is limited to 10,000 x `PartSize` (about 78 GiB by default). Over a limit the write fails with a `ValidationError` coded `content_too_large` and publishes nothing; `S3ObjectStoreOptions.MaximumObjectSizeBytes` (10,000 GiB) is the store's cap, not the AWS quota. A write holds one part at a time in a pooled buffer that is rounded up to a power of two, and the buffer briefly doubles while an unknown length grows, so `PartSize` is the unit to budget, not a hard ceiling. `AddS3ObjectStore(serviceKey, options => ...)` uses `options.Client` or an unkeyed `IAmazonS3`. A `HEAD` 404 cannot say whether the key or the bucket is missing, so `FindAsync` then makes one `ListObjectsV2` (`MaxKeys` 1): a missing bucket is `NotFoundError` with `ResourceType` `bucket`, and a denied listing is an error, never "not found". If aborting a failed multipart upload also fails, the caller still gets the original error, and the store counts it (`darkpeak.functional.storage.multipart.abort.failures`, span event `storage.multipart_abort_failed`): add an `AbortIncompleteMultipartUpload` lifecycle rule to the bucket. S3-compatible services differ in conditional writes, checksums and key rules; run the contract suite against yours before relying on it.
- **Telemetry:** every registered store is wrapped with `WithTelemetry`: a `storage.<operation>` span, the `darkpeak.functional.storage.operation.duration` histogram and byte and listing counters, under the shared `DarkPeak.Functional` meter and activity source. Keys and content are never recorded.

## Do not hand-roll

- Writing to a temp file, then renaming or copying it into place; use `PutAsync` or `WriteAsync`, which publish atomically.
- `File.Exists` or `FindAsync` followed by a write to avoid overwriting; use `WriteMode.CreateOnly`, which is atomic.
- Buffering a whole object in a `MemoryStream` to get a length or a seekable stream; pass `contentLength` or use the `WriteAsync` callback.
- Catching exceptions from the SDK or `System.IO` to build errors; the stores already map them to `NotFoundError`, `ConflictError`, `ForbiddenError` and `StorageError`.
- Paging loops over `ListObjectsV2`, `GetBlobsAsync` or `Directory.EnumerateFiles`; use `ListAsync`.
- Retrying a write in a loop; a retried create-only write can conflict with its own earlier success. Retry only reads, with `TimeoutError or StorageError { IsTransient: true }` (a request timeout is a `TimeoutError`, not a `StorageError`).

## Gotchas

- Dispose the `ObjectContent` that `OpenReadAsync` returns (it owns the stream and the connection), or use `ReadAsync`, which does it for you. Leave `content.Stream` open when a reader wraps it (`leaveOpen: true`).
- After `PutAsync` returns, the source stream's position is unspecified, so a retry has to reopen the source.
- Success from `PutAsync` and `WriteAsync` carries no metadata; call `FindAsync` for the stored length.
- `ListAsync` has no order and no snapshot across pages. Treat it as eventually consistent while writers are active.
- `StoragePrefix` aligns on whole segments: `reports/` never matches `reports-old/x`.
- Do not store a key that is a whole-segment prefix of another key (`a` and `a/b`): a local disk refuses it, and the cloud providers accept it, so code that works on S3 can fail locally.
- Keys that differ only by case are distinct on Azure and S3 and the same file on Windows and default macOS.
- `Error.Metadata` is read-only. Provider error codes, such as `SnapshotsPresent`, are in `Error.Code`, not in a separate property.

API index: `IObjectStore`, `ObjectContent`, `ObjectInfo`, `WriteMode`, `StorageKey`, `StoragePrefix`, `StorageError`, `StorageErrors`, `StorageStreamException`, `StorageReadStream`, `UploadSource`, `FolderMarkerHandling`, `StorageNaming`, `StorageListing`, `ObjectStoreExtensions`, `ReadAsync`, `WriteAsync`, `ObjectStoreServiceCollectionExtensions`, `AddObjectStore`, `ObjectStoreTelemetryExtensions`, `WithTelemetry`, `StorageJsonSerializerOptionsExtensions`, `AddStorageErrorTypes`, `LocalObjectStore`, `LocalObjectStoreOptions`, `LocalObjectStoreServiceCollectionExtensions`, `AddLocalObjectStore`, `AzureBlobObjectStore`, `AzureBlobObjectStoreOptions`, `AzureBlobObjectStoreServiceCollectionExtensions`, `AddAzureBlobObjectStore`, `S3ObjectStore`, `S3ObjectStoreOptions`, `S3ObjectStoreServiceCollectionExtensions`, `AddS3ObjectStore`; provider authors only: `ToProviderName`, `ToProviderPrefix`, `FromProviderName`, `ToResult`, `ScopeNotFound`, `ObjectNotFound`, `Conflict`, `Forbidden`, `Unauthorized`, `Timeout`, `KeyBudgetExceeded`, `ContentLengthMismatch`, `UnrepresentableKey`, `CreateOnlyUnsupported`, `Other`
