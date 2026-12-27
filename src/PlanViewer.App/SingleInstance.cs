using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using PlanViewer.App.Services;

namespace PlanViewer.App;

/// <summary>
/// The names and message grammar shared by both halves of single-instance startup (#489):
/// the launcher side in <see cref="Program"/> that decides whether to run or to hand its
/// work to an already-running instance, and the receiver side in <see cref="MainWindow"/>'s
/// pipe server that acts on what arrives.
///
/// <para><b>Why single-instance at all.</b> Each instance keeps its own snapshot of
/// <c>AppSettings</c>. Save writes only what its process changed, but the open tabs are one
/// list, and they follow the owner: two owners would write it over each other, and the one
/// that exits last would decide which tabs the next start restores.</para>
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
    /// The pipe's name, which the SSMS extension's AppLauncher also has. On Windows the address is
    /// this name and the desktop session's id, and this name alone is the address of v1.35.0 and
    /// older. Elsewhere the pipe is a socket file, see
    /// <see cref="PipeAddress"/>, and this name alone is the address of v1.34.0 and older,
    /// see <see cref="CreateReleasedBuildClient"/>. That means the released builds: nightly builds
    /// from dev between #836 and #851 used another address there and are not covered. Off Windows,
    /// a released one started while a newer owner runs, which takes a downgrade, hands over to a
    /// name that nobody serves and runs as a second owner.
    /// </summary>
    internal const string PipeName = "SQLPerformanceStudio_OpenFile";

    /// <summary>
    /// Unprefixed, so it lands in the default per-user-session <c>Local\</c> namespace on
    /// Windows — two users (or two RDP sessions) each get their own instance. Elsewhere the
    /// slot is a lock file, one per settings folder, see <see cref="TryClaimSlot"/>. Distinct from Lite's
    /// <c>PerformanceMonitorLite_SingleInstance</c>; the two apps must never see each other.
    /// </summary>
    internal const string MutexName = "SQLPerformanceStudio_SingleInstance";

    /// <summary>
    /// Escape hatch (#489): open a window of its own instead of handing the launch to the
    /// running instance. A user who runs two on purpose accepts last-write-wins for a setting
    /// both change as their informed choice — but not a duplicated session: the launch claims
    /// the slot first, and when another instance already holds it this process runs as a
    /// secondary (see <see cref="IsSecondaryInstance"/>). Stripped from argv before any
    /// file-open logic sees it.
    /// </summary>
    internal const string NewInstanceFlag = "--new-instance";

    /// <summary>
    /// True in a process that runs while another instance owns the single-instance slot: one
    /// started with <see cref="NewInstanceFlag"/>, or one that could not hand its work over,
    /// see <c>Program.HandOverOrClaim</c>. Set once by <see cref="Program"/> before any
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
    /// </summary>
    internal static bool IsSecondaryInstance { get; set; }

    /// <summary>
    /// The argv the window opens files from, set by <see cref="Program"/>: the process's own, less
    /// the files a running instance took. Null in a test host, whose argv is the test runner's and
    /// can name files that exist, such as its pipe off Windows.
    /// </summary>
    internal static string[]? StartupArguments { get; set; }

    /// <summary>
    /// What the window tells the user at its start about the pipe, null when there is nothing to
    /// say. Set by <c>Program.NoteUnusablePipe</c>.
    /// </summary>
    internal static string? PipeNotice { get; set; }

    /// <summary>
    /// The line a bare second launch sends to mean "surface your main window". The
    /// double-colons make it unrepresentable as a Windows file name on purpose — see the
    /// class comment for why that property is the entire backward-compatibility story.
    /// </summary>
    internal const string ActivateSentinel = "::activate::";

    /// <summary>How long a connected sender has to send its line before the next one is served.</summary>
    internal static readonly TimeSpan PipeReadLimit = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>How often the receiver looks, off Windows, whether its socket file is still there.</summary>
    private static readonly TimeSpan SocketCheckInterval = TimeSpan.FromMinutes(1);

    // How long a server whose socket file has gone still takes a sender that had connected.
    private static readonly TimeSpan GoneSocketGrace = TimeSpan.FromSeconds(1);

    // The file names off Windows: the lock in UserFolder(), the socket there too unless its path is
    // too long, see PipeAddress. Short, because a socket path has little room.
    private const string SocketFileName = "pipe";
    private const string LockFileName = "lock";

    private const UnixFileMode OwnerOnly =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Takes the single-instance slot. The result holds it until it is disposed or the process
    /// ends. Null means another process holds it. Throws where the slot cannot be used at all.
    ///
    /// <para><b>Windows</b> uses a named mutex under the plain name in its default scope: the
    /// installed release and the next one have to see each other during an update.</para>
    ///
    /// <para><b>Linux and macOS</b> (#836, #848) lock a file in <see cref="UserFolder"/>. A named
    /// mutex cannot be the slot there: .NET 10 builds the folder for it from <c>XDG_RUNTIME_DIR</c>
    /// or <c>HOME</c> on Linux and from <c>TMPDIR</c> on macOS, so two sessions of one user can get
    /// two slots. A killed owner does not keep the lock, because the kernel drops it.</para>
    ///
    /// <para>A file system can refuse locks, and then this throws, see the second lock call below.
    /// One that accepts the call without enforcing it cannot be told apart.</para>
    ///
    /// <para>v1.34.0 and older hold only the named mutex there, so it is claimed as well, and the
    /// caller is the owner only when both are free. That second claim is needed only while one of
    /// those builds can still be running. It sees one only where .NET gives both processes the same
    /// mutex, which takes the same shell session and environment.</para>
    /// </summary>
    /// <param name="name">The mutex's name.</param>
    /// <param name="folder">Where the lock file goes off Windows, <see cref="UserFolder"/> when null.</param>
    /// <param name="takeLock">The lock call off Windows, <see cref="TakeLock"/> when null.</param>
    internal static IDisposable? TryClaimSlot(
        string name, string? folder = null, Func<SafeFileHandle, int>? takeLock = null)
    {
        if (OperatingSystem.IsWindows())
        {
            Mutex mutex;
            bool createdNew;
            try
            {
                mutex = new Mutex(initiallyOwned: true, name, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                /* The mutex is there and this process may not open it, so another copy holds the
                   slot: one that runs elevated, beside this launch that does not (#930). */
                return null;
            }

            if (createdNew)
                return mutex;

            /* Another process owns it. Close our handle right away: if this launch ends up
               running anyway (the pipe fallback in Program), a lingering handle would keep the
               kernel object alive after the real owner exits, and a THIRD launch would then
               see the name taken with nobody serving the pipe behind it. */
            mutex.Dispose();
            return null;
        }

        if (FileLockingDisabled())
            throw new IOException(
                "file locking is turned off for .NET (DOTNET_SYSTEM_IO_DISABLEFILELOCKING or " +
                "System.IO.DisableFileLocking), so a lock file cannot hold the single-instance slot");

        folder ??= UserFolder();
        RequirePrivateFolder(folder);

        var path = Path.Combine(folder, LockFileName);
        FileStream lockFile;
        try
        {
            // FileShare.None is an exclusive flock here. The file stays when the owner exits.
            lockFile = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (ex.HResult == LockHeldError)
        {
            return null;
        }

        /* .NET ignores every failure of its own flock except "would block", so where a file system
           refuses locks, each launch would hold an open, unlocked file. Ask again on the same
           descriptor: it changes nothing when the lock is held already, and a second opening of the
           file would prove nothing, since on NFS the locks of one process never conflict. */
        int error;
        try
        {
            error = (takeLock ?? TakeLock)(lockFile.SafeFileHandle);
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }

        if (error != 0)
        {
            lockFile.Dispose();
            if (error == LockHeldError)
                return null;

            throw new IOException($"the file system refused the lock on {path} (error {error})");
        }

        Mutex? releasedBuildMutex = null;
        var releasedBuildRuns = false;
        try
        {
            /* Not owned: an older build asks only whether the name exists, and a handle that no
               thread owns can be closed from any thread. */
            releasedBuildMutex = new Mutex(initiallyOwned: false, name, out var createdNew);
            releasedBuildRuns = !createdNew;
        }
        catch (Exception)
        {
            // The lock file is the slot. A mutex that cannot be used counts as free.
        }

        var slot = new LockAndMutex(lockFile, releasedBuildMutex);
        if (!releasedBuildRuns)
            return slot;

        slot.Dispose();
        return null;
    }

    /// <summary>
    /// Asks for an exclusive <c>flock</c> on an open file without waiting for it. Zero when the
    /// descriptor then holds it, the system's error number when not.
    /// </summary>
    internal static int TakeLock(SafeFileHandle file)
    {
        // LOCK_EX | LOCK_NB. .NET's pal_io.c asserts its one set of these against the header on
        // every Unix it builds for, so Linux and macOS have the same values.
        const int exclusiveWithoutWaiting = 2 | 4;
        // EINTR, also the same on both.
        const int interrupted = 4;

        int error;
        do
        {
            error = Flock(file, exclusiveWithoutWaiting) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        while (error == interrupted);

        return error;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle file, int operation);

    /// <summary>Both claims off Windows. The mutex goes first, so it is gone once the lock is free.</summary>
    private sealed class LockAndMutex(FileStream lockFile, Mutex? mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex?.Dispose();
            lockFile.Dispose();
        }
    }

    /// <summary>
    /// EWOULDBLOCK, which .NET gives as the HResult when another process holds the lock. Both
    /// systems define it as EAGAIN: 11 in Linux's <c>asm-generic/errno-base.h</c>, and 35 in
    /// macOS's <c>sys/errno.h</c>.
    /// </summary>
    private static int LockHeldError => OperatingSystem.IsLinux() ? 11 : 35;

    /// <summary>
    /// Whether .NET skips file locks, read as .NET 10 reads it: the environment variable when it
    /// says 1, true, 0 or false, and the AppContext switch otherwise. With locks off every launch
    /// could open the lock file, so each would be an owner.
    /// </summary>
    internal static bool FileLockingDisabled()
    {
        var variable = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
        if (variable == "1" || string.Equals(variable, bool.TrueString, StringComparison.OrdinalIgnoreCase))
            return true;
        if (variable == "0" || string.Equals(variable, bool.FalseString, StringComparison.OrdinalIgnoreCase))
            return false;

        return AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var disabled) && disabled;
    }

    /// <summary>
    /// The folder, off Windows, for the slot's lock file and the pipe's socket: <c>run</c> in the
    /// app's settings folder. Two instances conflict over the settings files, so the slot is beside
    /// them. Every session of one user with those settings gets the same one, whatever its
    /// <c>TMPDIR</c> or <c>XDG_RUNTIME_DIR</c> says, and no age cleaner empties it. Only a socket
    /// whose path would be too long here goes elsewhere, see <see cref="PipeAddress"/>.
    /// </summary>
    internal static string UserFolder()
    {
        var settings = AppSettingsService.SettingsDirectory;
        if (!Path.IsPathRooted(settings))
            throw new IOException("there is no home folder to keep the lock file in");

        return Path.Combine(settings, "run");
    }

    /// <summary>
    /// Creates <paramref name="folder"/> when it is missing, and throws <see cref="IOException"/>
    /// unless it is then a real directory, owned by this user, that only this user has rights to.
    /// A directory of this user's own with other mode bits is set to 0700. A link, or anything
    /// another user owns, is left as it is and not used.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static void RequirePrivateFolder(string folder)
    {
        // Leaves an existing entry as it is.
        Directory.CreateDirectory(folder, OwnerOnly);

        /* .NET has no call that returns a file's owner, but its tar writer records it. One entry
           is one lstat, so the type, owner and mode are read together and a link is seen as a
           link. Trying a chmod instead would not do: it succeeds for root on any user's folder. */
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, TarEntryFormat.Gnu, leaveOpen: true))
            writer.WriteEntry(folder, "folder");
        archive.Position = 0;
        using var reader = new TarReader(archive);
        var entry = reader.GetNextEntry()!;

        /* Uid is an int, so a user id of 2^31 or more comes back negative, and the cast puts it
           back. If .NET cannot carry such an id at all, this method throws, and the launch says so
           and runs fully. */
        if (entry.EntryType != TarEntryType.Directory || unchecked((uint)entry.Uid) != GetEffectiveUserId())
            throw new IOException($"{folder} is not a directory owned by this user");

        if (entry.Mode != OwnerOnly)
            File.SetUnixFileMode(folder, OwnerOnly);
    }

    /// <summary>
    /// Where both ends of the pipe meet, scoped like the slot.
    ///
    /// <para>Windows pipe names are shared by the whole machine, so there the address is
    /// <paramref name="pipeName"/> and this desktop session's id. Elsewhere the pipe is a socket
    /// file in <paramref name="folder"/> (<see cref="UserFolder"/> when null), so there the folder
    /// and not the name tells two pipes apart. A socket path has little room, so when it does not
    /// fit there, both ends use <see cref="ShortSocketFolder"/> instead. This is the one place
    /// that chooses. The folders are checked on every call, so for every server and client.</para>
    ///
    /// <para>It throws when a folder cannot be used: <see cref="IOException"/> from the checks here,
    /// or whatever creating, reading or setting a folder throws, such as
    /// <see cref="UnauthorizedAccessException"/>.</para>
    /// </summary>
    internal static string PipeAddress(string pipeName, string? folder = null)
    {
        if (OperatingSystem.IsWindows())
            return WindowsPipeName(pipeName, WindowsSessionId);

        folder ??= UserFolder();
        RequirePrivateFolder(folder);

        // The size of sun_path, which also holds the terminating zero.
        var room = OperatingSystem.IsLinux() ? 108 : 104;
        var address = Path.Combine(folder, SocketFileName);
        if (Encoding.UTF8.GetByteCount(address) < room)
            return address;

        var shortFolder = ShortSocketFolder(folder);
        // The per-user folder first: /tmp is shared, so it has to be this user's own before anything goes in.
        RequirePrivateFolder(Path.GetDirectoryName(shortFolder)!);
        RequirePrivateFolder(shortFolder);
        return Path.Combine(shortFolder, SocketFileName);
    }

    internal static string WindowsPipeName(string pipeName, int sessionId) => $"{pipeName}_{sessionId}";

    /// <summary>The Windows desktop session this process runs in.</summary>
    internal static int WindowsSessionId => SessionId.Value;

    // Lazy, so that macOS and Linux never read it.
    private static readonly Lazy<int> SessionId = new(() =>
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.SessionId;
    });

    /// <summary>
    /// Whether the server that <paramref name="client"/> reached runs in the Windows desktop
    /// session <paramref name="sessionId"/>. The name of a released build's pipe does not say.
    /// </summary>
    internal static bool ServerIsInSession(NamedPipeClientStream client, int sessionId) =>
        GetNamedPipeServerSessionId(client.SafePipeHandle, out var server) && server == (uint)sessionId;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

    /// <summary>
    /// Why <see cref="PipeAddress"/> fails, null when it does not. Asked twice: an owner that is
    /// exiting removes its folder under /tmp, which can land between the steps of one check.
    /// </summary>
    internal static Exception? PipeAddressError(string pipeName, string? folder = null)
    {
        Exception? error = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                PipeAddress(pipeName, folder);
                return null;
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }

        return error;
    }

    /// <summary>This process cannot make the pipe's address, so no later try can hand anything over.</summary>
    internal sealed class NoPipeAddressException(Exception cause) : IOException(cause.Message, cause);

    /// <summary>
    /// The folder for the socket when its path beside the lock file in <paramref name="folder"/>
    /// is too long: <c>/tmp/SQLPerformanceStudio-uid/hash</c>. It comes from the user id and that
    /// folder alone, never from <c>TMPDIR</c> or <c>XDG_RUNTIME_DIR</c>, so every session of one
    /// user finds the same socket. It only names the folder.
    /// </summary>
    internal static string ShortSocketFolder(string folder)
    {
        // The hash is of the full path, so two settings folders of one user get two sockets.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(folder)));
        return $"/tmp/SQLPerformanceStudio-{GetEffectiveUserId()}/{Convert.ToHexString(hash, 0, 8)}";
    }

    /// <summary>
    /// Off Windows, for the owner of the slot as it exits: removes its socket and the folder under
    /// /tmp that a long settings path gave it (see <see cref="PipeAddress"/>), unless something else
    /// is in that folder. The per-user folder above it stays. Nothing happens where the socket is
    /// beside the lock file, or where the folder cannot be used. A full instance that runs without
    /// the slot and serves the same socket makes it again, see <see cref="ListenAsync"/>.
    /// </summary>
    internal static void RemoveShortSocketFolder(string? folder = null)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            folder ??= UserFolder();
            var address = PipeAddress(PipeName, folder);
            if (address == Path.Combine(folder, SocketFileName))
                return;

            File.Delete(address);
            Directory.Delete(Path.GetDirectoryName(address)!);
        }
        catch (Exception)
        {
            // The app is closing. An empty folder left under /tmp costs nothing.
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    /// <summary>
    /// The receiver's end of the pipe. CurrentUserOnly gives the pipe an access list that
    /// names only this user, so another account on the machine can neither send it a line
    /// nor connect and hold its single server slot.
    /// </summary>
    internal static NamedPipeServerStream CreatePipeServer(string pipeName = PipeName, string? folder = null) =>
        new(PipeAddress(pipeName, folder), PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>
    /// A sender's end of the pipe. CurrentUserOnly makes Connect check that the pipe it
    /// reached was created by this user, so a pipe of the same name that another account
    /// created first never receives a path. On Windows the check also compares elevation:
    /// an elevated launch does not hand its file to a running instance that is not
    /// elevated, and opens its own window instead.
    /// </summary>
    internal static NamedPipeClientStream CreatePipeClient(string pipeName = PipeName, string? folder = null) =>
        new(".", PipeAddress(pipeName, folder), PipeDirection.Out, PipeOptions.CurrentUserOnly);

    /// <summary>
    /// A sender's end of the pipe of a released build that serves the bare name: v1.35.0 and older
    /// on Windows, v1.34.0 and older elsewhere, where .NET puts the socket under <c>TMPDIR</c>.
    /// On Windows, check <see cref="ServerIsInSession"/> before a send. CurrentUserOnly as for
    /// <see cref="CreatePipeClient"/>. Needed only while one of those builds can still be running.
    /// </summary>
    internal static NamedPipeClientStream CreateReleasedBuildClient(string pipeName = PipeName) =>
        new(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);

    /// <summary>
    /// The receiver's loop: one line from each connection, until
    /// <paramref name="cancellationToken"/> is cancelled. Windows gets a new server for each
    /// connection, the others keep theirs while it works. The next connection is taken when
    /// <paramref name="receive"/> completes, so it must not wait for the line to be acted on.
    ///
    /// <para>A sender that sends nothing within <paramref name="readLimit"/> is dropped, so it
    /// cannot keep the one server slot. A server that cannot be made or served is retried after a
    /// second. Off Windows that delay doubles up to a minute, because a folder that cannot be used
    /// does not mend by itself. On Windows it stays at a second, so that a second window takes the
    /// pipe soon after its owner exits. It waits between tries with <paramref name="delay"/>, which
    /// is <see cref="Task.Delay(TimeSpan, CancellationToken)"/> when null.</para>
    ///
    /// <para>Off Windows, <paramref name="socketFile"/> names the server's socket. A cleaner can
    /// remove that file, and so can another full instance when it exits, while the server goes on
    /// listening where nobody can reach it. So while it waits for a sender, the loop looks every
    /// <paramref name="socketCheck"/> (<see cref="SocketCheckInterval"/> when null) whether the file
    /// is there, and makes a new server when it is not. First a sender that had already connected
    /// has <paramref name="socketGrace"/> (<see cref="GoneSocketGrace"/> when null) to be taken,
    /// which <paramref name="delay"/> waits for too.</para>
    ///
    /// <para>Off Windows <paramref name="disconnect"/> lets go of a sender,
    /// <see cref="NamedPipeServerStream.Disconnect"/> when null. A server that cannot is closed, and
    /// a new one is made.</para>
    /// </summary>
    internal static async Task ListenAsync(
        Func<NamedPipeServerStream> createServer,
        Func<string?, Task> receive,
        TimeSpan readLimit,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<string>? socketFile = null,
        TimeSpan? socketCheck = null,
        TimeSpan? socketGrace = null,
        Action<NamedPipeServerStream>? disconnect = null)
    {
        delay ??= Task.Delay;
        var retryDelay = FirstRetryDelay;
        NamedPipeServerStream? server = null;

        void Close()
        {
            server?.Dispose();
            server = null;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                server ??= createServer();

                var watched = OperatingSystem.IsWindows() ? null : socketFile?.Invoke();
                if (!await WaitForSenderAsync(
                        server, watched, socketCheck ?? SocketCheckInterval, socketGrace ?? GoneSocketGrace,
                        delay, cancellationToken))
                {
                    Close();
                    continue;
                }

                retryDelay = FirstRetryDelay;

                string? line;
                using (var reader = new StreamReader(server, leaveOpen: true))
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    limit.CancelAfter(readLimit);
                    line = await reader.ReadLineAsync(limit.Token);
                }

                // Before the server lets go of the sender, so that a failure there does not lose the line.
                await receive(line);

                if (OperatingSystem.IsWindows())
                {
                    Close();
                    continue;
                }

                /* Off Windows a sender that connects before the next wait is queued on this
                   server's listening socket and told its line was delivered, and closing the
                   server would drop it. Several files arrive back to back, so it is kept. On
                   Windows such a sender cannot connect until there is a server for it. */
                try
                {
                    if (disconnect != null)
                        disconnect(server);
                    else
                        server.Disconnect();
                }
                catch (Exception)
                {
                    Close();
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down, which ends the loop, or a sender that ran out of time.
                Close();
            }
            catch
            {
                // Pipe error (e.g. another instance already holds the single
                // server slot). Back off before retrying so we don't spin at
                // 100% CPU recreating the listener in a tight loop.
                Close();
                try { await delay(retryDelay, cancellationToken); }
                catch (OperationCanceledException) { break; }

                if (!OperatingSystem.IsWindows())
                    retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, LongestRetryDelay.Ticks));
            }
        }

        Close();
    }

    /// <summary>
    /// Waits for a sender to connect. With a <paramref name="socketFile"/> it looks every
    /// <paramref name="every"/> whether that file is still there, and answers false when it is not,
    /// since no new sender can then reach this server. A sender that is taken within
    /// <paramref name="grace"/> of that look, waited for with <paramref name="delay"/>, still counts.
    /// </summary>
    private static async Task<bool> WaitForSenderAsync(
        NamedPipeServerStream server, string? socketFile, TimeSpan every, TimeSpan grace,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
    {
        if (socketFile == null)
        {
            await server.WaitForConnectionAsync(cancellationToken);
            return true;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connection = server.WaitForConnectionAsync(stop.Token);
        try
        {
            while (await Task.WhenAny(connection, Task.Delay(every, stop.Token)) != connection
                && !cancellationToken.IsCancellationRequested)
            {
                if (File.Exists(socketFile))
                    continue;

                /* A sender that connected before the file went may still be waiting to be taken,
                   and closing the server now would lose its line. No other can connect. */
                if (await Task.WhenAny(connection, delay(grace, stop.Token)) != connection)
                    await stop.CancelAsync();
                break;
            }

            // Takes a connection that arrived in spite of the cancel.
            await connection;
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            // Ends the pause that is still running.
            await stop.CancelAsync();
        }
    }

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
    /// The arguments that name an existing file, as full paths, in the order given. See
    /// <see cref="ResolveFileArgument"/>.
    /// </summary>
    internal static IReadOnlyList<string> FileArguments(IEnumerable<string> arguments) =>
        arguments.Select(ResolveFileArgument).Where(File.Exists).ToList();

    /// <summary>
    /// Case-insensitive, because Windows users type flags in whatever case survived their
    /// muscle memory and there is no second flag for this one to collide with.
    /// </summary>
    private static bool IsNewInstanceFlag(string arg) =>
        string.Equals(arg, NewInstanceFlag, StringComparison.OrdinalIgnoreCase);
}
