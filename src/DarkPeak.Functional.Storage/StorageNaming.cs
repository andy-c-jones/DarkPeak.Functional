using System.Text;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// What a store's listing does with a zero-length entry whose name ends in <c>/</c>, the "folder" markers that the
/// Amazon S3 console and some tools create.
/// </summary>
public enum FolderMarkerHandling
{
    /// <summary>
    /// Report each one as a non-terminal failure (<see cref="StorageErrors.UnrepresentableKeyCode"/>). This is the
    /// default: nothing is skipped silently.
    /// </summary>
    Report = 0,

    /// <summary>
    /// Skip them, and only them: zero-length names that end in <c>/</c>. Every other key that cannot be represented is
    /// still reported. Each skipped marker is counted by the <c>darkpeak.functional.storage.list.ignored</c> metric.
    /// </summary>
    Ignore = 1,
}

/// <summary>
/// For provider implementers: maps between a store's own names and <see cref="StorageKey"/>s, so every provider
/// applies a base prefix and its length budget the same way.
/// </summary>
public static class StorageNaming
{
    /// <summary>
    /// Builds the name a provider stores an object under: the base prefix followed by the key.
    /// </summary>
    /// <param name="basePrefix">The store's base prefix, or <see cref="StoragePrefix.Root"/>.</param>
    /// <param name="key">The key.</param>
    /// <param name="maxUtf8Bytes">The provider's name limit in UTF-8 bytes; 1,024 for Azure Blob Storage and Amazon S3.</param>
    /// <returns>The provider name, or a <see cref="ValidationError"/> (<c>key_budget_exceeded</c>) when the base prefix and key together are too long.</returns>
    public static Result<string, Error> ToProviderName(StoragePrefix basePrefix, StorageKey key, int maxUtf8Bytes = 1024)
    {
        var name = basePrefix.Value + key.Value;
        var bytes = Encoding.UTF8.GetByteCount(name);
        return bytes <= maxUtf8Bytes
            ? Result.Success<string, Error>(name)
            : Result.Failure<string, Error>(StorageErrors.KeyBudgetExceeded(
                key, $"with the base prefix it is {bytes} UTF-8 bytes and the limit is {maxUtf8Bytes}"));
    }

    /// <summary>
    /// Builds the prefix to list: the base prefix followed by <paramref name="prefix"/>.
    /// </summary>
    /// <param name="basePrefix">The store's base prefix, or <see cref="StoragePrefix.Root"/>.</param>
    /// <param name="prefix">The requested prefix.</param>
    public static string ToProviderPrefix(StoragePrefix basePrefix, StoragePrefix prefix) => basePrefix.Value + prefix.Value;

    /// <summary>
    /// Turns a name the provider reported back into a key, removing the base prefix.
    /// </summary>
    /// <param name="basePrefix">The store's base prefix, or <see cref="StoragePrefix.Root"/>.</param>
    /// <param name="providerName">The name as the provider reports it.</param>
    /// <returns>The key, or a <see cref="ValidationError"/> (<c>unrepresentable_key</c>) naming the rule it breaks.</returns>
    public static Result<StorageKey, Error> FromProviderName(StoragePrefix basePrefix, string providerName)
    {
        if (!providerName.StartsWith(basePrefix.Value, StringComparison.Ordinal))
        {
            return Result.Failure<StorageKey, Error>(StorageErrors.UnrepresentableKey(
                providerName, "is outside the store's base prefix"));
        }

        var relative = providerName[basePrefix.Value.Length..];
        var problem = StorageKeySyntax.Validate(relative);
        if (problem is not null)
        {
            return Result.Failure<StorageKey, Error>(StorageErrors.UnrepresentableKey(providerName, problem));
        }

        // Validate already accepted it, so Parse cannot fail here.
        return StorageKey.Parse(relative);
    }
}

/// <summary>
/// For provider implementers: turns the entries of a provider listing into the results <see cref="IObjectStore.ListAsync"/>
/// returns, so no store skips a key silently.
/// </summary>
public static class StorageListing
{
    /// <summary>
    /// Converts one listed entry.
    /// </summary>
    /// <param name="provider">The provider name, used for the ignored-marker metric.</param>
    /// <param name="basePrefix">The store's base prefix, or <see cref="StoragePrefix.Root"/>.</param>
    /// <param name="providerName">The entry's name as the provider reports it.</param>
    /// <param name="length">The entry's size in bytes.</param>
    /// <param name="lastModified">When the entry was last written.</param>
    /// <param name="folderMarkers">What to do with a folder marker.</param>
    /// <returns>
    /// The <see cref="ObjectInfo"/>; a non-terminal failure for an entry the syntax cannot represent; or <c>null</c>
    /// only for a folder marker that <paramref name="folderMarkers"/> says to ignore.
    /// </returns>
    public static Result<ObjectInfo, Error>? ToResult(
        string provider,
        StoragePrefix basePrefix,
        string providerName,
        long length,
        DateTimeOffset lastModified,
        FolderMarkerHandling folderMarkers = FolderMarkerHandling.Report)
    {
        if (folderMarkers == FolderMarkerHandling.Ignore && length == 0 && providerName.EndsWith('/'))
        {
            StorageTelemetry.RecordIgnoredFolderMarker(provider);
            return null;
        }

        return StorageNaming.FromProviderName(basePrefix, providerName)
            .Map(key => new ObjectInfo(key, length, lastModified));
    }
}
