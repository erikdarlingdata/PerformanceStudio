using Avalonia;
using System;
using System.Collections.Generic;
using System.Diagnostics;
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

        /* #489: one window owns the saved session. Each instance keeps its own snapshot of the
           settings and Save writes only what its process changed, but the open tabs are one
           list, and two owners would write it over each other. A launch that finds one running
           therefore hands it its files, or a bare "surface yourself", and exits. --new-instance
           asks for a window of its own, and runs as a secondary when another instance holds the
           slot, see ClaimSlotForNewInstance. */
        var newInstanceRequested = SingleInstance.NewInstanceRequested(args);
        SingleInstance.StartupArguments = Environment.GetCommandLineArgs();

        // The flag is a launcher directive, not a file: strip it so nothing downstream can
        // mistake it for a path ("PerformanceStudio.exe --new-instance file.sqlplan" must
        // still open the file). MainWindow re-reads the raw argv and scrubs it again itself.
        var effectiveArgs = SingleInstance.StripNewInstanceFlag(args);

        if (!newInstanceRequested)
        {
            var clock = Stopwatch.StartNew();
            var run = HandOverOrRun(
                effectiveArgs,
                Environment.GetCommandLineArgs()[0],
                message => TrySendToRunningInstance(
                    message, maxAttempts: 1, connectMilliseconds: HandOverConnectMilliseconds),
                message => TrySendToRunningInstance(
                    message, maxAttempts: 1, slotIsHeld: true,
                    connectMilliseconds: HandOverConnectMilliseconds, throwWhenRefused: true),
                () => TryBecomeSingleInstanceOwner(),
                () => clock.Elapsed,
                Thread.Sleep);
            if (!run)
                return;

            NoteUnusablePipe();
        }
        else
        {
            // --new-instance: never handed to a running instance, but it still claims the slot.
            ClaimSlotForNewInstance();
        }

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(effectiveArgs);

        /* The owner's socket folder under /tmp, where it had one, goes with it (#881). While the slot
           is still held, so that no new owner is using it. */
        if (_singleInstanceSlot != null)
            SingleInstance.RemoveShortSocketFolder();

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

    /// <summary>
    /// What a launch without <c>--new-instance</c> does about a running instance. False when that
    /// instance took every file, or took the news of a bare launch, so this one exits. True when
    /// this one opens a window: as the owner, or with
    /// <see cref="SingleInstance.IsSecondaryInstance"/> set. When the other instance took some of
    /// the files, <see cref="SingleInstance.StartupArguments"/> is set to the rest. Split from
    /// <see cref="Main"/> so that it can be tested.
    /// </summary>
    /// <param name="args">The arguments, without <c>--new-instance</c>.</param>
    /// <param name="program">The first entry of the command line, which names the program.</param>
    /// <param name="probe">Sends one file before the slot is claimed.</param>
    /// <param name="send">Sends one line to the instance that holds the slot.</param>
    /// <param name="claim">Tries to take the slot.</param>
    /// <param name="clock">The time, for <see cref="HandOverOrClaim"/>.</param>
    /// <param name="sleep">The pause, for <see cref="HandOverOrClaim"/>.</param>
    internal static bool HandOverOrRun(
        string[] args,
        string program,
        Func<string, bool> probe,
        Func<string, bool> send,
        Func<bool> claim,
        Func<TimeSpan> clock,
        Action<TimeSpan> sleep)
    {
        // Resolved here, once: the running instance checks each path against its own working directory.
        var files = SingleInstance.FileArguments(args);
        var pending = new Queue<string>(files);

        /* The pipe before the mutex: a running build from before the mutex answers its pipe
           and holds no mutex, so a mutex-first launch would open a second window beside it.
           A bare launch cannot do this, because such a build drops the sentinel while the
           send still succeeds, and the launch would exit having shown nothing. */
        while (pending.Count > 0 && probe(pending.Peek()))
            pending.Dequeue();

        if (files.Count > 0 && pending.Count == 0)
            return false;

        if (!claim())
        {
            // The owner may still be starting, or on its way out.
            if (files.Count == 0)
                pending.Enqueue(SingleInstance.ActivateSentinel);

            var outcome = HandOverOrClaim(pending, send, claim, clock, sleep);
            if (outcome == HandOver.Delivered)
                return false;

            SingleInstance.IsSecondaryInstance = outcome == HandOver.Secondary;
        }

        // The files the other instance took are not opened here as well.
        if (pending.Count < files.Count)
            SingleInstance.StartupArguments = [program, .. pending];

        return true;
    }

    /// <summary>
    /// How long a launch that finds the slot held goes on with nothing taken. It has to outlast
    /// a cold start of the owner, whose pipe opens with its window.
    /// </summary>
    private static readonly TimeSpan HandOverLimit = TimeSpan.FromSeconds(20);

    /* A pass of the hand-over loop connects to two addresses and then takes this pause: about
       0.5 s. */
    private static readonly TimeSpan HandOverPause = TimeSpan.FromMilliseconds(100);

    // A connect that finds no pipe lasts this long, so it is short: a launch with no instance to
    // find starts soon, and in the hand-over loop a freed slot is noticed soon.
    private const int HandOverConnectMilliseconds = 200;

    /// <summary>How a launch that found the slot held ended.</summary>
    internal enum HandOver
    {
        /// <summary>The running instance took every message, so this launch exits.</summary>
        Delivered,

        /// <summary>The slot came free and this launch holds it.</summary>
        Owner,

        /// <summary>The slot stayed held, so this launch runs as a secondary.</summary>
        Secondary,
    }

    /// <summary>
    /// Sends <paramref name="messages"/> to the instance that holds the slot, in order, and tries
    /// to claim the slot between tries, until they are all sent, the slot is this process's, or
    /// <see cref="HandOverLimit"/> passes with nothing sent. A message that was sent is removed,
    /// so what is left is for this process to open.
    ///
    /// <para>A send that throws <see cref="UnauthorizedAccessException"/> ends the wait: the pipe
    /// is another user's or runs with other rights, and later tries would get the same answer. So
    /// does <see cref="SingleInstance.NoPipeAddressException"/>.</para>
    /// </summary>
    internal static HandOver HandOverOrClaim(
        Queue<string> messages,
        Func<string, bool> send,
        Func<bool> claim,
        Func<TimeSpan> clock,
        Action<TimeSpan> sleep)
    {
        var lastProgress = clock();
        while (true)
        {
            var refused = false;
            try
            {
                while (messages.Count > 0 && send(messages.Peek()))
                {
                    messages.Dequeue();
                    lastProgress = clock();
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SingleInstance.NoPipeAddressException)
            {
                refused = true;
            }

            if (messages.Count == 0)
                return HandOver.Delivered;

            if (claim())
                return HandOver.Owner;

            if (refused || clock() - lastProgress >= HandOverLimit)
                return HandOver.Secondary;

            sleep(HandOverPause);
        }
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
        string mutexName = SingleInstance.MutexName, string? folder = null)
    {
        SingleInstance.IsSecondaryInstance = !TryBecomeSingleInstanceOwner(mutexName, folder);
        NoteUnusablePipe(folder);
    }

    /// <summary>
    /// Says so where the pipe has no address that can be used, so that no file can be handed to or
    /// by this launch: a long settings path puts the socket under /tmp (see
    /// <see cref="SingleInstance.PipeAddress"/>), and that folder may be a link or another user's.
    /// On stderr, and in the window, because a launch from a desktop has no console (#881). Called
    /// once by each launch that opens a window.
    /// </summary>
    internal static void NoteUnusablePipe(string? folder = null)
    {
        if (SingleInstance.PipeAddressError(SingleInstance.PipeName, folder) is not { } error)
            return;

        Console.Error.WriteLine(
            $"PerformanceStudio: cannot hand work between instances ({error.GetType().Name}). {error.Message}");
        SingleInstance.PipeNotice =
            "Performance Studio cannot pass a file from a new launch to a window that is open, " +
            "so each new launch opens another window.\n\n" + error.Message;
    }

    /// <summary>
    /// Tries to claim the single-instance slot (#489). True means this process is the
    /// owner and should run; false means another instance holds the slot and this launch
    /// should hand its work over instead (or, for <c>--new-instance</c>, run as a secondary).
    /// </summary>
    internal static bool TryBecomeSingleInstanceOwner(
        string mutexName = SingleInstance.MutexName, string? folder = null)
    {
        try
        {
            var slot = SingleInstance.TryClaimSlot(mutexName, folder);
            if (slot != null)
                _singleInstanceSlot = slot;
            return slot != null;
        }
        catch (Exception ex)
        {
            /* The slot cannot be used — on Windows a restrictive sandbox (a mutex this process may
               not open counts as held, see SingleInstance.TryClaimSlot), elsewhere a run folder that is not this user's own (see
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
    }

    /// <summary>
    /// Tries to hand one line — a file path, or the activation sentinel — to an
    /// already-running instance over its named pipe. Returns true only if the line was
    /// actually delivered; the caller decides what a failed delivery costs.
    ///
    /// <para>Each attempt tries this build's address. When <paramref name="slotIsHeld"/>, it then
    /// tries the one of the released builds, since one of those may be the holder. On Windows it
    /// does so for a free slot too, but only for a pipe that is there at once: the builds from
    /// before the slot hold none. A released build in another Windows session gets nothing.</para>
    ///
    /// <para><paramref name="throwWhenRefused"/> throws for what later tries cannot change: the
    /// <see cref="UnauthorizedAccessException"/> of a pipe with another owner, on Windows, where one
    /// of two copies runs elevated and the other does not, and
    /// <see cref="SingleInstance.NoPipeAddressException"/> where this process cannot make the pipe's
    /// address and no released build took the line either.</para>
    /// </summary>
    /// <param name="message">The line to send.</param>
    /// <param name="maxAttempts">How many times to try, 100 ms apart.</param>
    /// <param name="slotIsHeld">Whether another instance is known to run, see above.</param>
    /// <param name="pipeName">The pipe's name, the app's own unless a test gives another.</param>
    /// <param name="folder">The socket's folder off Windows, see <see cref="SingleInstance.PipeAddress"/>.</param>
    /// <param name="connectMilliseconds">
    /// How long one connect waits for a listener. A connect to a pipe that nobody serves lasts that long.
    /// </param>
    /// <param name="throwWhenRefused">Whether to throw for what later tries cannot change, see above.</param>
    /// <param name="windowsSession">The desktop session a released build must be in, this process's own when null.</param>
    internal static bool TrySendToRunningInstance(
        string message,
        int maxAttempts,
        bool slotIsHeld = false,
        string pipeName = SingleInstance.PipeName,
        string? folder = null,
        int connectMilliseconds = 500,
        bool throwWhenRefused = false,
        int? windowsSession = null)
    {
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (attempt > 1)
            {
                // Between attempts only: the owner is presumably mid-boot, so give its
                // pipe server a beat to come up rather than burning connects back-to-back.
                Thread.Sleep(100);
            }

            if (TrySend(() => SingleInstance.CreatePipeClient(pipeName, folder), message, connectMilliseconds,
                    throwWhenRefused && OperatingSystem.IsWindows()))
                return true;

            /* A refusal here never throws: the bare name can be another user's, or belong to
               another session, and then it says nothing about who holds this session's slot. */
            if (OperatingSystem.IsWindows())
            {
                var session = windowsSession ?? SingleInstance.WindowsSessionId;
                if (TrySend(() => SingleInstance.CreateReleasedBuildClient(pipeName), message,
                        slotIsHeld ? connectMilliseconds : 0,
                        accept: client => SingleInstance.ServerIsInSession(client, session)))
                    return true;
            }
            else if (slotIsHeld &&
                TrySend(() => SingleInstance.CreateReleasedBuildClient(pipeName), message, connectMilliseconds))
            {
                return true;
            }
        }

        if (throwWhenRefused && SingleInstance.PipeAddressError(pipeName, folder) is { } error)
            throw new SingleInstance.NoPipeAddressException(error);

        return false;
    }

    private static bool TrySend(
        Func<NamedPipeClientStream> createClient, string message, int connectMilliseconds,
        bool throwWhenRefused = false, Func<NamedPipeClientStream, bool>? accept = null)
    {
        try
        {
            using var client = createClient();
            // A listening instance connects at once. With no listener, Connect uses the whole timeout.
            client.Connect(connectMilliseconds);
            if (accept?.Invoke(client) == false)
                return false;
            using var writer = new StreamWriter(client);
            writer.WriteLine(message);
            writer.Flush();
            return true;
        }
        catch (Exception ex) when (!throwWhenRefused || ex is not UnauthorizedAccessException)
        {
            // Not listening yet, the single server slot was mid-conversation with
            // another client, or the pipe belongs to another user — the caller retries
            // if its budget allows, otherwise reports undelivered.
            return false;
        }
    }
}
