using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlanViewer.App.Services;

/// <summary>
/// The file a buffer's edits were made to, and the hash of that file as the tab last loaded or
/// saved it (#925). Kept in a second small file beside the buffer, so that the buffer itself
/// holds the SQL and nothing else.
/// </summary>
internal sealed record FileOrigin(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha256")] string? Sha256);

/// <summary>
/// The on-disk half of scratch buffer persistence (#496): one file per query tab with text that
/// is in no file, under <see cref="AppSettingsService.ScratchDirectory"/>, named by the tab's stable buffer
/// id, plus the <c>scratch:&lt;guid&gt;</c> entry format that puts those tabs on the same
/// ordered <c>open_tabs</c> list the file-backed tabs use (#495).
///
/// <para><b>Why the entry rides the existing list instead of a second one.</b> One list is
/// one ordering: scratch tabs interleave with file tabs on the strip, and two lists would
/// have to reinvent that interleaving (#495's detached entries already live with an
/// append-after compromise; docked tabs should not inherit it). Compatibility comes free and
/// is pinned the way #494's activation sentinel taught: an old build reading a new list
/// guards every entry with <c>File.Exists</c>, and <see cref="EntryPrefix"/> contains a
/// colon — not a legal character in a Windows file name, and the app only ever writes
/// absolute paths to the list, which an entry starting with <c>scratch:</c> is not on any
/// platform — so old builds skip these entries silently, exactly as they skip a file that
/// was deleted. A new build reading an old list sees only plain paths and behaves exactly
/// as before. No version field, no migration.</para>
///
/// <para><b>Unsaved edits to a file (#925)</b> use the same entry and the same buffer, plus
/// <see cref="FileOrigin"/> in a file of its own. A release before #925 reads only the buffer,
/// so it opens the edits as a never-saved tab and leaves the file alone.</para>
///
/// <para><b>Privacy.</b> Scratch SQL can hold literals — names, ids, whatever the user was
/// querying for. These buffers land in the user's local profile beside the settings file,
/// which already stores the recent-plans list and, next to it, saved plan files whose XML
/// embeds full statement text and parameter values. Same machine, same user, same
/// sensitivity class as what is already there; no new exposure class is created.</para>
/// </summary>
internal static class ScratchBufferStore
{
    /// <summary>
    /// What marks an <c>open_tabs</c> entry as a scratch buffer rather than a file path.
    /// The colon is load-bearing — see the class comment — so the compat test pins this
    /// string directly rather than proving anything with a <c>File.Exists</c> that would
    /// be vacuous on a runner whose filesystem happily allows colons.
    /// </summary>
    internal const string EntryPrefix = "scratch:";

    /// <summary>
    /// .sql so a user digging through their profile can open a buffer and recognize it.
    /// </summary>
    private const string BufferExtension = ".sql";

    /// <summary>
    /// What a buffer's marker file adds to the buffer's name. The marker says why no start opens
    /// the buffer by itself: <see cref="SeenMark"/>, <see cref="OpeningMark"/> or
    /// <see cref="NotOpenedMark"/>, and the hash of the text it is about. An empty one is
    /// from an earlier release, which hid the buffer without showing it, and counts as none.
    /// </summary>
    private const string OrphanMarkerExtension = ".orphaned";

    /// <summary>
    /// The user has seen this text: a start opened a copy of it, or it was discarded and could not
    /// be deleted. The marker's time is where the grace period starts.
    /// </summary>
    internal const string SeenMark = "seen";

    /// <summary>
    /// A start is opening this buffer. Left behind, it took the app down: it is not opened by
    /// itself again, and as nobody has seen it, it is not deleted either.
    /// </summary>
    internal const string OpeningMark = "opening";

    /// <summary>An <see cref="OpeningMark"/> the user was told about. The file is not opened or deleted either.</summary>
    internal const string NotOpenedMark = "not-opened";

    /// <summary>What the <see cref="FileOrigin"/> file of a buffer adds to the buffer's name.</summary>
    private const string OriginExtension = ".origin";

    /// <summary>
    /// How long an unreferenced buffer survives the startup sweep, counted from when the user was
    /// shown its text. Three days spans a long weekend of not reopening Studio after
    /// a crash — see the grace-period comment in <see cref="SweepAllExcept"/>. Internal so the
    /// sweep tests can backdate past it instead of hardcoding a sibling value that drifts.
    /// </summary>
    internal static readonly TimeSpan OrphanGracePeriod = TimeSpan.FromDays(3);

    /// <summary>The <c>open_tabs</c> entry for a scratch buffer.</summary>
    internal static string EntryFor(Guid id) => EntryPrefix + id.ToString("N");

    /// <summary>
    /// Whether an <c>open_tabs</c> entry names a scratch buffer. Anything that fails here —
    /// including a prefixed entry whose tail is not a GUID — is treated as a file path by
    /// the caller, which is also what makes a file literally named <c>scratch:something</c>
    /// on a colon-tolerant filesystem keep opening as the file it is.
    /// </summary>
    internal static bool TryParseEntry(string? entry, out Guid id)
    {
        id = default;
        return entry != null
            && entry.StartsWith(EntryPrefix, StringComparison.Ordinal)
            && Guid.TryParse(entry.AsSpan(EntryPrefix.Length), out id);
    }

    /// <summary>Where a buffer's content lives on disk.</summary>
    internal static string BufferPathFor(Guid id) =>
        Path.Combine(AppSettingsService.ScratchDirectory, id.ToString("N") + BufferExtension);

    /// <summary>Where the marker of an unreferenced buffer lives, beside the buffer.</summary>
    internal static string OrphanMarkerPathFor(Guid id) => BufferPathFor(id) + OrphanMarkerExtension;

    /// <summary>Where the <see cref="FileOrigin"/> of a buffer of file edits lives.</summary>
    internal static string OriginPathFor(Guid id) => BufferPathFor(id) + OriginExtension;

    /// <summary>
    /// Every buffer in the scratch directory, oldest write first. For a start that does not know
    /// the saved tab list, and for the ones a list does not name (#813).
    /// </summary>
    internal static List<Guid> ListBuffers() => ListIds(AppSettingsService.ScratchDirectory, BufferExtension);

    /// <summary>
    /// The mark of a kept file, null when it has none or the file has other text than the mark was
    /// made for. The hash in the mark says that. A mark without one counts until the file is
    /// written again.
    /// </summary>
    private static string? ReadMark(string file)
    {
        var marker = file + OrphanMarkerExtension;
        if (!File.Exists(marker))
            return null;

        var parts = File.ReadAllText(marker).Split(' ');
        var isForThisText = parts.Length > 1
            ? parts[1] == HashOf(file)
            : File.GetLastWriteTimeUtc(marker) >= File.GetLastWriteTimeUtc(file);
        return isForThisText ? parts[0] : null;
    }

    /// <param name="shown">The file with the text the mark is about, when that is a copy.</param>
    private static void WriteMark(string file, string mark, string? shown = null)
    {
        string? hash = null;
        try
        {
            hash = HashOf(shown ?? file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use. The times decide then.
        }

        var marker = file + OrphanMarkerExtension;
        File.WriteAllText(marker, hash == null ? mark : $"{mark} {hash}");

        // The file's time is later than now when the clock was set back.
        var written = File.GetLastWriteTimeUtc(file);
        if (written > File.GetLastWriteTimeUtc(marker))
            File.SetLastWriteTimeUtc(marker, written);
    }

    private static string HashOf(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// Whether an earlier start never finished opening this file and the user has not been told.
    /// True once for each file.
    /// </summary>
    internal static bool TakeUnfinishedOpening(string file)
    {
        try
        {
            if (ReadMark(file) != OpeningMark)
                return false;

            WriteMark(file, NotOpenedMark);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // The next start tells.
        }
    }

    /// <summary>Whether the user has yet to see a kept file, so that a start should open it.</summary>
    internal static bool IsUnseen(string file)
    {
        try
        {
            return ReadMark(file) is not (SeenMark or OpeningMark or NotOpenedMark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // A later start asks again, and the sweep leaves it alone too.
        }
    }

    /// <summary>
    /// Copies a kept file that no list names, with its origin, so that a start can open the copy
    /// (#1048). A copy, because the file can belong to another running copy of the app: two
    /// Windows sessions of one user share this folder and not the single-instance slot. The copy
    /// is marked as being opened and the original as seen. False, with nothing changed, when that
    /// cannot be done now.
    /// </summary>
    internal static bool TryCopyToOpen(string file, string copy)
    {
        try
        {
            File.Copy(file, copy);
            if (File.Exists(file + OriginExtension))
                File.Copy(file + OriginExtension, copy + OriginExtension);
            WriteMark(copy, OpeningMark);
            WriteMark(file, SeenMark, shown: copy);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteKept(copy);
            return false;
        }
    }

    /// <summary>Takes the mark of <see cref="TryCopyToOpen"/> off a copy that did open.</summary>
    internal static void EndOpening(string copy)
    {
        try
        {
            File.Delete(copy + OrphanMarkerExtension);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The sweep removes it once the copy is on the list.
        }
    }

    /// <summary>
    /// Deletes a kept file the user has answered for. One that cannot be deleted now is marked as
    /// seen, so that the next start does not open it again.
    /// </summary>
    internal static void DeleteKept(string file)
    {
        try
        {
            File.Delete(file);
            File.Delete(file + OriginExtension);
            File.Delete(file + OrphanMarkerExtension);
        }
        catch
        {
            try
            {
                if (File.Exists(file))
                    WriteMark(file, SeenMark);
            }
            catch
            {
                // Best-effort, as every write of kept content is.
            }
        }
    }

    /// <summary>The ids of the <c>&lt;guid&gt;<paramref name="extension"/></c> files in a folder, oldest write first.</summary>
    internal static List<Guid> ListIds(string directory, string extension)
    {
        var found = new List<(Guid Id, DateTime Written)>();
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (file.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id))
                {
                    found.Add((id, file.LastWriteTimeUtc));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No directory, or one that cannot be listed: what was found so far is what there is.
        }

        return found.OrderBy(f => f.Written).Select(f => f.Id).ToList();
    }

    /// <summary>
    /// Writes a buffer's content. Atomic for the same reason every other write in this app's
    /// profile is (#495): the buffer may be the only copy of the user's typing, and a crash
    /// mid-write must leave the previous content rather than a truncated file.
    /// </summary>
    internal static void Write(Guid id, string text)
    {
        EnsurePrivateDirectory(AppSettingsService.ScratchDirectory);
        AtomicFile.WriteAllText(BufferPathFor(id), text, ownerOnly: true);
    }

    /// <summary>Writes which file a buffer's edits belong to.</summary>
    internal static void WriteOrigin(Guid id, FileOrigin origin)
    {
        EnsurePrivateDirectory(AppSettingsService.ScratchDirectory);
        AtomicFile.WriteAllText(OriginPathFor(id), JsonSerializer.Serialize(origin), ownerOnly: true);
    }

    /// <summary>The file a buffer's edits belong to, or null for a never-saved tab's buffer.</summary>
    internal static FileOrigin? ReadOrigin(Guid id) => ReadOrigin(id, out _);

    /// <param name="unreadable">
    /// True when the origin file is there and could not be read now. A damaged one is not: it
    /// reads the same every time.
    /// </param>
    internal static FileOrigin? ReadOrigin(Guid id, out bool unreadable)
    {
        unreadable = false;
        var path = OriginPathFor(id);
        try
        {
            if (!File.Exists(path))
                return null;

            var origin = JsonSerializer.Deserialize<FileOrigin>(File.ReadAllText(path));
            /* A relative path would open whatever the working directory holds under that name.
               Any extension is allowed: Open Query and Save As both take all files. */
            return origin?.Path is { } file && Path.IsPathFullyQualified(file) ? origin : null;
        }
        catch (JsonException)
        {
            // Without it the buffer opens as a never-saved tab, so the text is still there.
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            unreadable = File.Exists(path);
            return null;
        }
    }

    /// <summary>
    /// Cuts a buffer loose from its file, best-effort: from here it is a never-saved tab's.
    /// False when the file may still be there, so that the next write of the buffer tries again.
    /// </summary>
    internal static bool TryDeleteOrigin(Guid id)
    {
        try
        {
            File.Delete(OriginPathFor(id));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Creates a folder for the user's own text. On Windows it sits in the user's profile, which
    /// only that user can read. Elsewhere the home folder can be open to other accounts, so the
    /// folder is set to 0700.
    /// </summary>
    internal static void EnsurePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(directory, ownerOnly);

        try
        {
            // A folder an earlier release made keeps its old mode until it is set here.
            if (File.GetUnixFileMode(directory) != ownerOnly)
                File.SetUnixFileMode(directory, ownerOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Some mounted file systems refuse the change. Keeping the text matters more.
        }
    }

    /// <summary>
    /// Deletes a buffer's file, best-effort. Persistence in this app never throws at the
    /// user (<see cref="AppSettingsService.Save"/> sets that precedent); a buffer that
    /// cannot be deleted right now is unreferenced garbage the startup sweep collects later.
    /// </summary>
    internal static void TryDelete(Guid id) => DeleteKept(BufferPathFor(id));

    /// <summary>
    /// Clears the scratch directory of what nothing refers to any more. Run once at startup,
    /// after the saved tab list has been read (#496), and only when it could be read: an empty
    /// list from a settings file that was locked or did not parse says nothing about which
    /// buffers are wanted (#813). A clean close deletes each buffer at the moment the user
    /// chooses its fate, so anything left unreferenced is debris or a crash bystander — a
    /// buffer whose entry a crash-window skew lost, an <c>AtomicFile</c> <c>.tmp</c> stranded
    /// by a crash mid-write, a buffer a poisoned restore skipped. Matching on the exact
    /// expected file name (not the GUID stem) is what lets the sweep collect those
    /// <c>.tmp</c> siblings too.
    /// </summary>
    internal static void SweepAllExcept(IReadOnlyCollection<Guid> referenced)
    {
        Sweep(AppSettingsService.ScratchDirectory, BufferExtension, referenced);

        foreach (var file in new[] { AppSettingsService.SettingsFilePath, SettingsFile.Path, ConnectionStore.ConfigFilePath })
            AtomicFile.DeleteStranded(file);
    }

    /// <summary>
    /// <see cref="SweepAllExcept"/> for any folder of <c>&lt;guid&gt;<paramref name="extension"/></c>
    /// files. The kept pasted plans are swept by the same rules (#925).
    /// </summary>
    internal static void Sweep(string directory, string extension, IReadOnlyCollection<Guid> referenced)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(directory);

            // A folder an earlier release made keeps its old mode until it is set, so set it at each start.
            EnsurePrivateDirectory(directory);
        }
        catch
        {
            // Most commonly: the directory does not exist because nothing has ever
            // persisted a scratch buffer. Nothing to sweep either way.
            return;
        }

        var keep = referenced
            .Select(id => id.ToString("N") + extension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        /* An unreferenced buffer can hold text that was lost a moment ago: a crash came between
           the buffer and the list, or the list could not be saved (#496, #813, #1048). So a buffer
           is deleted only when it is marked as seen, and then only after the grace period. The
           start that finds any other one opens it. Chosen deletions (Don't Save, Save) delete
           directly and never come through here. */
        var cutoff = DateTime.UtcNow - OrphanGracePeriod;

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);

            try
            {
                if (name.EndsWith(OrphanMarkerExtension, StringComparison.OrdinalIgnoreCase))
                {
                    // A marker has nothing to time once its buffer is gone or referenced again.
                    var buffer = file[..^OrphanMarkerExtension.Length];
                    if (!File.Exists(buffer) || keep.Contains(Path.GetFileName(buffer)))
                        File.Delete(file);
                }
                else if (keep.Contains(name))
                {
                    continue;
                }
                else if (name.EndsWith(OriginExtension, StringComparison.OrdinalIgnoreCase))
                {
                    // It goes with its buffer. Alone, it is what a crash left before the buffer was written.
                    if (!File.Exists(file[..^OriginExtension.Length]) && File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                else if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    SweepOrphanBuffer(file, cutoff);
                }
                else if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    // Not a buffer (a stranded .tmp): its own age is what counts.
                    File.Delete(file);
                }
            }
            catch
            {
                // Locked or otherwise stuck — the next startup's sweep gets another turn.
            }
        }
    }

    /// <summary>
    /// Deletes an unreferenced buffer and its marker once the user has seen it and the grace
    /// period is over.
    /// </summary>
    private static void SweepOrphanBuffer(string buffer, DateTime cutoff)
    {
        var marker = buffer + OrphanMarkerExtension;

        if (ReadMark(buffer) != SeenMark || File.GetLastWriteTimeUtc(marker) >= cutoff)
            return;

        File.Delete(buffer);
        File.Delete(buffer + OriginExtension);
        File.Delete(marker);
    }
}
