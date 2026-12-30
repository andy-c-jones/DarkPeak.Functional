namespace DarkPeak.Functional.Storage.Tests.Shared;

/// <summary>
/// What a store under test is expected to do where providers legitimately differ. A provider's test class sets the
/// profile once; every other contract expectation applies to all of them.
/// </summary>
public sealed record StorageContractProfile
{
    /// <summary>
    /// Gets whether the store enforces <see cref="WriteMode.CreateOnly"/>. Every shipped store does. A store that
    /// cannot must fail explicitly instead.
    /// </summary>
    public bool HonorsCreateOnly { get; init; } = true;

    /// <summary>
    /// Gets whether the store refuses a key that is also a prefix of another key (and the reverse) with a
    /// <see cref="ConflictError"/>. A file system does; Azure Blob Storage and Amazon S3 store both.
    /// </summary>
    public bool EnforcesPrefixConflict { get; init; }

    /// <summary>
    /// Gets whether the store is empty and dedicated, so listing <see cref="StoragePrefix.Root"/> may be asserted.
    /// </summary>
    public bool IsolatedRoot { get; init; }

    /// <summary>
    /// Gets how many keys make a listing span more than one provider page. 1,000 is the page size of Amazon S3 and
    /// Azure Blob Storage, so the default is a little above it.
    /// </summary>
    public int ListPageKeys { get; init; } = 1100;

    /// <summary>
    /// Gets the size of the large-upload test. Raise it for a provider whose multipart threshold is higher, lower it
    /// against an emulator that is slow.
    /// </summary>
    public long LargeUploadBytes { get; init; } = 24L * 1024 * 1024;
}
