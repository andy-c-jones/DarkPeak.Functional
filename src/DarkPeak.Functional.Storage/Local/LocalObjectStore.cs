using System.Runtime.CompilerServices;
using System.Text;

namespace DarkPeak.Functional.Storage.Local;

/// <summary>
/// An <see cref="IObjectStore"/> over a directory on the local file system, with no dependency beyond the .NET base
/// class library. Keys map to paths below <c>&lt;root&gt;/objects</c>, one directory per segment.
/// </summary>
/// <remarks>
/// <para>
/// <b>Writes never publish a partial object.</b> The content is copied to a file in <c>&lt;root&gt;/staging</c>, on the same
/// file system, and only then moved to its final name. The <c>objects</c> and <c>staging</c> directories must be real
/// directories on one volume: moving a file across volumes copies it, which is not atomic. The store refuses a
/// symbolic link or junction (a reparse point) in either place, but it cannot detect a mount point or bind mount, so
/// keeping both on one volume is a requirement of a trusted deployment, not something the store verifies. Dedicate the
/// root to the store. If the source fails, the declared length is wrong, the caller
/// cancels or the process is killed, the object path is untouched; a killed process leaves only a staging file, which
/// the store sweeps later (<see cref="LocalObjectStoreOptions.StaleStagingAge"/>).
/// </para>
/// <para>
/// <b>Create-only is atomic.</b> On Windows the staged file is moved without overwriting, which fails if the name is
/// taken. On Linux and macOS it is hard-linked (<c>File.CreateHardLink</c>, <c>link(2)</c>), which fails if the name is taken
/// and is the one portable no-replace publish. A file system that cannot hard-link (some network and FAT-style
/// volumes) fails <see cref="WriteMode.CreateOnly"/> explicitly with a <see cref="StorageError"/> (code
/// <see cref="StorageErrors.CreateOnlyUnsupportedCode"/>); there is no check-then-overwrite fallback.
/// <see cref="WriteMode.Replace"/> uses <c>File.Replace</c> on Windows and <c>rename(2)</c> elsewhere, so a reader sees the old or the
/// new object, never a mix. Both are atomic on one machine; durability across a power loss is not promised.
/// </para>
/// <para>
/// <b>Keys are contained.</b> Key syntax already forbids <c>..</c>, separators and drive syntax; the store also checks
/// that the full path stays inside <c>objects</c> and refuses to follow symbolic links or junctions found under it
/// (a <see cref="ForbiddenError"/>; listings report them as failures). Each segment is limited to 255 UTF-8 bytes, and a
/// path the file system cannot hold is a <see cref="ValidationError"/> (<c>key_budget_exceeded</c>).
/// </para>
/// <para>
/// <b>A file system is not flat.</b> An object cannot be both a file and a directory, so <c>a</c> and <c>a/b</c> cannot
/// both exist: the second write fails with a <see cref="ConflictError"/>. On a case-insensitive file system (Windows,
/// default macOS) keys that differ only by case are the same object: <see cref="WriteMode.CreateOnly"/> reports the conflict.
/// </para>
/// <para>
/// Delete removes empty directories left behind. Listing walks the tree and reports, without stopping, entries it
/// cannot represent as keys or that are links.
/// </para>
/// </remarks>
public sealed class LocalObjectStore : IObjectStore
{
    /// <summary>
    /// The provider name used in telemetry and errors: <c>local</c>.
    /// </summary>
    public const string ProviderName = "local";

    private const string IoErrorCode = "io_error";
    private const string SharingViolationCode = "sharing_violation";
    private const int MaxSegmentBytes = 255;
    private const int CopyBufferSize = 81920;
    private const int PublishAttempts = 16;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string _root;
    private readonly string _objects;
    private readonly string _staging;
    private readonly TimeSpan? _staleStagingAge;
    private int _stagingSwept;
    private int _linkSupport;

