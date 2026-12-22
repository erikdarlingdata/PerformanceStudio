using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PlanViewer.App.Services;

/// <summary>
/// Helper for atomic text-file writes: write to a sibling .tmp and rename
/// into place so a crash mid-write can't truncate the target file. Callers
/// are responsible for creating the parent directory first.
/// </summary>
internal static class AtomicFile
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
    /// <paramref name="path"/> keeps its previous contents and a stray
    /// <c>.tmp</c> sibling is left behind (cleaned up on the next call). A write or move
    /// that fails with an exception removes the <c>.tmp</c> it created before rethrowing.
    ///
    /// <para>When <paramref name="path"/> is a symbolic link, the write lands on the file the
    /// link points at (see <see cref="FinalTarget"/>) and the link stays a link. On Unix the
    /// file keeps its permission bits, and a file the user cannot write is refused.</para>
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
        var tmp = target + ".tmp";
        var actualEncoding = encoding ?? DefaultEncoding;

        // Written by hand rather than through File.WriteAllText/StreamWriter so the flush
        // below is reachable: crash-safety needs the .tmp's bytes durable on disk BEFORE the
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
        if (!OperatingSystem.IsWindows() && File.Exists(target))
        {
            /* rename(2) replaces a file whatever its permission bits say, so ask for write access
               first: a file the user cannot write fails here, as it does on Windows. Opening it
               changes nothing in it. */
            using (new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { }
            mode = File.GetUnixFileMode(target);
        }

        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows() && ownerOnly)
        {
            mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            options.UnixCreateMode = mode;
        }

        // Set only once this call has the temp file open. A failure before that point (another
        // writer holds the .tmp, or something that is not a file sits at that path) means the
        // path is not ours, so the cleanup below must not touch it.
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
    /// The file a write to <paramref name="path"/> has to land on: the path itself, or where it
    /// points when it is a symbolic link. Renaming over a link would replace the link and leave
    /// the file behind it unchanged (#813). A link whose target is missing gives the target, so
    /// the write creates it, or fails when its folder is missing. A link that loops throws.
    /// </summary>
    private static string FinalTarget(string path)
    {
        if (new FileInfo(path).LinkTarget == null)
            return path;

        if (!OperatingSystem.IsWindows())
        {
            var fullPath = Path.GetFullPath(path);
            path = Path.Combine(RealDirectory(Path.GetDirectoryName(fullPath)!), Path.GetFileName(fullPath));
        }

        return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
    }

    /// <summary>
    /// <paramref name="directory"/> with every folder in it that is a link replaced by its target.
    /// A relative link target such as <c>../file.sql</c> counts from the link's real folder, while
    /// .NET works it out from the path as written, so a link inside a linked folder would
    /// otherwise resolve to the wrong file.
    /// </summary>
    private static string RealDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        if (parent == null)
            return directory;

        var here = Path.Combine(RealDirectory(parent), Path.GetFileName(directory));
        var target = Directory.ResolveLinkTarget(here, returnFinalTarget: true);
        return target == null ? here : RealDirectory(target.FullName);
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
