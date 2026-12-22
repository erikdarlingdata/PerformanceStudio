using Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using PlanViewer.App.Services;
using Velopack;

namespace PlanViewer.App;

class Program
{
    /// <summary>
    /// Held — never released — by the instance that owns the single-instance slot (#489).
    /// The OS tears the mutex down when the process exits, crash included, so there is no
    /// release path to get wrong; a static field keeps the handle rooted for the whole run
    /// (the previous mutex attempt died precisely because its handle was disposed the
    /// moment the acquiring method returned, so no instance ever actually held it).
    /// </summary>
    private static IDisposable? _singleInstanceSlot;

    [STAThread]
    public static void Main(string[] args)
    {
        // Last-resort diagnostics: issue #415 was a crash-to-desktop that left
        // nothing on disk. These can't stop a dispatcher-thread crash, but they
        // leave a stack trace in the crash log.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            CrashLogger.Write("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLogger.Write("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        var velopack = VelopackApp.Build();
        if (OperatingSystem.IsWindows())
        {
            // Clean up the .sqlplan association on uninstall. Velopack's uninstall
            // hooks are Windows-only, which lines up — the association cleanup that
            // needs them is Windows too (Linux ships as a plain zip, no uninstaller).
            velopack = velopack.OnBeforeUninstallFastCallback((_) => FileAssociationService.Unregister());
        }
        velopack.Run();

        /* #489: every instance holds a whole-file AppSettings snapshot and Save writes the
           whole file, so a second instance makes the settings file last-write-wins — the
           instance that exits second silently clobbers the other's open_tabs and every
           other setting (AtomicFile prevents torn writes, not lost updates). File-argument
           launches already forwarded to the running instance over the pipe; a BARE second
           launch ran a full instance and was exactly the clobber case. So unless the user
           explicitly asks for a second instance, a launch that finds one running hands it
           its work — a file path, or a bare "surface yourself" — and exits. A launch that
           does ask (--new-instance) still gets its own window, but it claims the slot first
           and, if another instance already holds it, runs as a secondary that leaves the
           saved session alone — see ClaimSlotForNewInstance. */
        var newInstanceRequested = SingleInstance.NewInstanceRequested(args);

        // The flag is a launcher directive, not a file: strip it so nothing downstream can
        // mistake it for a path ("PerformanceStudio.exe --new-instance file.sqlplan" must
        // still open the file). MainWindow re-reads the raw argv and scrubs it again itself.
        var effectiveArgs = SingleInstance.StripNewInstanceFlag(args);

        if (!newInstanceRequested)
        {
            /* The pre-#489 forwarding, kept first and unchanged: a with-file launch tries
               the pipe before anything else. Beyond being the common case, probing before
               the mutex makes the WITH-FILE path version-skew-proof — an already-running
               build that predates the mutex answers its pipe but holds no mutex, and a
               mutex-first flow would run a second full window beside it instead of handing
               the file over.

               A BARE launch during that same skew is the one #489 case deliberately left
               open: it cannot probe first, because an old receiver silently drops the
               sentinel (File.Exists guard) while delivery still reports success — the
               launch would exit having surfaced nothing, which is worse than a second
               instance. So a bare launch beside a pre-mutex build claims the free mutex
               and runs fully: the pre-#489 status quo, for one transient upgrade window
               that ends when the old instance exits. Documented rather than solved; a
               real fix needs an acknowledged (duplex) surfacing protocol. */
            // Resolved here, once: the running instance checks the path against its own working directory.
            var fileArgument = effectiveArgs.Length > 0
                ? SingleInstance.ResolveFileArgument(effectiveArgs[0])
                : null;

            if (fileArgument != null && TrySendToRunningInstance(fileArgument, maxAttempts: 1))
                return;

            if (!TryBecomeSingleInstanceOwner())
            {
                /* Another instance owns the slot but hasn't answered its pipe yet — bare
                   launches never probed above, and a with-file probe may have raced the
                   owner's boot (the pipe server starts in the MainWindow constructor,
                   which on a cold start is seconds after its Main). Retry for ~2s before
                   giving up on delivery. */
                var message = fileArgument ?? SingleInstance.ActivateSentinel;
                if (TrySendToRunningInstance(message, maxAttempts: 4, slotIsHeld: true))
                    return;

                /* Delivery failed after retries: the owner is wedged, exiting, or still
                   booting slowly. Losing the user's action — their double-clicked file, or
                   the app simply appearing at all — is worse than a rare second instance,
                   so fall through and run fully. This is also the honest residue of the
                   startup race: two simultaneous bare launches can BOTH end up proceeding
                   when the loser's retries run out before the winner's pipe exists. The
                   mutex closes most of that window; what remains falls back to the
                   pre-#489 last-write-wins behavior, which is the accepted floor. */
            }
        }
        else
        {
            // --new-instance: never handed to a running instance, but it still claims the slot.
            ClaimSlotForNewInstance();
        }

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(effectiveArgs);

        // Reached only at app shutdown. Statics are GC roots, so the field alone keeps the
        // owner's mutex handle alive; this read exists to say out loud that the handle's
        // LIFETIME is the point (and to keep the field from reading as write-only).
        GC.KeepAlive(_singleInstanceSlot);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    /// <summary>How a launch that found the slot held ended.</summary>
    internal enum HandOver { Delivered, Owner, Secondary }

    internal static HandOver HandOverOrClaim(
        Queue<string> messages,
        Func<string, bool> send,
        Func<bool> claim,
        Func<TimeSpan> clock,
        Action<TimeSpan> sleep)
    {
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            if (send(messages.Peek()))
                return HandOver.Delivered;
            sleep(TimeSpan.FromMilliseconds(100));
        }

        return HandOver.Owner;
    }

