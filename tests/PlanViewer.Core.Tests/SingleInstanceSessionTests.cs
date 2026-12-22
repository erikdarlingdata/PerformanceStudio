using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PlanViewer.App;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #836: off Windows, .NET scopes a named mutex to the shell session unless it is told otherwise,
/// so a start from the desktop menu and a start from a terminal both believed they were first. One
/// process cannot show that, so each test here runs the test assembly a second time, in a session
/// of its own (<c>setsid</c>), where it runs only <see cref="RunsAsTheSecondProcess"/>. Linux only:
/// macOS has no <c>setsid</c> command and no CI leg, and Windows sessions cannot be made this way.
/// </summary>
[Collection("SettingsFileStore serial")]
public class SingleInstanceSessionTests
{
    private const string RoleVariable = "PS_SECOND_PROCESS_ROLE";
    private const string NameVariable = "PS_SECOND_PROCESS_NAME";
    private const string ReportVariable = "PS_SECOND_PROCESS_REPORT";

    private const string HoldRole = "hold";
    private const string SendRole = "send";

    /// <summary>The reason for the rest of this class: what a name with no prefix does here.</summary>
    [Fact]
    public void AnUnprefixedMutexIsNotSeenFromAnotherSession()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var name = UniqueMutexName();
        using var other = SecondProcess.Start(HoldRole, name);
        var report = other.ReadReport();

        using var mine = new Mutex(initiallyOwned: false, name + "_plain", out var createdNew);

