using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PlanViewer.App;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #836: off Windows, a start from the desktop menu and a start from a terminal are in different
/// shell sessions, and both believed they were first. One
/// process cannot show that, so these tests run the test assembly a second time, mostly in a session
/// of its own (<c>setsid</c>), where it runs only <see cref="RunsAsTheSecondProcess"/>. Linux only:
/// macOS has no <c>setsid</c> command and no CI leg, and Windows sessions cannot be made this way.
///
/// <para>The second process uses the app's real default folder. It gets an <c>XDG_DATA_HOME</c> of
/// the test's own, which does not exist yet, so nothing goes near the real settings folder.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class SingleInstanceSessionTests
{
    private const string RoleVariable = "PS_SECOND_PROCESS_ROLE";
    private const string NameVariable = "PS_SECOND_PROCESS_NAME";
    private const string ReportVariable = "PS_SECOND_PROCESS_REPORT";

    private const string HoldRole = "hold";
    private const string SendRole = "send";
    private const string ServeRole = "serve";
    private const string ReleasedBuildRole = "released-build";
    private const string ShareLockRole = "share-lock";

    [Fact]
    public void ASlotHeldInAnotherSessionIsSeenAndIsFreeAgainAfterACrash()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var name = UniqueMutexName();
        using var own = new OwnFolder();
        // .NET's own files for the mutex of a killed process go there too.
        using var other = SecondProcess.Start(HoldRole, name, own, environment: [("XDG_RUNTIME_DIR", own.Path)]);
        var report = other.ReadReport();
        Assert.Contains("secondary=False", report);
        AssertFromAnotherSession(report);

        try
        {
            PlanViewer.App.Program.ClaimSlotForNewInstance(name, DefaultFolderOf(own));
            Assert.True(
                SingleInstance.IsSecondaryInstance,
                $"session {CurrentSession()} did not see the slot. Other process: {report}");

            other.Kill(); // SIGKILL: nothing in that process gets to release or delete anything

            PlanViewer.App.Program.ClaimSlotForNewInstance(name, DefaultFolderOf(own));
            Assert.False(SingleInstance.IsSecondaryInstance, "the killed owner still holds the slot");
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
        }
    }

    [Theory]
    [InlineData("TMPDIR", false)]
    [InlineData("XDG_RUNTIME_DIR", false)]
    [InlineData("TMPDIR", true)]
    [InlineData("XDG_RUNTIME_DIR", true)]
    public async Task ALineSentFromAnotherSessionWithItsOwnFolderVariableArrives(string variable, bool longPath)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var cancellationToken = TestContext.Current.CancellationToken;
        using var own = new OwnFolder();
        using var others = new OwnFolder();

        // A settings path too long for a socket puts the socket under /tmp, by the same rule at both ends.
        var dataHome = longPath ? Path.Combine(own.Path, new string('x', 100)) : DataHomeOf(own);
        var folder = Path.Combine(dataHome, "PerformanceStudio", "run");
        using var cleanup = longPath ? new ShortFolderCleanup(folder) : null;

        using var server = SingleInstance.CreatePipeServer(folder: folder);
        var received = ReceiveOneLineAsync(server, cancellationToken);

        using var other = SecondProcess.Start(
            SendRole, "unused", own, environment: [(variable, others.Path), ("XDG_DATA_HOME", dataHome)]);
        var report = other.ReadReport();

        Assert.True(report.Contains("sent=True"), report);
        AssertFromAnotherSession(report);
        Assert.Equal(
            SingleInstance.ActivateSentinel,
            await received.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }

    /// <summary>
    /// A desktop login sets <c>XDG_RUNTIME_DIR</c>, a cron job does not, and <c>TMPDIR</c> can differ
    /// too. The slot has to be the same one for all of them.
    /// </summary>
    [Fact]
    public void ASlotHeldByAProcessWithItsOwnRuntimeAndTempFoldersIsSeen()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var name = UniqueMutexName();
        using var own = new OwnFolder();

        try
        {
            using var other = SecondProcess.Start(
                HoldRole, name, own, environment: [("XDG_RUNTIME_DIR", own.Path), ("TMPDIR", own.Path)]);
            var report = other.ReadReport();
            Assert.Contains("secondary=False", report);

            PlanViewer.App.Program.ClaimSlotForNewInstance(name, DefaultFolderOf(own));
            Assert.True(
                SingleInstance.IsSecondaryInstance,
                $"session {CurrentSession()} did not see the slot. Other process: {report}");
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
        }
    }

    [Fact]
    public async Task APipeOwnerThatWasKilledLeavesItsSocketAndTheNextServerBindsAnyway()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var cancellationToken = TestContext.Current.CancellationToken;
        using var own = new OwnFolder();
        var folder = DefaultFolderOf(own);

        using var other = SecondProcess.Start(ServeRole, "unused", own);
        other.ReadReport();
        other.Kill(); // SIGKILL: the socket file is not removed

        var socket = SingleInstance.PipeAddress(SingleInstance.PipeName, folder);
        Assert.True(File.Exists(socket), "the killed owner was to leave its socket behind");

        using var server = SingleInstance.CreatePipeServer(folder: folder);
        var received = ReceiveOneLineAsync(server, cancellationToken);
        using (var client = SingleInstance.CreatePipeClient(folder: folder))
        {
            await client.ConnectAsync(5000, cancellationToken);
            using var writer = new StreamWriter(client);
            await writer.WriteLineAsync(SingleInstance.ActivateSentinel);
        }

        Assert.Equal(
            SingleInstance.ActivateSentinel,
            await received.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }

    /// <summary>
    /// The update case: v1.34.0 holds the plain mutex and serves the bare pipe name. It runs in
    /// this test's own session, which is where its mutex can be seen.
    /// </summary>
    [Fact]
    public void ARunningReleasedBuildKeepsTheSlotAndGetsTheLineAtItsOwnAddress()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs a second process");
        var mutexName = UniqueMutexName();
        // Not the real name: a running Studio on this machine must not get the line.
        var pipeName = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
        using var own = new OwnFolder();
        using var other = SecondProcess.Start(
            ReleasedBuildRole, $"{mutexName} {pipeName}", own, newSession: false);
        Assert.Contains("mutexCreated=True", other.ReadReport());

        try
        {
            PlanViewer.App.Program.ClaimSlotForNewInstance(mutexName, own.Path);
            Assert.True(SingleInstance.IsSecondaryInstance, "the released build's mutex was not seen");
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
        }

        Assert.True(PlanViewer.App.Program.TrySendToRunningInstance(
            SingleInstance.ActivateSentinel, maxAttempts: 4, slotIsHeld: true, pipeName, own.Path));
        Assert.Equal($"received={SingleInstance.ActivateSentinel}", other.ReadReport(".line"));
    }

    /// <summary>
    /// The real lock call, against a lock that another process shares. Another process, because on
    /// a network file system the locks of one process never conflict (#881).
    /// </summary>
    [Fact]
    public void OffWindowsTheLockCallSaysWouldBlockWhileAnotherProcessHoldsTheFile()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no flock");
        using var own = new OwnFolder();
        var path = Path.Combine(own.Path, "lock");
        using var other = SecondProcess.Start(ShareLockRole, path, own, newSession: false);
        other.ReadReport();

        // Opened shared, as the other process opened it: only an exclusive lock conflicts with that.
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Assert.Equal(OperatingSystem.IsLinux() ? 11 : 35, SingleInstance.TakeLock(file.SafeFileHandle));

        // Alone on the file it gets the lock, and asking again for a lock it holds changes nothing.
        other.Kill();
        Assert.Equal(0, SingleInstance.TakeLock(file.SafeFileHandle));
        Assert.Equal(0, SingleInstance.TakeLock(file.SafeFileHandle));
    }

    /* ---- Where a part cannot be used ------------------------------------------------ */

    [Theory]
    [InlineData("1", null, true)]
    [InlineData("TRUE", null, true)]
    [InlineData(null, true, true)]
    [InlineData("yes", true, true)]
    [InlineData("0", true, false)]
    [InlineData("false", true, false)]
    [InlineData(null, false, false)]
    public void FileLockingIsReadAsDotNetReadsIt(string? variable, bool? appContextSwitch, bool disabled)
    {
        using var setting = new FileLockingSetting(variable, appContextSwitch ?? false);

        Assert.Equal(disabled, SingleInstance.FileLockingDisabled());
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData(null, true)]
    public void OffWindowsWithFileLockingTurnedOffTheLaunchSaysSoAndRunsFully(string? variable, bool appContextSwitch)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no lock file");
        var name = UniqueMutexName();
        using var own = new OwnFolder();
        using var setting = new FileLockingSetting(variable, appContextSwitch);

        var refused = Assert.Throws<IOException>(() => SingleInstance.TryClaimSlot(name, own.Path));
        Assert.Contains("file locking is turned off", refused.Message);

        var said = StderrOf(() => PlanViewer.App.Program.ClaimSlotForNewInstance(name, own.Path));
        Assert.False(SingleInstance.IsSecondaryInstance);
        Assert.Contains("file locking is turned off", said);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void OffWindowsAShortFolderThatCannotBeUsedIsSaidAtTheLaunch()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket path");
        var name = UniqueMutexName();
        using var own = new OwnFolder();
        var folder = Path.Combine(own.Path, new string('x', 100), "run");
        using var cleanup = new ShortFolderCleanup(folder);
        var shortFolder = SingleInstance.ShortSocketFolder(folder);
        Directory.CreateDirectory(
            Path.GetDirectoryName(shortFolder)!,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // A link is never used, whatever it points to.
        File.CreateSymbolicLink(shortFolder, own.Path);
        using var runningOwner = SingleInstance.TryClaimSlot(name, folder);
        Assert.NotNull(runningOwner);

        try
        {
            var said = StderrOf(() => PlanViewer.App.Program.ClaimSlotForNewInstance(name, folder));

            Assert.True(SingleInstance.IsSecondaryInstance, "the lock does not depend on the socket");
            Assert.Contains("cannot hand work between instances", said);
            Assert.Contains(shortFolder, said);
            Assert.Contains(shortFolder, SingleInstance.PipeNotice);
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
            SingleInstance.PipeNotice = null;
        }

        // A claim that fails says nothing: the hand-over loop makes one a few times a second (#930).
        Assert.Empty(StderrOf(() => Assert.False(
            PlanViewer.App.Program.TryBecomeSingleInstanceOwner(name, folder))));

        // With no address there is no later try to wait for, when the caller asks to be told.
        Assert.False(PlanViewer.App.Program.TrySendToRunningInstance("line", maxAttempts: 1, folder: folder));
        Assert.Throws<SingleInstance.NoPipeAddressException>(
            () => PlanViewer.App.Program.TrySendToRunningInstance(
                "line", maxAttempts: 1, folder: folder, throwWhenRefused: true));
    }

    /// <summary>
    /// Sets both ways of turning .NET's file locking off, and puts them back. .NET itself reads them
    /// once, before this, so file locks in this process stay as they were.
    /// </summary>
    private sealed class FileLockingSetting : IDisposable
    {
        private const string Variable = "DOTNET_SYSTEM_IO_DISABLEFILELOCKING";
        private const string Switch = "System.IO.DisableFileLocking";

        private readonly string? _variable = Environment.GetEnvironmentVariable(Variable);
        private readonly bool _switch = AppContext.TryGetSwitch(Switch, out var on) && on;

        public FileLockingSetting(string? variable, bool appContextSwitch)
        {
            // Makes .NET read its own setting now, if nothing has opened a file yet.
            using (File.OpenRead(typeof(FileLockingSetting).Assembly.Location))
            {
            }

            Environment.SetEnvironmentVariable(Variable, variable);
            AppContext.SetSwitch(Switch, appContextSwitch);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(Variable, _variable);
            AppContext.SetSwitch(Switch, _switch);
        }
    }

    private static string StderrOf(Action action)
    {
        var realError = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            action();
        }
        finally
        {
            Console.SetError(realError);
        }

        return captured.ToString();
    }

    /// <summary>The other end of the tests above. Skipped unless one of them started this process.</summary>
    [Fact]
    public void RunsAsTheSecondProcess()
    {
        var role = Environment.GetEnvironmentVariable(RoleVariable);
        Assert.SkipWhen(role is null, "only the other tests in this class run this");

        var name = Environment.GetEnvironmentVariable(NameVariable)!;
        var reportPath = Environment.GetEnvironmentVariable(ReportVariable)!;

        if (role == ShareLockRole)
        {
            // The name is the file's path here.
            using var shared = new FileStream(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            Report(reportPath, "holding");

            // Holds its lock until the test kills this process.
            Thread.Sleep(TimeSpan.FromSeconds(60));
            return;
        }

        // The harness gave this process a settings folder of its own. These roles need the app's
        // default one instead, which the parent moved by XDG_DATA_HOME.
        Directory.Delete(HeadlessUi.SettingsRedirectRoot, recursive: true);
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME")!;
        Assert.StartsWith(dataHome, AppSettingsService.DefaultSettingsDirectory);
        AppSettingsService.RedirectStorageForTestHost(AppSettingsService.DefaultSettingsDirectory);

        if (role == ReleasedBuildRole)
        {
            var names = name.Split(' ');
            // What v1.34.0 does: the plain mutex, and a server on the bare pipe name.
            using var mutex = new Mutex(initiallyOwned: true, names[0], out var createdNew);
            using var server = new NamedPipeServerStream(
                names[1], PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            Report(reportPath, $"mutexCreated={createdNew}");

            // Blocking, so the mutex is let go of on the thread that took it. The parent kills this
            // process if no line comes.
            server.WaitForConnection();
            using var reader = new StreamReader(server);
            Report(reportPath + ".line", $"received={reader.ReadLine()}");
            return;
        }

        if (role == ServeRole)
        {
            using var server = SingleInstance.CreatePipeServer();
            Report(reportPath, $"session={CurrentSession()} serving");

            // Holds the pipe until the test kills this process.
            Thread.Sleep(TimeSpan.FromSeconds(60));
            return;
        }

        if (role == HoldRole)
        {
            PlanViewer.App.Program.ClaimSlotForNewInstance(name);
            Report(reportPath, $"session={CurrentSession()} secondary={SingleInstance.IsSecondaryInstance}");

            // Holds the slot until the test kills this process. The limit is for a test that dies first.
            Thread.Sleep(TimeSpan.FromSeconds(60));
            return;
        }

        try
        {
            using var client = SingleInstance.CreatePipeClient();
            client.Connect(5000);
            using var writer = new StreamWriter(client);
            writer.WriteLine(SingleInstance.ActivateSentinel);
            writer.Flush();
            Report(reportPath, $"session={CurrentSession()} sent=True");
        }
        catch (Exception ex)
        {
            Report(reportPath, $"session={CurrentSession()} sent=False {ex.GetType().Name} {ex.Message}");
        }
    }

    private static async Task<string?> ReceiveOneLineAsync(
        NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        await server.WaitForConnectionAsync(cancellationToken);
        using var reader = new StreamReader(server, leaveOpen: true);
        return await reader.ReadLineAsync(cancellationToken);
    }

    private static string UniqueMutexName() =>
        $"{SingleInstance.MutexName}_session_{Guid.NewGuid():N}";

    /// <summary>The data home given to a second process. It is left for that process to create.</summary>
    private static string DataHomeOf(OwnFolder own) => Path.Combine(own.Path, "data");

    /// <summary>Where a second process with that data home keeps its lock file and socket.</summary>
    private static string DefaultFolderOf(OwnFolder own) =>
        Path.Combine(DataHomeOf(own), "PerformanceStudio", "run");

    /// <summary>Without this the tests would pass without ever leaving the session.</summary>
    private static void AssertFromAnotherSession(string report) =>
        Assert.DoesNotContain($"session={CurrentSession()} ", report);

    /// <summary>The session id from <c>/proc/self/stat</c>: the fourth field after the process name.</summary>
    private static string CurrentSession()
    {
        var stat = File.ReadAllText("/proc/self/stat");
        return stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[3];
    }

    private static void Report(string path, string text)
    {
        File.WriteAllText(path + ".part", text);
        File.Move(path + ".part", path);
    }

    private sealed class SecondProcess : IDisposable
    {
        private readonly Process _process;
        private readonly string _reportPath;
        private readonly bool _endsByItself;
        private readonly StringBuilder _output = new();

        private SecondProcess(ProcessStartInfo start, string reportPath, bool endsByItself)
        {
            _endsByItself = endsByItself;
            _reportPath = reportPath;
            _process = new Process { StartInfo = start };
            _process.OutputDataReceived += (_, e) => Collect(e.Data);
            _process.ErrorDataReceived += (_, e) => Collect(e.Data);
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public static SecondProcess Start(
            string role,
            string name,
            OwnFolder own,
            bool newSession = true,
            params (string Name, string Value)[] environment)
        {
            var reportPath = Path.Combine(own.Path, "report");
            var dotnet = Path.GetFullPath(
                Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));

            var start = new ProcessStartInfo(newSession ? "setsid" : dotnet)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            string[] arguments =
            [
                typeof(SingleInstanceSessionTests).Assembly.Location,
                "-method", $"{typeof(SingleInstanceSessionTests).FullName}.{nameof(RunsAsTheSecondProcess)}",
            ];
            if (newSession)
            {
                start.ArgumentList.Add("--wait");
                start.ArgumentList.Add(dotnet);
            }

            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            start.Environment[RoleVariable] = role;
            start.Environment[NameVariable] = name;
            start.Environment[ReportVariable] = reportPath;
            start.Environment["XDG_DATA_HOME"] = DataHomeOf(own);
            foreach (var (variable, value) in environment)
                start.Environment[variable] = value;

            return new SecondProcess(start, reportPath, endsByItself: role is SendRole or ReleasedBuildRole);
        }

        public string ReadReport(string suffix = "")
        {
            var path = _reportPath + suffix;
            var clock = Stopwatch.StartNew();
            while (!File.Exists(path))
            {
                // A process that ended may have written the report just before it did.
                if ((_process.HasExited && !File.Exists(path)) || clock.Elapsed > TimeSpan.FromSeconds(60))
                {
                    lock (_output)
                        Assert.Fail($"the second process reported nothing. Its output:\n{_output}");
                }

                Thread.Sleep(50);
            }

            return File.ReadAllText(path);
        }

        public void Kill()
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        public void Dispose()
        {
            // A role that ends by itself gets to clean up after itself.
            if (!_process.WaitForExit(TimeSpan.FromSeconds(_endsByItself ? 30 : 0)))
                Kill();
            _process.Dispose();
        }

        private void Collect(string? line)
        {
            lock (_output)
                _output.AppendLine(line);
        }
    }
}
