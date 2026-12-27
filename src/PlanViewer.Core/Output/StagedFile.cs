using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace PlanViewer.Core.Output;

/// <summary>
/// Writes a file as a new file beside it and renames that into place, so a write that fails or is
/// cut off leaves the old file as it was. The app and the CLI both write their files here.
/// </summary>
internal static partial class StagedFile
{
    /// <summary>
    /// Writes <paramref name="path"/>, or the file it points at when it is a symbolic link. A file the
    /// user cannot write is refused. On Unix the file keeps its permission bits. On Windows it takes
    /// the permissions of its folder. A target that is not a regular file is written directly.
    /// </summary>
    /// <param name="ownerOnly">Off Windows, the file gets user read and write and nothing else.</param>
    public static void Write(string path, Action<Stream> write, bool ownerOnly = false)
    {
        var target = FinalTarget(path);
        UnixFileMode? mode = null;
        if (File.Exists(target))
        {
            using (var current = OpenForWriting(target))
            {
                if (current is not null && (!current.CanSeek || IsDevice(target)))
                {
                    write(current);
                    return;
                }
            }

            if (!OperatingSystem.IsWindows())
                mode = File.GetUnixFileMode(target);
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows() && ownerOnly)
        {
            mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            options.UnixCreateMode = mode;
        }

        var staged = StagingPathFor(target);
        // Before this call has made the staging file, nothing at that path is ours to delete.
        var created = false;
        try
        {
            using (var stream = new FileStream(staged, options))
            {
                created = true;

                // Before the text goes in, so the copy is never readable by more people than the file is.
                if (!OperatingSystem.IsWindows() && mode is { } bits)
                    TrySetMode(stream.SafeFileHandle, bits);

                write(stream);

                // On the disk before the rename is, or a power loss can leave the renamed file empty.
                stream.Flush(flushToDisk: true);
            }

            // Atomic on Windows and on Unix, because both names are in one folder.
            File.Move(staged, target, overwrite: true);
        }
        catch (Exception ex)
        {
            if (created)
            {
                try { File.Delete(staged); }
                catch { /* the failure being reported is the useful one */ }
            }

            // The user chose the target and has never heard of the staging file.
            if (!ex.Message.Contains(staged, StringComparison.Ordinal))
                throw;

            var message = ex.Message.Replace(staged, Path.GetFullPath(target), StringComparison.Ordinal);
            throw ex switch
            {
                UnauthorizedAccessException => new UnauthorizedAccessException(message, ex),
                DirectoryNotFoundException => new DirectoryNotFoundException(message, ex),
                IOException => new IOException(message, ex) { HResult = ex.HResult },
                _ => ex,
            };
        }
    }

    /// <summary>
    /// A rename needs rights on the folder and not on the file it replaces, so ask for write access
    /// to the file first. Opening it changes nothing in it. Null when another program has it open.
    /// </summary>
    private static FileStream? OpenForWriting(string target)
    {
        try
        {
            return new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            // In use, which says nothing about rights. The move decides.
            return null;
        }
    }

    /// <summary>.NET does not tell a device from a file, and /dev/null even says it can seek.</summary>
    internal static bool IsDevice(string target)
    {
        var full = Path.GetFullPath(target);
        return !OperatingSystem.IsWindows()
            && full.StartsWith("/dev/", StringComparison.Ordinal)
            && !full.StartsWith("/dev/shm/", StringComparison.Ordinal);
    }

    /// <summary>
    /// The file a write to <paramref name="path"/> has to land on: the path itself, or where it
    /// points when it is a symbolic link. Renaming over a link would replace the link and leave
    /// the file behind it unchanged (#813). A link whose target is missing gives the target, so
    /// the write creates it, or fails when its folder is missing. A link that loops throws. A
    /// device (<see cref="IsDevice"/>) is where the search ends, also when it is a link itself.
    /// </summary>
    internal static string FinalTarget(string path)
    {
        if (new FileInfo(path).LinkTarget == null)
            return path;

        return OperatingSystem.IsWindows()
            ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path
            : RealPath(Path.GetFullPath(path));
    }

    /// <summary>The most links followed for one path, as on Linux. More than that is a loop.</summary>
    private const int MaxLinks = 40;

    /// <summary>
    /// <paramref name="fullPath"/> with every link in it followed, one at a time, as Unix does. A
    /// relative target counts from the real folder of its own link, and <c>..</c> from the real
    /// folder reached so far. .NET works both out from the path as written, which is another file
    /// when a folder on the way is a link.
    /// </summary>
    private static string RealPath(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath)!;
        var real = root;
        var links = 0;
        var left = new Stack<string>();
        PushParts(fullPath);

        while (left.TryPop(out var part))
        {
            if (part == ".")
                continue;

            if (part == "..")
            {
                real = Path.GetDirectoryName(real) ?? root;
                continue;
            }

            var here = Path.Combine(real, part);

            // /dev/stdout is a link too, to a pipe or a terminal that has no path to write to.
            var whole = Path.Combine([here, .. left]);
            if (!left.Contains("..") && IsDevice(whole))
                return whole;

            if (new FileInfo(here).LinkTarget is not { } target)
            {
                real = here;
                continue;
            }

            if (++links > MaxLinks)
                throw new IOException($"Too many symbolic links in {fullPath}");

            if (Path.IsPathRooted(target))
                real = root;
            PushParts(target);
        }

        return real;

        void PushParts(string path)
        {
            foreach (var part in Enumerable.Reverse(path.Split('/', StringSplitOptions.RemoveEmptyEntries)))
                left.Push(part);
        }
    }

    /// <summary>
    /// A new name beside the target, never one derived from it: any name of that kind can be a
    /// file of the user's own, and a long one can pass the file system's limit.
    /// </summary>
    private static string StagingPathFor(string target) => Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(target)) ?? "", $"performancestudio-save-{Guid.NewGuid():N}.tmp");

    /// <summary>For Directory.GetFiles. It finds more than <see cref="IsStagingFile"/> accepts.</summary>
    internal const string SearchPattern = "performancestudio-save-*.tmp";

    internal static bool IsStagingFile(string path) => StagingName().IsMatch(Path.GetFileName(path));

    [GeneratedRegex(@"\Aperformancestudio-save-[0-9a-f]{32}\.tmp\z")]
    private static partial Regex StagingName();

    [UnsupportedOSPlatform("windows")]
    private static void TrySetMode(SafeFileHandle file, UnixFileMode mode)
    {
        try
        {
            File.SetUnixFileMode(file, mode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Some mounted file systems refuse the change. The save matters more than the bits.
        }
    }
}