        Assert.True(createdNew, $"session {CurrentSession()} saw the plain mutex. Other process: {report}");
    }

    [Fact]
    public void ASlotHeldInAnotherSessionIsSeenAndIsFreeAgainAfterACrash()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var name = UniqueMutexName();
        using var other = SecondProcess.Start(HoldRole, name);
        var report = other.ReadReport();
        Assert.Contains("secondary=False", report);

        try
        {
            PlanViewer.App.Program.ClaimSlotForNewInstance(name);
            Assert.True(
                SingleInstance.IsSecondaryInstance,
                $"session {CurrentSession()} did not see the slot. Other process: {report}");

            other.Kill(); // SIGKILL: nothing in that process gets to release or delete anything

            PlanViewer.App.Program.ClaimSlotForNewInstance(name);
            Assert.False(SingleInstance.IsSecondaryInstance, "the killed owner still holds the slot");
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
        }
    }

    [Fact]
    public async Task ALineSentFromAnotherSessionWithItsOwnTempFolderArrives()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var cancellationToken = TestContext.Current.CancellationToken;
        var pipeName = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
        var otherTemp = Directory.CreateTempSubdirectory("ps-other-temp-");

        try
        {
            using var server = SingleInstance.CreatePipeServer(pipeName);
            var received = ReceiveOneLineAsync(server, cancellationToken);

            using var other = SecondProcess.Start(SendRole, pipeName, ("TMPDIR", otherTemp.FullName));
            var report = other.ReadReport();

            Assert.True(report.Contains("sent=True"), report);
            Assert.Equal(
                SingleInstance.ActivateSentinel,
                await received.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
        }
        finally
        {
            otherTemp.Delete(recursive: true);
        }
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
        var own = Directory.CreateTempSubdirectory("ps-own-");

        try
        {
            using var other = SecondProcess.Start(
                HoldRole, name, ("XDG_RUNTIME_DIR", own.FullName), ("TMPDIR", own.FullName));
            var report = other.ReadReport();
            Assert.Contains("secondary=False", report);

            PlanViewer.App.Program.ClaimSlotForNewInstance(name);
            Assert.True(
                SingleInstance.IsSecondaryInstance,
                $"session {CurrentSession()} did not see the slot. Other process: {report}");
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
            own.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProbeWhatTheMutexConstructorDoesWithAFolderItCannotUse()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs setsid");
        var asFile = Directory.CreateTempSubdirectory("ps-probe-");
        var noAccess = Directory.CreateTempSubdirectory("ps-probe-");
        File.WriteAllText(Path.Combine(asFile.FullName, ".dotnet"), "");
        Directory.CreateDirectory(Path.Combine(noAccess.FullName, ".dotnet"), UnixFileMode.None);
        var reports = new StringBuilder();

        foreach (var folder in new[] { asFile, noAccess })
        {
            using var other = SecondProcess.Start("probe", UniqueMutexName(), ("XDG_RUNTIME_DIR", folder.FullName));
            reports.AppendLine(other.ReadReport());
        }

        Assert.Fail(reports.ToString());
    }

    /// <summary>The other end of the tests above. Skipped unless one of them started this process.</summary>
    [Fact]
    public void RunsAsTheSecondProcess()
    {
        var role = Environment.GetEnvironmentVariable(RoleVariable);
        Assert.SkipWhen(role is null, "only the other tests in this class run this");

        var name = Environment.GetEnvironmentVariable(NameVariable)!;
        var reportPath = Environment.GetEnvironmentVariable(ReportVariable)!;

        if (role == "probe")
        {
            var results = new StringBuilder($"runtime={Environment.Version}");
            for (var launch = 1; launch <= 2; launch++)
            {
                try
                {
                    var mutex = SingleInstance.CreateSlotMutex(name, out var createdNew);
                    results.Append($" launch{launch}: createdNew={createdNew}");
                }
                catch (Exception ex)
                {
                    results.Append($" launch{launch}: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Report(reportPath, results.ToString());
            return;
        }

        if (role == HoldRole)
        {
            using var plain = new Mutex(initiallyOwned: true, name + "_plain", out _);
            PlanViewer.App.Program.ClaimSlotForNewInstance(name);
            Report(reportPath, $"session={CurrentSession()} secondary={SingleInstance.IsSecondaryInstance}");

            // Holds both until the test kills this process. The limit is for a test that dies first.
            Thread.Sleep(TimeSpan.FromSeconds(60));
            return;
        }

        try
        {
            using var client = SingleInstance.CreatePipeClient(name);
            client.Connect(5000);
            using var writer = new StreamWriter(client);
            writer.WriteLine(SingleInstance.ActivateSentinel);
            writer.Flush();
            Report(reportPath, $"session={CurrentSession()} temp={Path.GetTempPath()} sent=True");
        }
        catch (Exception ex)
        {
            Report(reportPath, $"session={CurrentSession()} temp={Path.GetTempPath()} sent=False {ex.GetType().Name}");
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
        private readonly StringBuilder _output = new();

        private SecondProcess(ProcessStartInfo start, string reportPath)
        {
            _reportPath = reportPath;
            _process = new Process { StartInfo = start };
            _process.OutputDataReceived += (_, e) => Collect(e.Data);
            _process.ErrorDataReceived += (_, e) => Collect(e.Data);
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public static SecondProcess Start(string role, string name, params (string Name, string Value)[] environment)
        {
            var reportPath = Path.Combine(Path.GetTempPath(), $"ps-second-{Guid.NewGuid():N}");
            var dotnet = Path.GetFullPath(
                Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));

            var start = new ProcessStartInfo("setsid")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            string[] arguments =
            [
                "--wait", dotnet, typeof(SingleInstanceSessionTests).Assembly.Location,
                "-method", $"{typeof(SingleInstanceSessionTests).FullName}.{nameof(RunsAsTheSecondProcess)}",
            ];
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            start.Environment[RoleVariable] = role;
            start.Environment[NameVariable] = name;
            start.Environment[ReportVariable] = reportPath;
            foreach (var (variable, value) in environment)
                start.Environment[variable] = value;

            return new SecondProcess(start, reportPath);
        }

        public string ReadReport()
        {
            var clock = Stopwatch.StartNew();
            while (!File.Exists(_reportPath))
            {
                if (_process.HasExited || clock.Elapsed > TimeSpan.FromSeconds(60))
                {
                    lock (_output)
                        Assert.Fail($"the second process reported nothing. Its output:\n{_output}");
                }

                Thread.Sleep(50);
            }

            return File.ReadAllText(_reportPath);
        }

        public void Kill()
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        public void Dispose()
        {
            Kill();
            _process.Dispose();
            File.Delete(_reportPath);
        }

        private void Collect(string? line)
        {
            lock (_output)
                _output.AppendLine(line);
        }
    }
}