    /// <summary>
    /// Creates a store rooted at <paramref name="options"/>.<see cref="LocalObjectStoreOptions.RootPath"/>. Nothing is
    /// touched on disk until the first operation.
    /// </summary>
    /// <param name="options">The settings.</param>
    public LocalObjectStore(LocalObjectStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootPath))
        {
            throw new ArgumentException("The root path is required.", nameof(options));
        }

        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootPath));
        _objects = Path.Combine(_root, "objects");
        _staging = Path.Combine(_root, "staging");
        _staleStagingAge = options.StaleStagingAge;
    }

    /// <summary>
    /// Creates a store rooted at <paramref name="rootPath"/> with the default settings.
    /// </summary>
    /// <param name="rootPath">The directory to store objects in.</param>
    public LocalObjectStore(string rootPath)
        : this(new LocalObjectStoreOptions { RootPath = rootPath })
    {
    }

    /// <summary>
    /// Gets the full path of the store's root directory.
    /// </summary>
    public string RootPath => _root;

    // Windows publishes a new object with a non-overwriting move; other systems with a hard link. On Unix,
    // File.Move(overwrite: false) is not an atomic no-replace (two racing writers both succeeded on Linux and macOS in
    // CI), which is why it is never used there. Tests switch the hard link on to run it where the move also exists.
    internal bool HardLinkPublish { get; init; } = !OperatingSystem.IsWindows();

    /// <inheritdoc />
    public async Task<Result<Unit, Error>> PutAsync(
        StorageKey key,
        Stream content,
        WriteMode mode,
        long? contentLength = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(content);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var source = new UploadSource(content, contentLength, cancellationToken);

        if (!TryResolve(key, out var destination, out var resolveError))
        {
            return Result.Failure<Unit, Error>(resolveError);
        }

        var (presence, inspectError) = Inspect(key, Segments(key));
        if (inspectError is not null)
        {
            return Result.Failure<Unit, Error>(inspectError);
        }

        if (presence == Presence.BlockedByFile)
        {
            return Result.Failure<Unit, Error>(StorageErrors.Conflict(
                key, "An object already exists under a shorter part of this key, and a file system cannot hold both."));
        }

        if (presence == Presence.Directory && !TryRemoveEmptyDirectory(destination))
        {
            return Result.Failure<Unit, Error>(StorageErrors.Conflict(
                key, "Other objects exist under this key as a prefix, and a file system cannot hold both."));
        }

        var staged = Path.Combine(_staging, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (PrepareDirectories() is { } prepareError)
            {
                return Result.Failure<Unit, Error>(prepareError);
            }

            if (mode == WriteMode.CreateOnly && EnsureCreateOnlySupported() is { } unsupported)
            {
                return Result.Failure<Unit, Error>(unsupported);
            }

            var file = new FileStream(
                staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (file.ConfigureAwait(false))
            {
                await source.CopyToAsync(file, CopyBufferSize, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (source.VerifyComplete() is { } mismatch)
            {
                return Result.Failure<Unit, Error>(mismatch);
            }

            return await PublishAsync(key, staged, destination, mode, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            source.ThrowIfSourceFailed();
            if (source.LengthError is { } lengthError)
            {
                return Result.Failure<Unit, Error>(lengthError);
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            if (MapIo(ex, key) is { } mapped)
            {
                return Result.Failure<Unit, Error>(mapped);
            }

            throw;
        }
        finally
        {
            TryDelete(staged);
        }
    }

    /// <inheritdoc />
    public Task<Result<ObjectContent, Error>> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(OpenRead(key));
    }

    /// <inheritdoc />
    public Task<Result<Option<ObjectInfo>, Error>> FindAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Find(key));
    }

    /// <inheritdoc />
    public Task<Result<Unit, Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        return DeleteObjectAsync(key, cancellationToken);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<Result<ObjectInfo, Error>> ListAsync(
        StoragePrefix prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(_root))
        {
            yield return Result.Failure<ObjectInfo, Error>(MissingScope());
            yield break;
        }

        var start = StartOfListing(prefix, out var startError);
        if (startError is not null)
        {
            yield return Result.Failure<ObjectInfo, Error>(startError);
            yield break;
        }

        if (start is null)
        {
            yield break;
        }

        var pending = new Stack<(string Directory, string Relative)>();
        pending.Push((start, prefix.Value));
        var seen = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, relative) = pending.Pop();

            // Entries are read one at a time, so a large directory does not have to fit in memory and cancellation
            // is seen between entries. A directory that cannot be read is reported and listing goes on.
            IEnumerator<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().GetEnumerator();
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                continue;
            }

            using (entries)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    FileSystemInfo? entry = null;
                    Error? directoryError = null;
                    var finished = false;
                    try
                    {
                        if (entries.MoveNext())
                        {
                            entry = entries.Current;
                        }
                        else
                        {
                            finished = true;
                        }
                    }
                    catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
                    {
                        finished = true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        directoryError = StorageErrors.Forbidden("A directory could not be read.", relative);
                    }
                    catch (IOException)
                    {
                        directoryError = StorageErrors.Other(ProviderName, "A directory could not be read.", IoErrorCode, null, isTransient: false);
                    }

                    if (directoryError is not null)
                    {
                        yield return Result.Failure<ObjectInfo, Error>(directoryError);
                        break;
                    }

                    if (finished || entry is null)
                    {
                        break;
                    }

                    if (++seen % 256 == 0)
                    {
                        await Task.Yield();
                    }

                    var name = relative + entry.Name;
                    if (IsLink(entry))
                    {
                        yield return Result.Failure<ObjectInfo, Error>(StorageErrors.Forbidden(
                            "The local store does not follow symbolic links.", name));
                        continue;
                    }

                    if (entry is DirectoryInfo)
                    {
                        pending.Push((entry.FullName, name + "/"));
                        continue;
                    }

                    if (entry is FileInfo file)
                    {
                        var length = SafeLength(file);
                        if (length is null)
                        {
                            continue;
                        }

                        var listed = StorageListing.ToResult(
                            ProviderName, StoragePrefix.Root, name, length.Value, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
                        if (listed is not null)
                        {
                            yield return listed;
                        }
                    }
                }
            }
        }
    }

    private static long? SafeLength(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Deleted while the listing was running.
            return null;
        }
    }

    private Result<ObjectContent, Error> OpenRead(StorageKey key)
    {
        if (!Directory.Exists(_root))
        {
            return Result.Failure<ObjectContent, Error>(MissingScope());
        }

        if (!TryResolve(key, out var path, out var resolveError))
        {
            return Result.Failure<ObjectContent, Error>(resolveError);
        }

        var (presence, error) = Inspect(key, Segments(key));
        if (error is not null)
        {
            return Result.Failure<ObjectContent, Error>(error);
        }

        if (presence != Presence.File)
        {
            return Result.Failure<ObjectContent, Error>(StorageErrors.ObjectNotFound(key));
        }

        FileStream? stream = null;
        try
        {
            // Deleting or replacing the file while a reader has it open must not fail: share Delete.
            stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

            // Length and time come from the handle that was opened, so they describe the content the reader will get
            // even if the name is replaced right now.
            var info = new ObjectInfo(key, stream.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(stream.SafeFileHandle), TimeSpan.Zero));
            var content = new ObjectContent(info, new StorageReadStream(stream, MapReadFailure));
            stream = null;
            return Result.Success<ObjectContent, Error>(content);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result.Failure<ObjectContent, Error>(StorageErrors.ObjectNotFound(key));
        }
        catch (UnauthorizedAccessException) when (Directory.Exists(path))
        {
            return Result.Failure<ObjectContent, Error>(StorageErrors.ObjectNotFound(key));
        }
        catch (Exception ex) when (MapIo(ex, key) is not null)
        {
            return Result.Failure<ObjectContent, Error>(MapIo(ex, key)!);
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private Result<Option<ObjectInfo>, Error> Find(StorageKey key)
    {
        if (!Directory.Exists(_root))
        {
            return Result.Failure<Option<ObjectInfo>, Error>(MissingScope());
        }

        if (!TryResolve(key, out var path, out var resolveError))
        {
            return Result.Failure<Option<ObjectInfo>, Error>(resolveError);
        }

        var (presence, error) = Inspect(key, Segments(key));
        if (error is not null)
        {
            return Result.Failure<Option<ObjectInfo>, Error>(error);
        }

        if (presence != Presence.File)
        {
            return Result.Success<Option<ObjectInfo>, Error>(Option.None<ObjectInfo>());
        }

        try
        {
            var file = new FileInfo(path);
            return Result.Success<Option<ObjectInfo>, Error>(
                Option.Some(new ObjectInfo(key, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero))));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result.Success<Option<ObjectInfo>, Error>(Option.None<ObjectInfo>());
        }
        catch (Exception ex) when (MapIo(ex, key) is not null)
        {
            return Result.Failure<Option<ObjectInfo>, Error>(MapIo(ex, key)!);
        }
    }

    private async Task<Result<Unit, Error>> DeleteObjectAsync(StorageKey key, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_root))
        {
            return Result.Failure<Unit, Error>(MissingScope());
        }

        if (!TryResolve(key, out var path, out var resolveError))
        {
            return Result.Failure<Unit, Error>(resolveError);
        }

        var (presence, error) = Inspect(key, Segments(key));
        if (error is not null)
        {
            return Result.Failure<Unit, Error>(error);
        }

        // A prefix is not an object: deleting it is a no-op, like deleting a key that was never written.
        if (presence != Presence.File)
        {
            return Result.Success<Unit, Error>(Unit.Value);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(path);
                break;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Already gone.
                break;
            }
            catch (Exception ex) when (IsTransientOnWindows(ex) && attempt < PublishAttempts)
            {
                // Windows reports a file that another thread is replacing or deleting as access denied or in use.
                if (!File.Exists(path))
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(5 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (MapIo(ex, key) is not null)
            {
                return Result.Failure<Unit, Error>(MapIo(ex, key)!);
            }
        }

        PruneEmptyDirectories(Path.GetDirectoryName(path)!);
        return Result.Success<Unit, Error>(Unit.Value);
    }

    private async Task<Result<Unit, Error>> PublishAsync(
        StorageKey key, string staged, string destination, WriteMode mode, CancellationToken cancellationToken)
    {
        Error? exhausted = null;
        for (var attempt = 1; attempt <= PublishAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (outcome, error) = EnsureParents(key, destination);
            if (outcome == Outcome.Published)
            {
                (outcome, error) = mode == WriteMode.CreateOnly
                    ? PublishNew(key, staged, destination)
                    : PublishReplacement(key, staged, destination);
            }

            switch (outcome)
            {
                case Outcome.Published:
                    return Result.Success<Unit, Error>(Unit.Value);
                case Outcome.Exists:
                    return Result.Failure<Unit, Error>(error ?? StorageErrors.Conflict(key));
                case Outcome.Failed:
                    return Result.Failure<Unit, Error>(error!);
                case Outcome.Retry:
                    // A parent was pruned by a concurrent delete, or the file is briefly in use: try again.
                    exhausted = error ?? exhausted;
                    await Task.Delay(TimeSpan.FromMilliseconds(5 * attempt), cancellationToken).ConfigureAwait(false);
                    break;
            }
        }

        return Result.Failure<Unit, Error>(exhausted ?? StorageErrors.Other(
            ProviderName, "The object is in use by another process and could not be published.", SharingViolationCode, null, isTransient: true));
    }

    private (Outcome Outcome, Error? Error) PublishNew(StorageKey key, string staged, string destination)
    {
        if (!HardLinkPublish)
        {
            try
            {
                File.Move(staged, destination, overwrite: false);
                return (Outcome.Published, null);
            }
            catch (DirectoryNotFoundException)
            {
                return (Outcome.Retry, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Classify(ex, key, destination, createOnly: true);
            }
        }

        // link(2) never replaces an existing name, so the object appears under its final name only if it was free. The
        // runtime reports what the failure was through the exception, and what the destination is now settles the rest.
        try
        {
            File.CreateHardLink(destination, staged);
            return (Outcome.Published, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return File.Exists(staged)
                ? (Outcome.Retry, null)
                : (Outcome.Failed, StorageErrors.Other(ProviderName, "The staged upload disappeared.", IoErrorCode, null, isTransient: false));
        }
        catch (UnauthorizedAccessException)
        {
            return (Outcome.Failed, StorageErrors.Forbidden("The file system denied the write.", key.Value));
        }
        catch (IOException)
        {
            if (Directory.Exists(destination) || File.Exists(destination) || AncestorIsFile(destination))
            {
                return (Outcome.Exists, null);
            }

            var failed = StorageErrors.Other(ProviderName, "Publishing the object failed.", IoErrorCode, null, isTransient: false);
            return PublishMayHaveRaced(destination) ? (Outcome.Retry, failed) : (Outcome.Failed, failed);
        }
    }

    private static (Outcome Outcome, Error? Error) PublishReplacement(StorageKey key, string staged, string destination)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.Move(staged, destination, overwrite: true);
            }
            else if (File.Exists(destination))
            {
                File.Replace(staged, destination, null);
            }
            else
            {
                File.Move(staged, destination, overwrite: false);
            }

            return (Outcome.Published, null);
        }
        catch (DirectoryNotFoundException)
        {
            return (Outcome.Retry, null);
        }
        catch (FileNotFoundException) when (!File.Exists(staged))
        {
            return (Outcome.Failed, StorageErrors.Other(ProviderName, "The staged upload disappeared.", IoErrorCode, null, isTransient: false));
        }
        catch (FileNotFoundException)
        {
            // The destination was deleted between the check and the replace.
            return (Outcome.Retry, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Classify(ex, key, destination, createOnly: false);
        }
    }

    // Decides what a failed publish means. A name that is taken (or a directory) is a conflict; on Windows, access
    // denied and sharing errors are what another thread replacing or deleting the same name looks like, so they are
    // retried and only reported once the retries run out.
    private static (Outcome Outcome, Error? Error) Classify(Exception exception, StorageKey key, string destination, bool createOnly)
    {
        if (Directory.Exists(destination) || (createOnly && File.Exists(destination)))
        {
            return (Outcome.Exists, null);
        }

        if (IsTransientOnWindows(exception))
        {
            return (Outcome.Retry, ExhaustedError(exception, key));
        }

        var mapped = MapIo(exception, key) ?? throw new InvalidOperationException("Unexpected failure while publishing.", exception);
        return exception is IOException && PublishMayHaveRaced(destination) ? (Outcome.Retry, mapped) : (Outcome.Failed, mapped);
    }

    // A rename or link that races a concurrent delete pruning the destination's directory fails with an error that
    // names no cause: ENOENT as a FileNotFoundException on Linux, but a bare IOException (EINVAL) on macOS. By the
    // time it is classified another writer may have created the directory again, so the directory cannot tell a race
    // from a real failure on Unix; there a plain IOException is retried (bounded) and the original error is reported
    // when the retries run out. Windows reports a missing directory precisely, so it retries only when it is missing.
    private static bool PublishMayHaveRaced(string destination) =>
        !OperatingSystem.IsWindows() || !Directory.Exists(Path.GetDirectoryName(destination));

    private (Outcome Outcome, Error? Error) EnsureParents(StorageKey key, string destination)
    {
        var parent = Path.GetDirectoryName(destination)!;
        try
        {
            Directory.CreateDirectory(parent);
            return (Outcome.Published, null);
        }
        catch (DirectoryNotFoundException)
        {
            // A concurrent delete pruned a directory that was just created.
            return (Outcome.Retry, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (AncestorIsFile(destination))
            {
                return (Outcome.Exists, StorageErrors.Conflict(
                    key, "An object already exists under a shorter part of this key, and a file system cannot hold both."));
            }

            if (IsTransientOnWindows(ex))
            {
                return (Outcome.Retry, ExhaustedError(ex, key));
            }

            var mapped = MapIo(ex, key);
            if (mapped is null)
            {
                throw;
            }

            // A concurrent delete can prune a directory just after it was created or found. Unix runtimes report that
            // as a FileNotFoundException (the parent vanished under the mkdir) or an IOException ("exists", then gone),
            // not as a DirectoryNotFoundException. If the directory is there now the publish goes on and reports
            // anything that is really wrong; if not, try again, and report the error only when the retries run out.
            // Access denied is never retried.
            if (ex is IOException)
            {
                return Directory.Exists(parent) ? (Outcome.Published, null) : (Outcome.Retry, mapped);
            }

            return (Outcome.Failed, mapped);
        }
    }

    private bool AncestorIsFile(string destination)
    {
        for (var directory = Path.GetDirectoryName(destination);
             directory is not null && directory.Length > _objects.Length;
             directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(directory))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryRemoveEmptyDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void PruneEmptyDirectories(string directory)
    {
        while (directory.Length > _objects.Length && directory.StartsWith(_objects, PathComparison))
        {
            if (!TryRemoveEmptyDirectory(directory))
            {
                return;
            }

            directory = Path.GetDirectoryName(directory)!;
        }
    }

    private Error? PrepareDirectories()
    {
        try
        {
            Directory.CreateDirectory(_objects);
            Directory.CreateDirectory(_staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex is UnauthorizedAccessException
                ? StorageErrors.Forbidden("The file system denied creating the store's directories.")
                : StorageErrors.Other(ProviderName, "The store's directories could not be created.", IoErrorCode, null, isTransient: false);
        }

        var managedError = CheckManagedDirectory(_objects, "objects") ?? CheckManagedDirectory(_staging, "staging");
        if (managedError is not null)
        {
            return managedError;
        }

        SweepStaleStaging();
        return null;
    }

    private void SweepStaleStaging()
    {
        if (_staleStagingAge is not { } age || Interlocked.Exchange(ref _stagingSwept, 1) != 0)
        {
            return;
        }

        try
        {
            var cutoff = DateTime.UtcNow - age;
            foreach (var path in Directory.EnumerateFiles(_staging, "*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a sweep that fails is retried by the next store instance.
        }
    }

    // On Linux and macOS: confirm once per store that the file system can hard-link and reports an existing name, so
    // an unsupported file system fails before the upload is read, instead of after it was staged.
    private Error? EnsureCreateOnlySupported()
    {
        if (!HardLinkPublish)
        {
            return null;
        }

        switch (Volatile.Read(ref _linkSupport))
        {
            case 1:
                return null;
            case 2:
                return StorageErrors.CreateOnlyUnsupported(ProviderName, "the file system cannot hard-link");
        }

        var first = Path.Combine(_staging, $"probe-{Guid.NewGuid():N}.a.tmp");
        var second = Path.Combine(_staging, $"probe-{Guid.NewGuid():N}.b.tmp");
        try
        {
            File.WriteAllBytes(first, [1]);
            try
            {
                File.CreateHardLink(second, first);
            }
            catch (UnauthorizedAccessException)
            {
                // The probe file was just created here, so a denied link means the file system does not allow links.
                Volatile.Write(ref _linkSupport, 2);
                return StorageErrors.CreateOnlyUnsupported(ProviderName, "the file system cannot hard-link");
            }
            catch (IOException ex) when (MeansHardLinksUnsupported(ex.HResult))
            {
                Volatile.Write(ref _linkSupport, 2);
                return StorageErrors.CreateOnlyUnsupported(ProviderName, "the file system cannot hard-link");
            }

            try
            {
                File.CreateHardLink(second, first);
            }
            catch (IOException)
            {
                // The name is taken, as it has to be reported.
                Volatile.Write(ref _linkSupport, 1);
                return null;
            }
            catch (UnauthorizedAccessException)
            {
            }

            Volatile.Write(ref _linkSupport, 2);
            return StorageErrors.CreateOnlyUnsupported(ProviderName, "the file system does not report an existing name when hard-linking");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageErrors.Other(ProviderName, "Probing the file system failed.", IoErrorCode, null, isTransient: false);
        }
        finally
        {
            TryDelete(first);
            TryDelete(second);
        }
    }

    // On Unix the runtime puts the raw errno in HResult: not supported (Linux) or not supported / no such function
    // (macOS).
    private static bool MeansHardLinksUnsupported(int errno) =>
        OperatingSystem.IsMacOS() ? errno is 45 or 78 : errno is 95 or 38;

    private enum Outcome
    {
        Published,
        Exists,
        Retry,
        Failed,
    }

    private enum Presence
    {
        Absent,
        File,
        Directory,
        BlockedByFile,
    }

    private static string[] Segments(StorageKey key) => key.Value.Split('/');

    private bool TryResolve(StorageKey key, out string path, out Error error)
    {
        path = string.Empty;
        var segments = Segments(key);
        foreach (var segment in segments)
        {
            if (Encoding.UTF8.GetByteCount(segment) > MaxSegmentBytes)
            {
                error = StorageErrors.KeyBudgetExceeded(
                    key, $"a segment is longer than {MaxSegmentBytes} UTF-8 bytes, the limit of a file name");
                return false;
            }
        }

        try
        {
            var full = Path.GetFullPath(Path.Combine(_objects, string.Join(Path.DirectorySeparatorChar, segments)));
            if (!full.StartsWith(_objects + Path.DirectorySeparatorChar, PathComparison))
            {
                error = StorageErrors.Forbidden("The key resolves outside the store.", key.Value);
                return false;
            }

            path = full;
            error = null!;
            return true;
        }
        catch (PathTooLongException)
        {
            error = StorageErrors.KeyBudgetExceeded(key, "the resulting path is too long for this file system");
            return false;
        }
    }

    // Walks the key's path from the objects directory. Reports what is there, that a shorter key already is a file, or
    // that a component is a link, which the store never follows.
    private (Presence Presence, Error? Error) Inspect(StorageKey key, string[] segments)
    {
        if (CheckManagedDirectory(_objects, "objects") is { } managedError)
        {
            return (default, managedError);
        }

        var current = _objects;
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            FileAttributes attributes;
            try
            {
                attributes = GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return (Presence.Absent, null);
            }
            catch (UnauthorizedAccessException)
            {
                return (default, StorageErrors.Forbidden("The file system denied access to the object.", key.Value));
            }
            catch (IOException ex) when (MapIo(ex, key) is { } mapped)
            {
                return (default, mapped);
            }

            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & FileAttributes.ReparsePoint) != 0 && IsLink(isDirectory ? new DirectoryInfo(current) : new FileInfo(current)))
            {
                return (default, StorageErrors.Forbidden("The local store does not follow symbolic links.", key.Value));
            }

            if (i == segments.Length - 1)
            {
                return (isDirectory ? Presence.Directory : Presence.File, null);
            }

            if (!isDirectory)
            {
                return (Presence.BlockedByFile, null);
            }
        }

        return (Presence.Absent, null);
    }

    // On Windows a name that another thread is deleting or replacing answers "access denied" for a moment.
    private static FileAttributes GetAttributes(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.GetAttributes(path);
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && attempt < PublishAttempts)
            {
                Thread.Sleep(5 * attempt);
            }
        }
    }

    private string? StartOfListing(StoragePrefix prefix, out Error? error)
    {
        error = CheckManagedDirectory(_objects, "objects");
        if (error is not null)
        {
            return null;
        }

        if (prefix.IsRoot)
        {
            return Directory.Exists(_objects) ? _objects : null;
        }

        var current = _objects;
        foreach (var segment in prefix.Value.TrimEnd('/').Split('/'))
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try
            {
                attributes = GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                error = StorageErrors.Forbidden("The file system denied access to the prefix.", prefix.Value);
                return null;
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                return null;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0 && IsLink(new DirectoryInfo(current)))
            {
                error = StorageErrors.Forbidden("The local store does not follow symbolic links.", prefix.Value);
                return null;
            }
        }

        return current;
    }

    // A link that cannot be read is treated as a link: it is not known to be safe.
    private static bool IsLink(FileSystemInfo info)
    {
        if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            return false;
        }

        try
        {
            return info.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // The store's own directories have to be real directories. A link could send objects to another volume, and an
    // upload is staged next to them so that publishing is a rename or a hard link on one volume: File.Move across
    // volumes falls back to copying, which is not atomic and would let a reader see a partial object.
    private static Error? CheckManagedDirectory(string path, string name)
    {
        FileAttributes attributes;
        try
        {
            attributes = GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return StorageErrors.Forbidden($"The file system denied access to the store's {name} directory.");
        }
        catch (IOException)
        {
            return StorageErrors.Other(ProviderName, $"The store's {name} directory could not be inspected.", IoErrorCode, null, isTransient: false);
        }

        return (attributes & FileAttributes.ReparsePoint) != 0 && IsLink(new DirectoryInfo(path))
            ? StorageErrors.Forbidden($"The store's {name} directory is a link. The root of a store must be a real directory, with objects and staging on one file system.")
            : null;
    }

    private NotFoundError MissingScope() =>
        StorageErrors.ScopeNotFound("directory", Path.GetFileName(_root));

    private static StorageError? MapReadFailure(Exception exception) =>
        exception is IOException
            ? StorageErrors.Other(ProviderName, "Reading the object failed.", IoErrorCode, null, isTransient: false)
            : null;

    private static bool IsSharing(IOException exception) =>
        OperatingSystem.IsWindows() && (exception.HResult & 0xFFFF) is 32 or 33;

    // Windows reports another thread's in-flight replace or delete of the same name as access denied, a sharing
    // violation, "file exists" or "unable to remove the file to be replaced"; none of them are about the caller.
    private static bool IsTransientOnWindows(Exception exception) =>
        OperatingSystem.IsWindows()
        && (exception is UnauthorizedAccessException
            || exception is IOException io && (io.HResult & 0xFFFF) is 32 or 33 or 80 or 183 or 1175 or 1176 or 1177);

    // What to report when retries over a Windows in-flight replace or delete run out: persistent access denied is
    // reported as such; the rest is another writer holding the name, which is transient.
    private static Error ExhaustedError(Exception exception, StorageKey key) =>
        exception is UnauthorizedAccessException
            ? StorageErrors.Forbidden("The file system denied access to the object.", key.Value)
            : StorageErrors.Other(ProviderName, "The object is in use by another process.", SharingViolationCode, null, isTransient: true);

    // The file system's failures as results. Messages never include paths, which are the host's business.
    private static Error? MapIo(Exception exception, StorageKey key) =>
        exception switch
        {
            PathTooLongException => StorageErrors.KeyBudgetExceeded(key, "the resulting path is too long for this file system"),
            UnauthorizedAccessException => StorageErrors.Forbidden("The file system denied access to the object.", key.Value),
            IOException io when IsSharing(io) => StorageErrors.Other(
                ProviderName, "The object is in use by another process.", SharingViolationCode, null, isTransient: true),
            IOException => StorageErrors.Other(ProviderName, "The file system reported an error.", IoErrorCode, null, isTransient: false),
            _ => null,
        };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover staging file is never visible as an object and is swept later.
        }
    }
}
