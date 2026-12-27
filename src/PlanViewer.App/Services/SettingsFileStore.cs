using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace PlanViewer.App.Services;

/// <summary>
/// Shared corrupt/unreadable-file policy for <see cref="AppSettingsService"/>,
/// <see cref="ConnectionStore"/> and <see cref="SettingsFile"/>. Before this, all three treated
/// "exists but can't be parsed" and "exists but can't be read" the same as "does not exist":
/// defaults came back, and the very next save silently overwrote the user's file with those
/// defaults — for a read failure that might be transient (locked by another process, a network
/// share blip, antivirus), or a parse failure that lost content the user would want back.
///
/// <para>The two failure modes now diverge. A file that fails to PARSE is quarantined: moved
/// aside to a <c>.bad-&lt;UTC timestamp&gt;</c> sibling so the original bytes are never lost, and
/// the caller starts fresh from defaults exactly as it did before — a save right after is exactly
/// as safe as it always looked. A file that fails to READ is left exactly where it is: the caller
/// gets defaults back for this one read, but must refuse to save over the file until a later read
/// of the same path succeeds, because a locked-out reader can't tell whether what's on disk still
/// deserves to survive.</para>
/// </summary>
internal static class SettingsFileStore
{
    internal enum ReadOutcome
    {
        /// <summary>Parsed successfully.</summary>
        Loaded,

        /// <summary>No file at this path. Defaults; saves are allowed exactly as before.</summary>
        Missing,

        /// <summary>
        /// The file was read but did not parse — or parsed to the wrong shape (valid JSON, wrong
        /// structure; see <see cref="SettingsFile.Read"/>'s array-vs-object case). Moved aside to
        /// a <c>.bad-&lt;timestamp&gt;</c> sibling. Defaults; saves are allowed.
        /// </summary>
        Malformed,

        /// <summary>
        /// The file exists but could not even be read (locked, permissions) — or a Malformed
        /// file's quarantine move itself failed. Defaults; the caller must refuse to save over
        /// this path until a later read of it succeeds.
        /// </summary>
        Unreadable,
    }

    /// <summary>
    /// Reads <paramref name="path"/> and hands its text to <paramref name="parse"/>, applying the
    /// policy above. <paramref name="parse"/> should return null (or throw) for content that
    /// doesn't parse into a usable <typeparamref name="T"/> — a JSON syntax error and a
    /// structurally-valid-but-wrong-shape document (an array where an object was expected, a bare
    /// JSON <c>null</c>) are handled identically: neither is data worth keeping in place of the
    /// quarantine copy.
    /// </summary>
    /// <param name="path">The file to read.</param>
    /// <param name="logSource">Prefix for the Debug.WriteLine trace — the calling store's name.</param>
    /// <param name="parse">Parses the file's text into <typeparamref name="T"/>, or returns null/throws on bad content.</param>
    /// <param name="value">The parsed value on <see cref="ReadOutcome.Loaded"/>; null otherwise.</param>
    internal static ReadOutcome Read<T>(string path, string logSource, Func<string, T?> parse, out T? value)
        where T : class
    {
        if (!File.Exists(path))
        {
            value = null;
            return ReadOutcome.Missing;
        }

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"{logSource}: failed to read {path}: {ex.Message}");
            value = null;
            return ReadOutcome.Unreadable;
        }

        try
        {
            var parsed = parse(json);
            if (parsed != null)
            {
                value = parsed;
                return ReadOutcome.Loaded;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"{logSource}: failed to parse {path}: {ex.Message}");
        }

        value = null;
        return Quarantine(path, logSource) ? ReadOutcome.Malformed : ReadOutcome.Unreadable;
    }

    /// <summary>
    /// Moves an unparseable file aside so the next save can start clean without losing the
    /// original bytes. Returns false (and leaves the file exactly where it was) if the move
    /// itself fails — the caller then treats this the same as <see cref="ReadOutcome.Unreadable"/>.
    ///
    /// <para>Two readers can find the same broken file at once (the UI thread and the MCP
    /// server's). The name carries milliseconds and a counter, so they never collide on it, and
    /// a reader that finds the file already gone counts it as moved aside: the other reader
    /// moved it, and saving over the path is just as safe for both.</para>
    /// </summary>
    internal static bool Quarantine(string path, string logSource)
    {
        try
        {
            var stamped = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{path}.bad-{DateTime.UtcNow:yyyyMMddHHmmssfff}");
            var quarantined = stamped;
            for (var n = 1; File.Exists(quarantined); n++)
                quarantined = $"{stamped}-{n}";

            File.Move(path, quarantined, overwrite: false);
            Debug.WriteLine($"{logSource}: moved unreadable {path} to {quarantined}");
            return true;
        }
        catch (Exception ex) when (!File.Exists(path))
        {
            Debug.WriteLine($"{logSource}: {path} was already moved aside: {ex.Message}");
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"{logSource}: could not quarantine {path}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// How long a save waits for another copy's save to finish. The lock is held only for a file
    /// read and a file write, and a save can run on the UI thread. Only tests set it.
    /// </summary>
    internal static TimeSpan LockWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Called on a save's own thread when it first finds the lock held. Only tests set it.</summary>
    internal static Action? LockRefused { get; set; }

    /// <summary>
    /// Takes a store's save lock: <paramref name="lockPath"/> open with no sharing, which is an
    /// flock off Windows. The system closes the handle of a process that dies, so a crash does
    /// not keep the lock. A file another copy holds is tried again for up to
    /// <see cref="LockWait"/>, and then the save must not go ahead: it would write over what the
    /// other copy is saving. Null when no lock can be had here at all (a lock file the user may
    /// not open, a file system that refuses it); no wait changes that, and the save goes ahead
    /// without it.
    /// </summary>
    /// <param name="wait">How long to try, when that is not <see cref="LockWait"/>.</param>
    /// <exception cref="IOException">Another copy still held the lock after the wait.</exception>
    internal static FileStream? TryLockForSave(string lockPath, string logSource, TimeSpan? wait = null)
    {
        var longest = wait ?? LockWait;
        var waited = Stopwatch.StartNew();
        var refused = false;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsHeld(ex))
            {
                if (waited.Elapsed >= longest)
                {
                    throw new IOException("Another copy of Performance Studio is saving. Try again. " +
                        $"The lock file is {lockPath}.", ex);
                }

                if (!refused)
                    LockRefused?.Invoke();
                refused = true;
                Thread.Sleep(10);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"{logSource}: saving without the save lock: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Whether opening a file failed because another handle has it: a sharing or lock violation
    /// on Windows, EWOULDBLOCK from flock elsewhere (11 on Linux, 35 on macOS).
    /// </summary>
    private static bool IsHeld(IOException ex) => OperatingSystem.IsWindows()
        ? ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
        : ex.HResult is 11 or 35;

    /// <summary>
    /// An IOException naming <paramref name="path"/>, for the stores whose save methods must
    /// refuse to write instead of silently skipping (ConnectionStore.Save, SettingsFile.Update) —
    /// their callers need to hear why the save did not happen rather than have it swallowed.
    /// </summary>
    internal static IOException UnreadableSaveRefused(string path) => new(
        $"{path} could not be read, so nothing was written to it. Try again once the file is readable.");

    /// <summary>What to show for a save that failed: what was not saved, the file once, and why.</summary>
    internal static string NotSaved(string what, string path, Exception ex) =>
        ex.Message.Contains(path, StringComparison.Ordinal)
            ? $"{what} were not saved. {ex.Message}"
            : $"{what} were not saved to {path}. {ex.Message}";
}
