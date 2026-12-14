using System.IO;
using System.Text;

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
    /// </summary>
    /// <param name="encoding">
    /// Bytes to write the text as; null keeps File.WriteAllText's default, UTF-8
    /// without a BOM. Callers saving over a file the user opened pass the encoding
    /// that file arrived with, so a save-in-place is not also a silent transcode.
    /// </param>
    public static void WriteAllText(string path, string contents, Encoding? encoding = null)
    {
        var tmp = path + ".tmp";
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

        // Set only once this call has the temp file open. A failure before that point (another
        // writer holds the .tmp, or something that is not a file sits at that path) means the
        // path is not ours, so the cleanup below must not touch it.
        var createdTmp = false;
        try
        {
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                createdTmp = true;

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
            File.Move(tmp, path, overwrite: true);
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
}
