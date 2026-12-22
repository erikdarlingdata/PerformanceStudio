using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #489: two Studio instances each hold a whole-file AppSettings snapshot and Save writes
/// the whole file, so the instance that exits second silently clobbers the other's
/// open_tabs and every other setting. The fix makes a bare second launch hand a
/// "surface yourself" sentinel to the running instance over the existing OpenFile pipe
/// (with-file launches already forwarded), with <c>--new-instance</c> as the deliberate
/// escape hatch.
///
/// <para>The process-level halves — the slot claim in Program.Main and the exit of the
/// non-owning launch — cannot run under this harness, which boots App directly and never
/// enters Main; they are verified by inspection and commented in Program.cs. What CAN be
/// pinned, and is here, are the two seams everything else leans on: the receiver's message
/// grammar (sentinel vs file path vs garbage, including the property that makes the
/// sentinel safe to send to a pre-#489 receiver) and the argv scrubbing that keeps the
/// flag from shadowing a real file argument.</para>
/// </summary>
public class SingleInstanceTests
{
    /* ---- Classify: the receiver's message grammar ---------------------------------- */

    [Fact]
    public void TheActivationSentinelClassifiesAsActivate()
    {
        Assert.Equal(
            SingleInstance.PipeMessage.Activate,
            SingleInstance.Classify(SingleInstance.ActivateSentinel));
    }

