namespace DarkPeak.Functional.Storage.Local;

/// <summary>
/// Settings for a <see cref="LocalObjectStore"/>.
/// </summary>
public sealed class LocalObjectStoreOptions
{
    /// <summary>
    /// Gets or sets the directory the store lives in. Dedicate it to the store: objects are kept in an <c>objects</c>
    /// folder inside it and uploads are staged in a <c>staging</c> folder next to that, so a publish never crosses a
    /// file system. Both must be real directories on one volume, because moving a file between volumes copies it. A
    /// store whose <c>objects</c> or <c>staging</c> folder is a symbolic link or junction is refused; a mount point or
    /// bind mount cannot be detected, so keeping the root on one volume is a requirement of a trusted deployment. There
    /// is no base prefix: the root directory is the scope of a local store. A missing directory is created by the first
    /// write; reads of a missing directory fail with a <see cref="NotFoundError"/>.
    /// </summary>
    public string RootPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets how old a leftover staging file has to be before the store removes it. A writer that was killed
    /// leaves its staging file behind (never a published object); the store sweeps those once, on the first write.
    /// <c>null</c> keeps them. The default is one day.
    /// </summary>
    public TimeSpan? StaleStagingAge { get; set; } = TimeSpan.FromDays(1);
}
