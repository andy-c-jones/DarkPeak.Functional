using System.Text;
using System.Text.Json;
using Amazon.S3;
using Azure.Storage.Blobs;
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Storage;
using DarkPeak.Functional.Storage.AzureBlobs;
using DarkPeak.Functional.Storage.Local;
using DarkPeak.Functional.Storage.S3;
using Microsoft.Extensions.DependencyInjection;

namespace Examples.Storage;

public sealed record Report(string Id, string Title, IReadOnlyList<string> Lines);

public static class ReportArchive
{
    private static Result<StorageKey, Error> KeyFor(string reportId) =>
        StorageKey.Parse($"reports/{reportId}.json");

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

    // A body that already is a stream, such as an HTTP request: pass its length when it is known. The store reads
    // from the current position to the end and never disposes the stream.
    public static Task<Result<Unit, Error>> PublishDocumentAsync(
        IObjectStore store, string reportId, Stream document, long? contentLength, CancellationToken cancellationToken) =>
        KeyFor(reportId).BindAsync(key => store.PutAsync(key, document, WriteMode.CreateOnly, contentLength, cancellationToken));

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
}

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

    // The S3 store uses the IAmazonS3 that is registered without a key, unless options.Client is set.
    public static IServiceCollection AddS3Client(this IServiceCollection services) =>
        services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client());

    // The key is the registration's key: [FromKeyedServices("archive")] works in a constructor as well.
    public static IObjectStore Archive(this IServiceProvider provider) =>
        provider.GetRequiredKeyedService<IObjectStore>("archive");

    // Storage errors round-trip through System.Text.Json like the core errors, after one registration.
    public static JsonSerializerOptions StorageJson() => new JsonSerializerOptions().AddStorageErrorTypes();
}