    [Fact]
    public void AnExistingFileClassifiesAsOpenFile()
    {
        var path = TempSql("SELECT 1;");
        try
        {
            Assert.Equal(SingleInstance.PipeMessage.OpenFile, SingleInstance.Classify(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A path that stopped existing between send and receive was dropped silently before
    /// #489 and must still be — the receiver has no way to open it and no business
    /// guessing.
    /// </summary>
    [Fact]
    public void AMissingPathClassifiesAsIgnore()
    {
        var missing = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "never_written.sqlplan");
        Assert.Equal(SingleInstance.PipeMessage.Ignore, SingleInstance.Classify(missing));
    }

    [Fact]
    public void BlankLinesClassifyAsIgnore()
    {
        Assert.Equal(SingleInstance.PipeMessage.Ignore, SingleInstance.Classify(null));
        Assert.Equal(SingleInstance.PipeMessage.Ignore, SingleInstance.Classify(string.Empty));
        Assert.Equal(SingleInstance.PipeMessage.Ignore, SingleInstance.Classify("   "));
    }

    /// <summary>
    /// The entire backward-compatibility story of the sentinel, pinned: a pre-#489
    /// receiver's only guard is <c>File.Exists(line)</c>, so the sentinel is safe to send
    /// to an old running build exactly as long as it can never name an existing file.
    ///
    /// <para>Pinned as a STRING property, not with File.Exists — the gate review caught
    /// that a File.Exists assertion is vacuous on the ubuntu CI runner, where ':' is a
    /// legal filename character and the check only proves no such file sits in the test
    /// CWD. What actually guarantees old-Windows-receiver safety is the colon, which
    /// Windows rejects in file names; asserting the characters directly means "tidying"
    /// the token into a path-representable word fails this test on every platform. An old
    /// LINUX receiver next to an adversarially created "::activate::" file remains the
    /// accepted floor (new receivers classify the sentinel before File.Exists, so only
    /// pre-#489 builds are exposed, and only until they restart).</para>
    /// </summary>
    [Fact]
    public void TheSentinelCanNeverBeMistakenForAFileByAnOldWindowsReceiver()
    {
        Assert.Contains(':', SingleInstance.ActivateSentinel);
        Assert.StartsWith("::", SingleInstance.ActivateSentinel, StringComparison.Ordinal);
        Assert.EndsWith("::", SingleInstance.ActivateSentinel, StringComparison.Ordinal);

        /* Belt and braces for the platform where the guarantee lives: on Windows the
           token must actually be rejected by the file-name rules, not just assumed to be. */
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(
                SingleInstance.ActivateSentinel,
                c => Path.GetInvalidFileNameChars().Contains(c));
        }
    }

    /* ---- ResolveFileArgument: the path a running instance is sent ------------------- */

    [Fact]
    public void ResolveFileArgument_MakesARelativePathFullAgainstTheCurrentDirectory()
    {
        var relative = Path.Combine("plans", "plan.sqlplan");

        var resolved = SingleInstance.ResolveFileArgument(relative);

        Assert.Equal(Path.GetFullPath(relative), resolved);
        Assert.True(Path.IsPathFullyQualified(resolved));
    }

    [Fact]
    public void ResolveFileArgument_LeavesTheSentinelEmptyAndMalformedArgumentsAlone()
    {
        Assert.Equal(SingleInstance.ActivateSentinel, SingleInstance.ResolveFileArgument(SingleInstance.ActivateSentinel));
        Assert.Equal("", SingleInstance.ResolveFileArgument(""));
        Assert.Equal("  ", SingleInstance.ResolveFileArgument("  "));
        Assert.Equal("bad\0path", SingleInstance.ResolveFileArgument("bad\0path"));
    }

    /* ---- StripNewInstanceFlag: argv scrubbing -------------------------------------- */

    /// <summary>
    /// "PerformanceStudio.exe --new-instance file.sqlplan" must still open the file: the
    /// flag disappears and the path keeps its place as the first real argument, because
    /// OpenFromStartupArgs only ever looks at args[1].
    /// </summary>
    [Fact]
    public void TheNewInstanceFlagIsRemovedAndTheFileArgSurvives()
    {
        var raw = new[] { "PerformanceStudio.exe", "--new-instance", @"C:\plans\slow.sqlplan" };

        var scrubbed = SingleInstance.StripNewInstanceFlag(raw);

        Assert.Equal(new[] { "PerformanceStudio.exe", @"C:\plans\slow.sqlplan" }, scrubbed);
        Assert.True(SingleInstance.NewInstanceRequested(raw));
    }

    [Fact]
    public void TheFlagIsRecognizedInAnyCase()
    {
        var raw = new[] { "PerformanceStudio.exe", "--NEW-INSTANCE" };

        Assert.True(SingleInstance.NewInstanceRequested(raw));
        Assert.Equal(new[] { "PerformanceStudio.exe" }, SingleInstance.StripNewInstanceFlag(raw));
    }

    /// <summary>
    /// The overwhelmingly common argv has no flag in it, and scrubbing must be invisible
    /// there — same contents, same order, nothing else filtered.
    /// </summary>
    [Fact]
    public void ArgvWithoutTheFlagPassesThroughUntouched()
    {
        var raw = new[] { "PerformanceStudio.exe", @"C:\plans\slow.sqlplan" };

        Assert.Equal(raw, SingleInstance.StripNewInstanceFlag(raw));
        Assert.False(SingleInstance.NewInstanceRequested(raw));
    }

    /* ---- The window-side dispatch -------------------------------------------------- */

    /// <summary>
    /// What a bare second launch's sentinel actually buys the user: the running window
    /// comes back from minimized. Activate() is also called but has nothing observable
    /// headlessly; the state restore is the part that can silently regress.
    /// </summary>
    [Fact]
    public void ASentinelDispatchRestoresAMinimizedWindow()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.WindowState = WindowState.Minimized;

            window.DispatchPipeMessage(
                SingleInstance.PipeMessage.Activate, SingleInstance.ActivateSentinel);

            Assert.Equal(WindowState.Normal, window.WindowState);
        });
    }

    /// <summary>
    /// The path every existing sender relies on — the SSMS extension and a second launch
    /// handing over its file — still lands the file in a tab, and now also surfaces a
    /// minimized window instead of loading into one that stays in the taskbar.
    /// </summary>
    [Fact]
    public void AFileDispatchOpensTheFileAndRestoresAMinimizedWindow()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS from_pipe;");
            try
            {
                var window = new MainWindow();
                window.WindowState = WindowState.Minimized;
                var queryTabsBefore = QueryTabs(window).Count();

                window.DispatchPipeMessage(SingleInstance.PipeMessage.OpenFile, path);

                Assert.Equal(queryTabsBefore + 1, QueryTabs(window).Count());
                Assert.Equal(path, ((QuerySessionControl)QueryTabs(window).Last().Content!).SourceFilePath);
                Assert.Equal(WindowState.Normal, window.WindowState);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    /// <summary>
    /// The end-to-end argv property, through the real startup router: the constructor
    /// consumes raw <c>Environment.GetCommandLineArgs()</c>, so OpenFromStartupArgs must
    /// scrub the flag itself — Program.Main's scrubbed copy never reaches it. With the
    /// flag sitting where the file used to be, the file behind it still opens.
    /// </summary>
    [Fact]
    public void OpenFromStartupArgsOpensTheFileBehindTheNewInstanceFlag()
    {
        HeadlessUi.Run(() =>
        {
            var path = TempSql("SELECT 1 AS behind_the_flag;");
            try
            {
                var window = new MainWindow();
                var queryTabsBefore = QueryTabs(window).Count();

                window.OpenFromStartupArgs(new[] { "PerformanceStudio.exe", "--new-instance", path });

                Assert.Equal(queryTabsBefore + 1, QueryTabs(window).Count());
                Assert.Equal(path, ((QuerySessionControl)QueryTabs(window).Last().Content!).SourceFilePath);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    /// <summary>
    /// The slot itself, exercised on whatever platform the suite runs on.
    ///
    /// <para>The gate review's point: Program.Main's catch-all degrades a throwing slot to
    /// "run fully" — the right call, but if the slot ever breaks wholesale on a platform,
    /// single-instancing would silently no-op there and the #489 clobber would be back with no
    /// symptom. This runs on the ubuntu CI runner on every push, so a platform where claiming
    /// or re-claiming the slot throws fails HERE, loudly, instead of degrading invisibly in the
    /// field. In-process rather than cross-process (that is SingleInstanceSessionTests); macOS
    /// has no CI leg, so the one-time bare-double-launch smoke there is a release-checklist
    /// item, not a test.</para>
    /// </summary>
    [Fact]
    public void TheSlotWorksOnThisPlatform()
    {
        // A unique name per run: colliding with a real Studio instance on a dev machine
        // (or a parallel test run) would turn this into a flake about unrelated state.
        var name = $"{SingleInstance.MutexName}_selftest_{Guid.NewGuid():N}";
        using var own = new OwnFolder();

        using (var first = SingleInstance.TryClaimSlot(name, own.Path))
        {
            Assert.NotNull(first);
            using var second = SingleInstance.TryClaimSlot(name, own.Path);
            Assert.Null(second);
        }

        using var afterwards = SingleInstance.TryClaimSlot(name, own.Path);
        Assert.NotNull(afterwards);
    }

    /* ---- Scope (#836): Windows as released, one per settings folder elsewhere ------ */

    /// <summary>
    /// The released build's own call, in both orders. It is the whole slot on Windows, and off
    /// Windows the second claim beside the lock file. The last claim also shows that the refused
    /// one let go of the lock file.
    /// </summary>
    [Fact]
    public void TheReleasedBuildsMutexAndThisSlotSeeEachOther()
    {
        var name = $"{SingleInstance.MutexName}_released_{Guid.NewGuid():N}";
        using var own = new OwnFolder();

        using (new Mutex(initiallyOwned: true, name, out _))
        {
            using var mine = SingleInstance.TryClaimSlot(name, own.Path);
            Assert.Null(mine);
        }

        using (var mine = SingleInstance.TryClaimSlot(name, own.Path))
        {
            Assert.NotNull(mine);
            using var released = new Mutex(initiallyOwned: true, name, out var createdNew);
            Assert.False(createdNew);
        }

        using var afterwards = SingleInstance.TryClaimSlot(name, own.Path);
        Assert.NotNull(afterwards);
    }

    [Fact]
    public void OffWindowsAMutexThatThrowsCountsAsFree()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has only the mutex");
        // A slash is not allowed in a mutex name.
        const string name = "not/a/mutex";
        Assert.ThrowsAny<Exception>(() => new Mutex(initiallyOwned: false, name, out _));
        using var own = new OwnFolder();

        using var slot = SingleInstance.TryClaimSlot(name, own.Path);

        Assert.NotNull(slot);
    }

    [Fact]
    public void OnWindowsThePipeIsTheOneTheReleasedBuildUses()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows keeps the plain name");

        Assert.Equal(SingleInstance.PipeName, SingleInstance.PipeAddress(SingleInstance.PipeName));
    }

    /// <summary>
    /// Beside the settings files, which are what two instances would conflict over. That the
    /// folder does not follow <c>TMPDIR</c> or <c>XDG_RUNTIME_DIR</c> is in
    /// <see cref="SingleInstanceSessionTests"/>.
    /// </summary>
    [Fact]
    public void TheFolderIsRunInTheSettingsFolder()
    {
        Assert.Equal(Path.Combine(AppSettingsService.SettingsDirectory, "run"), SingleInstance.UserFolder());
        Assert.True(Path.IsPathRooted(AppSettingsService.DefaultSettingsDirectory));
        Assert.Equal("PerformanceStudio", Path.GetFileName(AppSettingsService.DefaultSettingsDirectory));
    }

    /* ---- The socket's path has a length limit, the lock file's does not ------------ */

    [Fact]
    public void OffWindowsTheLongestSocketPathWorksAndALongerOneDoesNotCostTheSlot()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket path");
        var longest = OperatingSystem.IsLinux() ? 107 : 103;
        using var own = new OwnFolder();
        // own/<padding>/pipe
        var padding = longest - Encoding.UTF8.GetByteCount(own.Path) - "//pipe".Length;
        Assert.True(padding > 0, $"the temp folder is too long for this test: {own.Path}");

        var fits = Path.Combine(own.Path, new string('a', padding));
        using (var server = SingleInstance.CreatePipeServer(folder: fits))
        {
            Assert.Equal(longest, Encoding.UTF8.GetByteCount(SingleInstance.PipeAddress(SingleInstance.PipeName, fits)));
        }

        var tooLong = Path.Combine(own.Path, new string('b', padding + 1));
        var refused = Assert.Throws<IOException>(() => SingleInstance.CreatePipeServer(folder: tooLong));
        Assert.Contains("too long for a socket path", refused.Message);
        Assert.Throws<IOException>(() => SingleInstance.CreatePipeClient(folder: tooLong));

        var name = $"{SingleInstance.MutexName}_long_{Guid.NewGuid():N}";
        using var owner = SingleInstance.TryClaimSlot(name, tooLong);
        Assert.NotNull(owner);
        using var second = SingleInstance.TryClaimSlot(name, tooLong);
        Assert.Null(second);
    }

    /* ---- The folder for the socket and the lock file (#848) ------------------------ */

    private const UnixFileMode OwnerOnly =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode Everyone = OwnerOnly |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void OffWindowsAMissingFolderIsCreatedForItsOwnerAlone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the folder is not used on Windows");
        var parent = Directory.CreateTempSubdirectory("ps-f-");
        try
        {
            var folder = Path.Combine(parent.FullName, "new");

            using var slot = SingleInstance.TryClaimSlot("slot", folder);

            Assert.NotNull(slot);
            Assert.Equal(OwnerOnly, File.GetUnixFileMode(folder));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void OffWindowsAFolderWithOtherModeBitsIsSetToItsOwnerAlone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the folder is not used on Windows");
        var folder = Directory.CreateTempSubdirectory("ps-f-");
        try
        {
            File.SetUnixFileMode(folder.FullName, Everyone);
            using (SingleInstance.CreatePipeServer("pipe", folder.FullName))
                Assert.Equal(OwnerOnly, File.GetUnixFileMode(folder.FullName));

            // Each server checks again, not only the first.
            File.SetUnixFileMode(folder.FullName, Everyone);
            using (SingleInstance.CreatePipeServer("pipe", folder.FullName))
                Assert.Equal(OwnerOnly, File.GetUnixFileMode(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void OffWindowsALinkInPlaceOfTheFolderIsNotUsed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the folder is not used on Windows");
        var parent = Directory.CreateTempSubdirectory("ps-f-");
        try
        {
            var target = Path.Combine(parent.FullName, "target");
            var link = Path.Combine(parent.FullName, "link");
            Directory.CreateDirectory(target);
            File.SetUnixFileMode(target, Everyone);
            Directory.CreateSymbolicLink(link, target);

            Assert.Throws<IOException>(() => SingleInstance.CreatePipeServer("pipe", link));
            Assert.Throws<IOException>(() => SingleInstance.CreatePipeClient("pipe", link));
            Assert.Throws<IOException>(() => SingleInstance.TryClaimSlot("slot", link));

            Assert.Equal(Everyone, File.GetUnixFileMode(target));
            Assert.Empty(Directory.GetFileSystemEntries(target));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public void OffWindowsAFolderOfAnotherUserIsNotUsed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads the user id from /proc");
        Assert.SkipWhen(LinuxUserId() == "0", "root owns the folder this test uses");

        // A real directory that belongs to root.
        var refused = Assert.Throws<IOException>(() => SingleInstance.TryClaimSlot("slot", "/usr"));

        Assert.Contains("not a directory owned by this user", refused.Message);
    }

    /// <summary>"Uid:  real  effective  saved  filesystem"</summary>
    private static string LinuxUserId() =>
        File.ReadLines("/proc/self/status")
            .First(l => l.StartsWith("Uid:", StringComparison.Ordinal))
            .Split('\t')[2];

    /* ---- The receiver's loop (#848) ------------------------------------------------ */

    /// <summary>
    /// A sender that connects and sends nothing is dropped after the read limit, and the next
    /// one is served. The send is repeated: off Windows, a connection made while the silent one
    /// still holds the server is closed along with it.
    /// </summary>
    [Fact]
    public async Task ASilentSenderDoesNotKeepThePipe()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        // Windows tells pipes apart by the name, the others by the folder.
        var name = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
        using var own = new OwnFolder();
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var loop = Task.Run(
            () => SingleInstance.ListenAsync(
                () => SingleInstance.CreatePipeServer(name, own.Path),
                line =>
                {
                    if (line != null)
                        received.TrySetResult(line);
                    return Task.CompletedTask;
                },
                TimeSpan.FromMilliseconds(500),
                stop.Token),
            cancellationToken);

        try
        {
            using var silent = SingleInstance.CreatePipeClient(name, own.Path);
            await silent.ConnectAsync(5000, cancellationToken);

            var clock = Stopwatch.StartNew();
            while (!received.Task.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                try
                {
                    using var client = SingleInstance.CreatePipeClient(name, own.Path);
                    await client.ConnectAsync(500, cancellationToken);
                    using var writer = new StreamWriter(client);
                    await writer.WriteLineAsync(SingleInstance.ActivateSentinel);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException)
                {
                    // The server is still with the silent sender.
                }

                await Task.WhenAny(received.Task, Task.Delay(500, cancellationToken));
            }

            Assert.True(received.Task.IsCompleted, "nothing arrived behind the silent sender");
            Assert.Equal(SingleInstance.ActivateSentinel, await received.Task);
        }
        finally
        {
            await stop.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    /// <summary>
    /// Off Windows a folder that cannot be used stays that way, so the delay between tries doubles,
    /// up to a minute. The delays the loop asks for are recorded, and none is waited for.
    /// </summary>
    [Fact]
    public async Task TheDelayBetweenTriesGrowsToAMinuteOffWindows()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var asked = new List<double>();

        await SingleInstance.ListenAsync(
            () => throw new IOException("no folder"),
            _ => Task.CompletedTask,
            SingleInstance.PipeReadLimit,
            stop.Token,
            (delay, _) =>
            {
                asked.Add(delay.TotalSeconds);
                if (asked.Count == 9)
                    stop.Cancel();
                return Task.CompletedTask;
            });

        double[] expected = OperatingSystem.IsWindows()
            ? [1, 1, 1, 1, 1, 1, 1, 1, 1]
            : [1, 2, 4, 8, 16, 32, 60, 60, 60];
        Assert.Equal(expected, asked);
    }

    /* ---- The pipe: both ends open it for the current user only --------------------- */

    [Fact]
    public async Task ALineSentByTheClientReachesTheServer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        // A unique name, for the same reason as the mutex self-test above. Off Windows the folder
        // is what keeps this pipe to itself.
        var name = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
        using var own = new OwnFolder();

        using var server = SingleInstance.CreatePipeServer(name, own.Path);
        // Reading starts before the client writes: a write to the pipe can wait for its reader.
        var received = ReceiveOneLineAsync(server, cancellationToken);

        using (var client = SingleInstance.CreatePipeClient(name, own.Path))
        {
            await client.ConnectAsync(5000, cancellationToken);
            using var writer = new StreamWriter(client);
            await writer.WriteLineAsync(SingleInstance.ActivateSentinel);
            await writer.FlushAsync(cancellationToken);
        }

        Assert.Equal(
            SingleInstance.ActivateSentinel,
            await received.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }

    private static async Task<string?> ReceiveOneLineAsync(
        NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        await server.WaitForConnectionAsync(cancellationToken);
        using var reader = new StreamReader(server, leaveOpen: true);
        return await reader.ReadLineAsync(cancellationToken);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OnWindowsThePipeGrantsAccessToItsOwnerAlone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "access lists on pipes are a Windows feature");

        using var server = SingleInstance.CreatePipeServer($"{SingleInstance.PipeName}_selftest_{Guid.NewGuid():N}");
        using var identity = WindowsIdentity.GetCurrent();

        var security = server.GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        Assert.Equal(identity.Owner, security.GetOwner(typeof(SecurityIdentifier)));
        var rule = Assert.Single(rules);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(identity.Owner, rule.IdentityReference);
    }

    private static string TempSql(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
        File.WriteAllText(path, text);
        return path;
    }

    private static System.Collections.Generic.IEnumerable<TabItem> QueryTabs(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>().Where(t => t.Content is QuerySessionControl);
}

/// <summary>
/// A test's own folder for the socket and the lock file off Windows, removed with what is in it.
/// Short, because a socket path has little room.
/// </summary>
internal sealed class OwnFolder : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ps-");

    public string Path => _folder.FullName;

    public void Dispose() => _folder.Delete(recursive: true);
}
