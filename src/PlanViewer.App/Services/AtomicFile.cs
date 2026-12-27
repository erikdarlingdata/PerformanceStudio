using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PlanViewer.Core.Output;

namespace PlanViewer.App.Services;

/// <summary>
/// Helper for atomic text-file writes: write to a new file beside the target and
/// rename it into place so a crash mid-write can't truncate the target file. Callers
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
    /// <paramref name="path"/> keeps its previous contents and the
    /// staging file is left behind (see <see cref="DeleteStranded"/>). A write or move that
    /// fails with an exception removes the staging file it created before rethrowing.
    ///
    /// <para>When <paramref name="path"/> is a symbolic link, the write lands on the file the
    /// link points at (see <see cref="StagedFile"/>) and the link stays a link. A file the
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
        var actualEncoding = encoding ?? DefaultEncoding;

        // The bytes File.WriteAllText writes. Encoded before any file is made, so text the encoding
        // refuses (a lone surrogate) fails with nothing on disk.
        var preamble = actualEncoding.GetPreamble();
        var textBytes = actualEncoding.GetBytes(contents);

        StagedFile.Write(path, stream =>
        {
            stream.Write(preamble);
            stream.Write(textBytes);
        }, ownerOnly);
        return SHA256.HashData([.. preamble, .. textBytes]);
    }

    /// <summary>
    /// Deletes the staging files that a crash left when it wrote <paramref name="ownFile"/>, one of
    /// the app's own files, and the <c>.tmp</c> of earlier releases. Both are beside the file it
    /// links to. A day old at least, so that a save another copy of the app is making is not
    /// touched. Best effort.
    /// </summary>
    internal static void DeleteStranded(string ownFile)
    {
        string[] staged = [];
        var target = ownFile;
        try
        {
            target = Path.GetFullPath(StagedFile.FinalTarget(ownFile));
            staged = Directory.GetFiles(Path.GetDirectoryName(target)!, StagedFile.SearchPattern);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No such folder yet, or a link that leads nowhere.
        }

        var cutoff = DateTime.UtcNow.AddDays(-1);
        foreach (var file in staged.Where(StagedFile.IsStagingFile).Append(target + ".tmp"))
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
}
