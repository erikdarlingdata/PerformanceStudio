using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace PlanViewer.App;

/// <summary>
/// The names and message grammar shared by both halves of single-instance startup (#489):
/// the launcher side in <see cref="Program"/> that decides whether to run or to hand its
/// work to an already-running instance, and the receiver side in <see cref="MainWindow"/>'s
/// pipe server that acts on what arrives.
///
/// <para><b>Why single-instance at all.</b> Every instance holds a whole-file
/// <c>AppSettings</c> snapshot and Save writes the whole file, so two instances make the
/// settings file last-write-wins: whichever exits second silently clobbers the other's
/// open_tabs and every other setting. AtomicFile prevents torn files, not lost updates.
/// A launch with a file argument already forwarded to the running instance over the named
/// pipe; a bare launch ran a full second instance and was exactly the clobber case.</para>
///
/// <para><b>Why the grammar is this shape.</b> The pipe protocol is one line per
/// connection, historically always a file path, and two other sender/receiver pairs speak
/// it: the SSMS extension's AppLauncher (sends plain paths, cannot be updated in lockstep
/// with the app) and any older Studio build still running across an upgrade. So the
/// activation message is not a version field or a framed header — it is a single reserved
/// line that an OLD receiver safely ignores: the pre-#489 handler's only guard is
/// <c>File.Exists(line)</c>, and <see cref="ActivateSentinel"/> contains characters that
/// are illegal in Windows file names, so it can never name an existing file there. An old
/// receiver reads it, finds no such file, drops it, and keeps serving — the worst-case
/// skew is a bare second launch that exits without surfacing anything, not a crash or a
/// junk tab.</para>
/// </summary>
internal static class SingleInstance
{
    /// <summary>
    /// The pipe every Studio sender and receiver has always shared — also written by the
    /// SSMS extension's AppLauncher, which is why the name can never change casually. It is
    /// the whole name on Windows. Elsewhere see <see cref="PipeAddress"/>.
    /// </summary>
    internal const string PipeName = "SQLPerformanceStudio_OpenFile";

    /// <summary>
    /// Unprefixed, so it lands in the default per-user-session <c>Local\</c> namespace on
    /// Windows — two users (or two RDP sessions) each get their own instance. Elsewhere the
    /// scope is wider than the name says, see <see cref="CreateSlotMutex"/>. Distinct from Lite's
    /// <c>PerformanceMonitorLite_SingleInstance</c>; the two apps must never see each other.
    /// </summary>
    internal const string MutexName = "SQLPerformanceStudio_SingleInstance";

    /// <summary>
    /// Escape hatch (#489): open a window of its own instead of handing the launch to the
    /// running instance. A user who runs two on purpose accepts settings last-write-wins as
    /// their informed choice — but not a duplicated session: the launch claims the slot
    /// first, and when another instance already holds it this process runs as a secondary
    /// (see <see cref="IsSecondaryInstance"/>). Stripped from argv before any file-open
    /// logic sees it.
    /// </summary>
    internal const string NewInstanceFlag = "--new-instance";

    /// <summary>
    /// True in a process started with <see cref="NewInstanceFlag"/> while another instance
    /// already owned the single-instance slot. Set once by <see cref="Program"/> before any
    /// window exists; nothing else in the product sets it. Tests that set it belong in the
    /// serial collection, because it changes what every settings save writes.
    ///
    /// <para><b>Why a secondary must not own the session.</b> The saved open-tab list and the
    /// scratch buffer folder have one writer by design: the owner rewrites the list on every
    /// tab change, names buffers by ids only it knows, and sweeps any buffer its own list
    /// does not name. A second process that restored that list would open a copy of every
    /// tab, share the owner's buffer ids so that both windows write, drop and sweep the same
    /// files, and whichever window closed last would overwrite the other's list.</para>
    ///
    /// <para><b>What a secondary does instead.</b> It restores nothing (a file argument still
    /// opens; otherwise the usual new tab), never writes the list or a scratch buffer, never
    /// sweeps the buffer folder, and keeps the list already on disk when it saves settings
    /// (see <c>AppSettingsService.Save</c>). What it loses is session restore for its own
    /// tabs: they are not reopened at the next start, whether it closed cleanly or crashed,
    /// and its scratch tabs have no crash recovery. The unsaved-changes prompts do not depend
    /// on persistence and work as they always have.</para>
    ///
    /// <para>Not set on the launch path where a non-owner runs fully after the pipe hand-off
    /// failed (see <c>Program.Main</c>): that launch never asked for a second window, so it
    /// keeps the pre-#489 behavior.</para>
    /// </summary>
    internal static bool IsSecondaryInstance { get; set; }

    /// <summary>
    /// The line a bare second launch sends to mean "surface your main window". The
    /// double-colons make it unrepresentable as a Windows file name on purpose — see the
    /// class comment for why that property is the entire backward-compatibility story.
    /// </summary>
    internal const string ActivateSentinel = "::activate::";

