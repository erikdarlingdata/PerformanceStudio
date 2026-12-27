using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace PlanViewer.App.Services;

/// <summary>
/// Helper for atomic text-file writes: write to a new file beside the target and
/// rename it into place so a crash mid-write can't truncate the target file. Callers
/// are responsible for creating the parent directory first.
/// </summary>
internal static partial class AtomicFile
{
    /// <summary>
    /// Matches File.WriteAllText's own default encoding: UTF-8 with an empty preamble (unlike the
    /// <see cref="Encoding.UTF8"/> singleton), so passing no encoding below writes no BOM, exactly
    /// as it always has. It also throws on text with no UTF-8 form, such as a lone surrogate,
    /// instead of quietly writing U+FFFD — the same refusal File.WriteAllText gives.
    /// </summary>
    private static readonly UTF8Encoding DefaultEncoding =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Writes <paramref name="contents"/> to <paramref name="path"/> atomically
    /// with respect to process crashes. If the process dies before the rename,
    /// <paramref name="path"/> keeps its previous contents and the
    /// staging file is left behind (see <see cref="DeleteStranded"/>). A write or move that
    /// fails with an exception removes the staging file it created before rethrowing.
    ///
    /// <para>When <paramref name="path"/> is a symbolic link, the write lands on the file the
    /// link points at (see <see cref="FinalTarget"/>) and the link stays a link. A file the
    /// user cannot write is refused. On Unix the file keeps its permission bits. On Windows it takes
    /// the permissions of its folder.</para>
    /// </summary>
    /// <param name="encoding">
    /// Bytes to write the text as; null keeps File.WriteAllText's default, UTF-8
    /// without a BOM. Callers saving over a file the user opened pass the encoding
    /// that file arrived with, so a save-in-place is not also a silent transcode.
    /// </param>
    /// <param name="ownerOnly">
    /// For the stores of kept text (#925). Off Windows the temp file and so the file get user read
    /// and write and nothing else, whatever mode a file already there has. On Windows the
    /// profile's own permissions apply.
    /// </param>
    /// <returns>The SHA-256 of the bytes written, byte order mark included.</returns>
    public static byte[] WriteAllText(string path, string contents, Encoding? encoding = null, bool ownerOnly = false)
    {
        var target = FinalTarget(path);
        var tmp = StagingPathFor(target);
        var actualEncoding = encoding ?? DefaultEncoding;

        // Written by hand rather than through File.WriteAllText/StreamWriter so the flush
        // below is reachable: crash-safety needs the staging file's bytes durable on disk BEFORE the
        // rename, not just handed to the OS's write-behind cache, and neither of those helpers
        // exposes a way to ask for that. The preamble+bytes split is exactly what
        // File.WriteAllText(path, contents, encoding) does internally, so the bytes on disk
        // are identical either way — a null encoding writes none (DefaultEncoding's preamble
        // is empty), a given one writes its own, e.g. Encoding.Unicode's 2-byte UTF-16 LE mark.
        // Encoded before the temp file exists: text the encoding refuses (a lone surrogate, or a
        // character outside a code page whose encoder throws) then fails with nothing on disk.
        var preamble = actualEncoding.GetPreamble();
        var textBytes = actualEncoding.GetBytes(contents);

        UnixFileMode? mode = null;
        if (File.Exists(target))
        {
            RefuseIfNotWritable(target);
            if (!OperatingSystem.IsWindows())
                mode = File.GetUnixFileMode(target);
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows() && ownerOnly)
        {
            mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            options.UnixCreateMode = mode;
        }

        // Set only once this call has made the temp file. Before that point nothing at the path
        // is ours, so the cleanup below must not touch it.
        var createdTmp = false;
        try
        {
            using (var stream = new FileStream(tmp, options))
            {
                createdTmp = true;

                // Before the text goes in, so the copy is never readable by more people than the file is.
                if (!OperatingSystem.IsWindows() && mode is { } bits)
                    TrySetMode(stream.SafeFileHandle, bits);

                if (preamble.Length > 0)
                    stream.Write(preamble, 0, preamble.Length);

                stream.Write(textBytes, 0, textBytes.Length);

                // flushToDisk: true reaches past the OS write-behind cache (FlushFileBuffers on
                // Windows, fsync on Unix) — without it, a power loss right after a "successful"
                // rename could still leave the renamed file empty, because the rename can land on
                // disk before the data it points at does.
                stream.Flush(flushToDisk: true);
            }

            // File.Move with overwrite:true maps to MoveFileEx(MOVEFILE_REPLACE_EXISTING)
            // on Windows and rename(2) on Unix — both atomic when source and destination
            // live on the same filesystem, which is always the case here.
            File.Move(tmp, target, overwrite: true);
            return SHA256.HashData([.. preamble, .. textBytes]);
        }
        catch
        {
            // A write or a move that failed (read-only target, locked file, full disk) leaves
            // the staged copy of the whole text beside the user's file; take it away, best
            // effort, and let the original failure through.
            if (createdTmp)
            {
                try { File.Delete(tmp); }
                catch { /* the failure being reported is the useful one */ }
            }

            throw;
        }
    }

    /// <summary>
    /// A rename needs rights on the folder and not on the file it replaces, so ask for write access
    /// to the file first. Opening it changes nothing in it.
    /// </summary>
    private static void RefuseIfNotWritable(string target)
    {
        try
        {
            using (new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            // Open in another program, which says nothing about rights. The move decides.
        }
    }

    /// <summary>
    /// The file a write to <paramref name="path"/> has to land on: the path itself, or where it
    /// points when it is a symbolic link. Renaming over a link would replace the link and leave
    /// the file behind it unchanged (#813). A link whose target is missing gives the target, so
    /// the write creates it, or fails when its folder is missing. A link that loops throws.
    /// </summary>
    private static string FinalTarget(string path)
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

    [GeneratedRegex(@"\Aperformancestudio-save-[0-9a-f]{32}\.tmp\z")]
    private static partial Regex StagingName();

    /// <summary>
    /// Deletes the staging files that a crash left when it wrote <paramref name="ownFile"/>, one of
    /// the app's own files: those beside the file it links to, and the <c>.tmp</c> of earlier
    /// releases. A day old at least, so that a save another copy of the app is making is not
    /// touched. Best effort.
    /// </summary>
    internal static void DeleteStranded(string ownFile)
    {
        string[] staged = [];
        try
        {
            staged = Directory.GetFiles(
                Path.GetDirectoryName(Path.GetFullPath(FinalTarget(ownFile)))!, "performancestudio-save-*.tmp");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No such folder yet, or a link that leads nowhere.
        }

        var cutoff = DateTime.UtcNow.AddDays(-1);
        foreach (var file in staged.Where(f => StagingName().IsMatch(Path.GetFileName(f))).Append(ownFile + ".tmp"))
        {
            try
            {
                if (File.Exists(file) && File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use. The next start tries again.
            }
        }
    }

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
