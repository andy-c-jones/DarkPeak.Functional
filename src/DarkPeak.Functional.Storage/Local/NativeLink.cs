using System.Reflection;
using System.Runtime.InteropServices;

namespace DarkPeak.Functional.Storage.Local;

/// <summary>
/// <c>link(2)</c> for the local store on Unix: publishing a staged file with a hard link is the one portable way to
/// make a file appear under its final name only if that name is free, atomically (<c>rename(2)</c> would overwrite).
/// The call fails with <c>EEXIST</c> when the destination exists and never replaces it.
/// </summary>
internal static partial class NativeLink
{
    // The names tried, in order, when the runtime resolves the import below. "libc" alone does not resolve on every
    // Linux image (glibc ships libc.so.6, and libc.so can be a linker script in development images).
    private static readonly string[] LibraryNames = ["libc", "libc.so.6", "libSystem.B.dylib", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1"];

    private const string ImportName = "darkpeak-functional-libc";

    private static readonly bool ResolverInstalled = InstallResolver();

    // Errno values that are the same on Linux, macOS and the BSDs.
    internal const int EPERM = 1;
    internal const int ENOENT = 2;
    internal const int EACCES = 13;
    internal const int EEXIST = 17;
    internal const int EXDEV = 18;
    internal const int ENOTDIR = 20;
    internal const int EISDIR = 21;
    internal const int ENOSPC = 28;
    internal const int EROFS = 30;
    internal const int EMLINK = 31;

    /// <summary>
    /// Tries to hard-link <paramref name="source"/> to <paramref name="destination"/>.
    /// </summary>
    /// <returns><c>(true, 0)</c> on success; otherwise the errno, or <c>Unavailable</c> when the platform has no <c>link</c>.</returns>
    internal static LinkOutcome TryLink(string source, string destination)
    {
        if (OperatingSystem.IsWindows() || !ResolverInstalled)
        {
            return LinkOutcome.Unavailable;
        }

        try
        {
            return link(source, destination) == 0
                ? LinkOutcome.Succeeded
                : new LinkOutcome(false, Marshal.GetLastPInvokeError(), false);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return LinkOutcome.Unavailable;
        }
    }

    /// <summary>
    /// Whether an errno from <c>link</c> means that this file system or platform cannot hard-link, as opposed to a
    /// transient or per-path problem.
    /// </summary>
    internal static bool MeansUnsupported(int errno) =>
        errno is EPERM or EXDEV or EMLINK || errno == NotSupported || errno == NoSystemCall;

    // These two differ between Linux and macOS/BSD.
    private static int NotSupported => OperatingSystem.IsLinux() ? 95 : 45;

    private static int NoSystemCall => OperatingSystem.IsLinux() ? 38 : 78;

    [LibraryImport(ImportName, EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int link(string oldPath, string newPath);

    private static bool InstallResolver()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(NativeLink).Assembly, Resolve);
            return true;
        }
        catch (InvalidOperationException)
        {
            // A resolver is already set for this assembly: the import then resolves, or fails, on its own.
            return false;
        }
    }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != ImportName)
        {
            return 0;
        }

        foreach (var name in LibraryNames)
        {
            if (NativeLibrary.TryLoad(name, out var handle) && NativeLibrary.TryGetExport(handle, "link", out _))
            {
                return handle;
            }
        }

        return 0;
    }

    internal readonly record struct LinkOutcome(bool Success, int Errno, bool IsUnavailable)
    {
        internal static LinkOutcome Succeeded { get; } = new(true, 0, false);

        internal static LinkOutcome Unavailable { get; } = new(false, 0, true);
    }
}