    /// <summary>
    /// What <c>--new-instance</c> does about the slot. It never hands its launch to the
    /// running instance — the user asked for a window of their own — but it no longer skips
    /// the slot either. It claims it the same way an ordinary launch does:
    /// <list type="bullet">
    /// <item>Slot free: no other instance is running, so this launch is an ordinary one. It
    /// restores, persists and owns the slot, and later launches hand their work to it.</item>
    /// <item>Slot held: another instance owns the saved session, so this process runs as a
    /// secondary (<see cref="SingleInstance.IsSecondaryInstance"/>) and leaves that session
    /// alone. Before this, it restored the owner's list into a second window, and the two
    /// windows then wrote, dropped and swept the same scratch buffers.</item>
    /// </list>
    /// Split from <see cref="Main"/> so the decision can be tested with a mutex name of the
    /// test's own; the harness cannot start a second app process to hold the real one.
    ///
    /// <para>Where the slot cannot be used at all, <see cref="TryBecomeSingleInstanceOwner"/>
    /// answers true so that the launch still runs, and this launch then acts as an owner: it
    /// restores the saved session even if another instance is running. That is how every
    /// <c>--new-instance</c> launch behaved before, and it only happens where the slot
    /// itself fails.</para>
    /// </summary>
    internal static void ClaimSlotForNewInstance(
        string mutexName = SingleInstance.MutexName, string? folder = null) =>
        SingleInstance.IsSecondaryInstance = !TryBecomeSingleInstanceOwner(mutexName, folder);

    /// <summary>
    /// Tries to claim the single-instance slot (#489). True means this process is the
    /// owner and should run; false means another instance holds the slot and this launch
    /// should hand its work over instead (or, for <c>--new-instance</c>, run as a secondary).
    /// </summary>
    private static bool TryBecomeSingleInstanceOwner(
        string mutexName = SingleInstance.MutexName, string? folder = null)
    {
        bool owner;
        try
        {
            var slot = SingleInstance.TryClaimSlot(mutexName, folder);
            if (slot != null)
                _singleInstanceSlot = slot;
            owner = slot != null;
        }
        catch (Exception ex)
        {
            /* The slot cannot be used — on Windows an ACL mismatch on the mutex name or a
               restrictive sandbox, elsewhere a run folder that is not this user's own (see
               SingleInstance.UserFolder), a lock file that cannot be opened, a file system that
               refuses the lock, or file locking turned off. Claiming ownership is the conservative
               answer: this instance runs fully, which is exactly the pre-#489 behavior for every
               launch.

               Said out loud rather than swallowed, because the degradation is otherwise
               invisible: if this fires on every launch, single-instancing has quietly
               no-oped and #489's settings clobber is back with no symptom pointing here.
               stderr is the right channel — a Windows GUI launch has no console and loses
               it harmlessly, while the Unix platforms this is most likely to fire on are
               exactly where launching from a terminal is common. A unit test exercises
               the slot per platform in CI so that one that throws fails loudly there
               first. */
            Console.Error.WriteLine(
                $"PerformanceStudio: single-instance detection unavailable ({ex.GetType().Name}); running as a full instance. {ex.Message}");
            return true;
        }

        /* The slot can work where the pipe cannot: a long settings path puts the socket under /tmp
           (see SingleInstance.PipeAddress), and that folder may not be usable. A second launch then
           cannot hand its work over and runs fully, so say why. */
        try
        {
            SingleInstance.PipeAddress(SingleInstance.PipeName, folder);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"PerformanceStudio: cannot hand work between instances ({ex.GetType().Name}). {ex.Message}");
        }

        return owner;
    }

    /// <summary>
    /// Tries to hand one line — a file path, or the activation sentinel — to an
    /// already-running instance over its named pipe. Returns true only if the line was
    /// actually delivered; the caller decides what a failed delivery costs.
    ///
    /// <para>When <paramref name="slotIsHeld"/>, each attempt off Windows tries this build's
    /// address and then the one of v1.34.0 and older, since one of those may be the holder.</para>
    /// </summary>
    internal static bool TrySendToRunningInstance(
        string message,
        int maxAttempts,
        bool slotIsHeld = false,
        string pipeName = SingleInstance.PipeName,
        string? folder = null)
    {
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (attempt > 1)
            {
                // Between attempts only: the owner is presumably mid-boot, so give its
                // pipe server a beat to come up rather than burning connects back-to-back.
                Thread.Sleep(100);
            }

            if (TrySend(() => SingleInstance.CreatePipeClient(pipeName, folder), message))
                return true;

            // Windows has one address for both.
            if (slotIsHeld && !OperatingSystem.IsWindows() &&
                TrySend(() => SingleInstance.CreateReleasedBuildClient(pipeName), message))
                return true;
        }

        return false;
    }

    private static bool TrySend(Func<NamedPipeClientStream> createClient, string message)
    {
        try
        {
            using var client = createClient();
            // 500ms per address: a running instance's listener is idle and connects
            // immediately, while Connect burns the full timeout when nothing is
            // listening — so the single-attempt probe on a with-file launch adds at
            // most the same half second it always has, and the 4-attempt retry path
            // totals roughly the ~2s boot grace it exists for (about twice that off
            // Windows, where it tries two addresses).
            client.Connect(500);
            using var writer = new StreamWriter(client);
            writer.WriteLine(message);
            writer.Flush();
            return true;
        }
        catch
        {
            // Not listening yet, the single server slot was mid-conversation with
            // another client, or the pipe belongs to another user — the caller retries
            // if its budget allows, otherwise reports undelivered.
            return false;
        }
    }
}