    /// <summary>
    /// Creates or opens the mutex that is the single-instance slot, and takes it when it is new.
    ///
    /// <para><b>Windows</b> keeps the plain name in its default scope: the installed release and
    /// the next one have to see each other during an update.</para>
    ///
    /// <para><b>Linux and macOS</b> (#836): .NET scopes a plain name to the shell session there,
    /// so a start from the desktop menu and a start from a terminal each found the slot free and
    /// then both wrote the same settings and scratch files. The options widen it to all of this
    /// user's sessions and keep it apart from every other user's. A killed owner does not keep
    /// the slot: .NET sees that no process has the mutex's file open any more and starts it
    /// again.</para>
    /// </summary>
    internal static Mutex CreateSlotMutex(string name, out bool createdNew) =>
        OperatingSystem.IsWindows()
            ? new Mutex(initiallyOwned: true, name, out createdNew)
            : new Mutex(
                initiallyOwned: true,
                name,
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false },
                out createdNew);

    /// <summary>
    /// What both ends of the pipe open for <paramref name="pipeName"/>, scoped like the slot:
    /// one per user, shared by all of that user's sessions.
    ///
    /// <para>Windows takes the name as it is. Elsewhere the pipe is a socket file, and .NET puts a
    /// bare name in the temp folder. That folder is often shared by every user, where the first
    /// user's file stops the second user's server, and it follows <c>TMPDIR</c>, which can differ
    /// between one user's sessions. So the path is fixed, under the <c>/tmp</c> that .NET also
    /// uses for the mutex, and ends in the user id. It is short: macOS allows 104 bytes.</para>
    /// </summary>
    internal static string PipeAddress(string pipeName) =>
        OperatingSystem.IsWindows() ? pipeName : $"/tmp/{pipeName}-{GetEffectiveUserId()}";

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    /// <summary>
    /// The receiver's end of the pipe. CurrentUserOnly gives the pipe an access list that
    /// names only this user, so another account on the machine can neither send it a line
    /// nor connect and hold its single server slot.
    /// </summary>
    internal static NamedPipeServerStream CreatePipeServer(string pipeName = PipeName) =>
        new(PipeAddress(pipeName), PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>
    /// A sender's end of the pipe. CurrentUserOnly makes Connect check that the pipe it
    /// reached was created by this user, so a pipe of the same name that another account
    /// created first never receives a path. On Windows the check also compares elevation:
    /// an elevated launch does not hand its file to a running instance that is not
    /// elevated, and opens its own window instead.
    /// </summary>
    internal static NamedPipeClientStream CreatePipeClient(string pipeName = PipeName) =>
        new(".", PipeAddress(pipeName), PipeDirection.Out, PipeOptions.CurrentUserOnly);

    /// <summary>What one received pipe line means. See <see cref="Classify"/>.</summary>
    internal enum PipeMessage
    {
        /// <summary>Blank, or a path that doesn't exist — dropped silently, exactly as the pre-#489 receiver did.</summary>
        Ignore,

        /// <summary>The <see cref="ActivateSentinel"/> — a bare second launch asking this window to surface.</summary>
        Activate,

        /// <summary>An existing file — the SSMS extension or a second launch handing over a path to open.</summary>
        OpenFile,
    }

    /// <summary>
    /// The receiver's dispatch decision for one pipe line, extracted from the pipe loop so
    /// it can be pinned by tests without a pipe.
    ///
    /// <para>The sentinel is checked before <c>File.Exists</c>, not after: on Windows the
    /// order can't matter (the sentinel is an illegal file name), but on Linux a file named
    /// <c>::activate::</c> is representable, and the reserved meaning must win over any
    /// such file. <c>File.Exists</c> on a garbage line returns false rather than throwing,
    /// which is what made the old receiver's guard safe and keeps this one safe too.</para>
    /// </summary>
    internal static PipeMessage Classify(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return PipeMessage.Ignore;

        if (string.Equals(line, ActivateSentinel, StringComparison.Ordinal))
            return PipeMessage.Activate;

        if (File.Exists(line))
            return PipeMessage.OpenFile;

        return PipeMessage.Ignore;
    }

    /// <summary>True when argv carries <see cref="NewInstanceFlag"/> anywhere.</summary>
    internal static bool NewInstanceRequested(string[] args) =>
        args.Any(IsNewInstanceFlag);

    /// <summary>
    /// Argv minus every <see cref="NewInstanceFlag"/>, order otherwise preserved. Applied
    /// in BOTH places argv is consumed: <see cref="Program.Main"/> (so the forwarded path
    /// and the args handed to Avalonia are clean) and
    /// <see cref="MainWindow.OpenFromStartupArgs"/> (which reads the raw
    /// <c>Environment.GetCommandLineArgs()</c> itself, so Program's scrubbed copy never
    /// reaches it). Without the second scrub, "PerformanceStudio.exe --new-instance
    /// file.sqlplan" would see the flag at args[1] instead of the file. The flag happens to
    /// fail that path's <c>File.Exists</c> guard today, but the file arg behind it would
    /// still be skipped — being explicit here is what makes the flag invisible rather than
    /// merely unlucky.
    /// </summary>
    internal static string[] StripNewInstanceFlag(string[] args) =>
        args.Where(a => !IsNewInstanceFlag(a)).ToArray();

    /// <summary>
    /// The file argument as a full path, for sending to a running instance. That instance has its
    /// own working directory, so a relative path from a terminal would be checked against the wrong
    /// folder there. The <see cref="ActivateSentinel"/>, an empty argument (Path.GetFullPath throws
    /// on one) and a malformed path come back unchanged. The message stays one path string, so an
    /// older running instance still accepts it.
    /// </summary>
    internal static string ResolveFileArgument(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument) ||
            string.Equals(argument, ActivateSentinel, StringComparison.Ordinal))
            return argument;

        try
        {
            return Path.GetFullPath(argument);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return argument;
        }
    }

    /// <summary>
    /// Case-insensitive, because Windows users type flags in whatever case survived their
    /// muscle memory and there is no second flag for this one to collide with.
    /// </summary>
    private static bool IsNewInstanceFlag(string arg) =>
        string.Equals(arg, NewInstanceFlag, StringComparison.OrdinalIgnoreCase);
}
