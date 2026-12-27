using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Collections.Concurrent;
using Avalonia.Threading;
using Avalonia.Controls;
using Microsoft.Win32.SafeHandles;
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
/// <para>This harness boots App directly and never enters Main. What Main decides about a
/// running instance is in <see cref="SingleInstanceStartupTests"/>. Here are the two seams
/// everything else leans on: the receiver's message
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
    /// flag disappears and the path keeps its place as the first real argument.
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

    /* ---- A launch that finds the slot held (#923) ----------------------------------- */

    /// <summary>A cold start takes several seconds, and the pipe opens partway through it.</summary>
    [Fact]
    public void AnOwnerThatAnswersAfterEightSecondsIsHandedTheFile()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql"]);

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages, _ => time.Now >= TimeSpan.FromSeconds(8), () => false, time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Delivered, outcome);
        Assert.Empty(messages);
        Assert.InRange(time.Now.TotalSeconds, 8, 9);
    }

    [Fact]
    public void ASlotFreedWhileWaitingIsClaimed()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql"]);

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages, _ => false, () => time.Now >= TimeSpan.FromSeconds(5), time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Owner, outcome);
        Assert.Equal(["a.sql"], messages);
        Assert.InRange(time.Now.TotalSeconds, 5, 6);
    }

    [Fact]
    public void ASlotStillHeldAtTheDeadlineMakesTheLaunchASecondary()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql"]);

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages, _ => false, () => false, time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Secondary, outcome);
        Assert.Equal(["a.sql"], messages);
        Assert.InRange(time.Now.TotalSeconds, 20, 21);
    }

    /// <summary>An elevated launch beside a Studio that is not elevated: waiting changes nothing.</summary>
    [Fact]
    public void APipeThatRefusesThisUserMakesTheLaunchASecondaryAtOnce()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql"]);

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages, _ => throw new UnauthorizedAccessException(), () => false, time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Secondary, outcome);
        Assert.Equal(["a.sql"], messages);
        Assert.Equal(TimeSpan.Zero, time.Now);
    }

    /// <summary>Waiting cannot mend a folder that this process cannot use (#930).</summary>
    [Fact]
    public void APipeWithNoAddressMakesTheLaunchASecondaryAtOnce()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql"]);

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages,
            _ => throw new SingleInstance.NoPipeAddressException(new IOException("a link")),
            () => false, time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Secondary, outcome);
        Assert.Equal(["a.sql"], messages);
        Assert.Equal(TimeSpan.Zero, time.Now);
    }

    [Fact]
    public void SeveralFilesAreHandedOverInOrderAndEachOnce()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql", "b.sqlplan", "c.sql"]);
        var taken = new List<string>();

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages,
            message =>
            {
                // The listener is away for a second after the first file.
                if (taken.Count == 1 && time.Now < TimeSpan.FromSeconds(1))
                    return false;
                taken.Add(message);
                return true;
            },
            () => false, time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Delivered, outcome);
        Assert.Equal(["a.sql", "b.sqlplan", "c.sql"], taken);
    }

    [Fact]
    public void FilesNotTakenWhenTheSlotIsFreedStayForThisProcess()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql", "b.sql", "c.sql"]);

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages, message => message == "a.sql", () => time.Now >= TimeSpan.FromSeconds(2),
            time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Owner, outcome);
        Assert.Equal(["b.sql", "c.sql"], messages);
    }

    /// <summary>The limit is for an owner that takes nothing, not for the length of the list.</summary>
    [Fact]
    public void EachFileTakenStartsTheDeadlineAgain()
    {
        var time = new FakeTime();
        var messages = new Queue<string>(["a.sql", "b.sql", "c.sql"]);
        var next = TimeSpan.FromSeconds(15);

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            messages,
            _ =>
            {
                if (time.Now < next)
                    return false;
                next += TimeSpan.FromSeconds(15);
                return true;
            },
            () => false, time.Clock, time.Sleep);

        Assert.Equal(PlanViewer.App.Program.HandOver.Delivered, outcome);
    }

    private sealed class FakeTime
    {
        public TimeSpan Now { get; private set; }
        public TimeSpan Clock() => Now;

        public void Sleep(TimeSpan time)
        {
            Now += time;
            Assert.True(Now < TimeSpan.FromMinutes(5), "the loop never ended");
        }
    }

    /* ---- Several files (#923) ------------------------------------------------------- */

    [Fact]
    public void EveryArgumentThatIsAFileIsKeptInOrderAsAFullPath()
    {
        var first = TempSql("SELECT 1;");
        var second = TempSql("SELECT 2;");
        try
        {
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, second);

            var files = SingleInstance.FileArguments([first, "no-such-file.sql", "", relative]);

            Assert.Equal([first, Path.GetFullPath(relative)], files);
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
    }

    [Fact]
    public void OpenFromStartupArgsOpensEveryFileAndSelectsTheLast()
    {
        HeadlessUi.Run(() =>
        {
            var first = TempSql("SELECT 1 AS first_file;");
            var second = TempSql("SELECT 2 AS second_file;");
            try
            {
                var window = new MainWindow();
                var queryTabsBefore = QueryTabs(window).Count();

                window.OpenFromStartupArgs(["PerformanceStudio.exe", first, "no-such-file.sql", second]);

                var opened = QueryTabs(window).Skip(queryTabsBefore)
                    .Select(t => ((QuerySessionControl)t.Content!).SourceFilePath);
                Assert.Equal([first, second], opened);
                Assert.Same(QueryTabs(window).Last(), window.MainTabControl.SelectedItem);
            }
            finally
            {
                File.Delete(first);
                File.Delete(second);
            }
        });
    }

    /* ---- The listener does not wait for a file to open (#923) ----------------------- */

    /// <summary>
    /// The UI thread is busy for the whole of both sends, as it is while a window starts or a plan
    /// loads. The listener takes the second line all the same, and both files open afterwards,
    /// once each, in the order they arrived.
    /// </summary>
    [Fact]
    public void ASecondLineIsTakenWhileTheFirstFileIsStillToBeOpened()
    {
        HeadlessUi.Run(() =>
        {
            var first = TempSql("SELECT 1 AS first_sent;");
            var second = TempSql("SELECT 2 AS second_sent;");
            var name = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
            using var own = new OwnFolder();
            using var stop = new CancellationTokenSource();
            using var taken = new SemaphoreSlim(0);
            Task? loop = null;
            try
            {
                var window = new MainWindow();
                var queryTabsBefore = QueryTabs(window).Count();
                loop = Task.Run(() => SingleInstance.ListenAsync(
                    () => SingleInstance.CreatePipeServer(name, own.Path),
                    line =>
                    {
                        var received = window.ReceivePipeLine(line);
                        taken.Release();
                        return received;
                    },
                    SingleInstance.PipeReadLimit,
                    stop.Token));

                foreach (var file in new[] { first, second })
                {
                    Assert.True(PlanViewer.App.Program.TrySendToRunningInstance(
                        file, maxAttempts: 10, pipeName: name, folder: own.Path), "not sent");
                    Assert.True(taken.Wait(TimeSpan.FromSeconds(10)), "the listener did not take the line");
                }

                Assert.Equal(queryTabsBefore, QueryTabs(window).Count());
                Assert.True(window.PipeLinesQueued.Wait(TimeSpan.FromSeconds(10)), "the lines were not queued");
                Dispatcher.UIThread.RunJobs();

                var opened = QueryTabs(window).Skip(queryTabsBefore)
                    .Select(t => ((QuerySessionControl)t.Content!).SourceFilePath);
                Assert.Equal([first, second], opened);
            }
            finally
            {
                stop.Cancel();
                Dispatcher.UIThread.RunJobs();
                loop?.Wait(TimeSpan.FromSeconds(10));
                File.Delete(first);
                File.Delete(second);
            }
        });
    }

    /// <summary>
    /// Off Windows a sender can connect while the line before is still being handled, and is told
    /// its line was delivered. Closing that server would drop it.
    /// </summary>
    [Fact]
    public async Task OffWindowsASenderThatConnectsWhileALineIsHandledKeepsItsLine()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "on Windows such a sender cannot connect yet");
        var cancellationToken = TestContext.Current.CancellationToken;
        using var own = new OwnFolder();
        var lines = new ConcurrentQueue<string?>();
        using var taken = new SemaphoreSlim(0);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loop = Task.Run(
            () => SingleInstance.ListenAsync(
                () => SingleInstance.CreatePipeServer(folder: own.Path),
                line =>
                {
                    lines.Enqueue(line);
                    taken.Release();
                    return handled.Task;
                },
                SingleInstance.PipeReadLimit,
                stop.Token),
            cancellationToken);

        try
        {
            Assert.True(PlanViewer.App.Program.TrySendToRunningInstance("first", maxAttempts: 10, folder: own.Path));
            Assert.True(await taken.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));

            Assert.True(PlanViewer.App.Program.TrySendToRunningInstance("second", maxAttempts: 1, folder: own.Path));
            handled.SetResult();

            Assert.True(await taken.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken), "the second line was lost");
            Assert.Equal(["first", "second"], lines);
        }
        finally
        {
            handled.TrySetResult();
            await stop.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    /// <summary>
    /// A file on a share that does not answer (#930): its check is held up, the listener is not,
    /// and the file behind it opens before it.
    /// </summary>
    [Fact]
    public void ASlowFileCheckHoldsNeitherTheListenerNorTheFilesBehindIt()
    {
        HeadlessUi.Run(() =>
        {
            var slow = TempSql("SELECT 1 AS slow_share;");
            var next = TempSql("SELECT 2 AS behind_it;");
            using var answers = new ManualResetEventSlim();
            try
            {
                var window = new MainWindow();
                var queryTabsBefore = QueryTabs(window).Count();
                window.ClassifyPipeLine = line =>
                {
                    if (line == slow)
                        answers.Wait(TimeSpan.FromSeconds(60));
                    return SingleInstance.Classify(line);
                };

                var listener = Task.Run(() =>
                {
                    window.ReceivePipeLine(slow);
                    var first = window.PipeLinesQueued;
                    window.ReceivePipeLine(next);
                    return (First: first, Second: window.PipeLinesQueued);
                });
                Assert.True(listener.Wait(TimeSpan.FromSeconds(10)), "the listener waited for the file check");
                var queued = listener.Result;

                Assert.True(queued.Second.Wait(TimeSpan.FromSeconds(30)), "the second line waited for the first");
                Assert.False(queued.First.IsCompleted);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal([next], Opened());

                answers.Set();
                Assert.True(queued.First.Wait(TimeSpan.FromSeconds(10)), "the slow line was lost");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal([next, slow], Opened());

                IEnumerable<string?> Opened() => QueryTabs(window).Skip(queryTabsBefore)
                    .Select(t => ((QuerySessionControl)t.Content!).SourceFilePath);
            }
            finally
            {
                answers.Set();
                File.Delete(slow);
                File.Delete(next);
            }
        });
    }

    /// <summary>A file taken just before the close opens no tab in the closed window, and the log names it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatTheCloseOvertakesIsLogged(bool queuedBeforeTheClose)
    {
        HeadlessUi.Run(() =>
        {
            var file = TempSql("SELECT 1 AS too_late;");
            try
            {
                var window = new MainWindow();
                var queryTabsBefore = QueryTabs(window).Count();

                if (!queuedBeforeTheClose)
                    window.StopPipeServer();
                window.ReceivePipeLine(file);
                Assert.True(window.PipeLinesQueued.Wait(TimeSpan.FromSeconds(30)));
                window.StopPipeServer();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(queryTabsBefore, QueryTabs(window).Count());
                Assert.Contains(file, File.ReadAllText(CrashLogger.LogPath));
            }
            finally
            {
                File.Delete(file);
            }
        });
    }

    /// <summary>The window's own listener, on a pipe of the test's own.</summary>
    [Fact]
    public void TheWindowsListenerOpensAFileThatIsSentToIt()
    {
        HeadlessUi.Run(() =>
        {
            var file = TempSql("SELECT 1 AS sent_to_the_window;");
            var name = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
            using var own = new OwnFolder();
            var window = new MainWindow();
            var queryTabsBefore = QueryTabs(window).Count();
            var loop = window.StartPipeServer(name, own.Path);
            try
            {
                Assert.True(PlanViewer.App.Program.TrySendToRunningInstance(
                    file, maxAttempts: 10, pipeName: name, folder: own.Path), "not sent");

                var clock = Stopwatch.StartNew();
                while (QueryTabs(window).Count() == queryTabsBefore && clock.Elapsed < TimeSpan.FromSeconds(10))
                {
                    Thread.Sleep(20);
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.Equal(file, ((QuerySessionControl)QueryTabs(window).Last().Content!).SourceFilePath);
            }
            finally
            {
                window.StopPipeServer();
                loop.Wait(TimeSpan.FromSeconds(10));
                File.Delete(file);
            }
        });
    }

    /// <summary>
    /// Off Windows the window has its listener watch the socket file (#881): without that, a file
    /// that went leaves the listener where nobody can reach it.
    /// </summary>
    [Fact]
    public void OffWindowsTheWindowsListenerMakesASocketFileThatWentAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket file");
        HeadlessUi.Run(() =>
        {
            using var own = new OwnFolder();
            var socket = SingleInstance.PipeAddress(SingleInstance.PipeName, own.Path);
            var window = new MainWindow();
            var loop = window.StartPipeServer(folder: own.Path, socketCheck: TimeSpan.FromMilliseconds(50));
            try
            {
                Assert.True(SpinWait.SpinUntil(() => File.Exists(socket), TimeSpan.FromSeconds(10)), "no socket");
                File.Delete(socket);
                Assert.True(
                    SpinWait.SpinUntil(() => File.Exists(socket), TimeSpan.FromSeconds(10)), "not made again");
            }
            finally
            {
                window.StopPipeServer();
                loop.Wait(TimeSpan.FromSeconds(10));
            }
        });
    }

    /// <summary>A server that cannot let go of its sender costs the server, not the line (#930).</summary>
    [Fact]
    public async Task OffWindowsADisconnectThatThrowsKeepsTheLine()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows gets a new server for each connection");
        var cancellationToken = TestContext.Current.CancellationToken;
        using var own = new OwnFolder();
        var lines = new ConcurrentQueue<string?>();
        using var taken = new SemaphoreSlim(0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var servers = 0;
        var loop = Task.Run(
            () => SingleInstance.ListenAsync(
                () =>
                {
                    Interlocked.Increment(ref servers);
                    return SingleInstance.CreatePipeServer(folder: own.Path);
                },
                line =>
                {
                    lines.Enqueue(line);
                    taken.Release();
                    return Task.CompletedTask;
                },
                SingleInstance.PipeReadLimit,
                stop.Token,
                disconnect: _ => throw new IOException("cannot disconnect")),
            cancellationToken);

        try
        {
            Assert.True(PlanViewer.App.Program.TrySendToRunningInstance("first", maxAttempts: 10, folder: own.Path));
            Assert.True(await taken.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken), "the line was lost");

            var clock = Stopwatch.StartNew();
            while (Volatile.Read(ref servers) < 2)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "no new server");
                await Task.Delay(20, cancellationToken);
            }

            Assert.True(PlanViewer.App.Program.TrySendToRunningInstance("second", maxAttempts: 10, folder: own.Path));
            Assert.True(await taken.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken), "nothing after it");
            Assert.Equal(["first", "second"], lines);
        }
        finally
        {
            await stop.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    /// <summary>A launch from a desktop has no console, so the window says it (#881).</summary>
    [Fact]
    public void TheWindowShowsWhatWasSaidAboutThePipe()
    {
        HeadlessUi.Run(() =>
        {
            const string notice = "Each new launch opens another window.";
            MainWindow? window = null;
            try
            {
                SingleInstance.PipeNotice = notice;
                window = new MainWindow();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var dialog = Assert.Single(window.OwnedWindows);
                var message = Assert.Single(((DockPanel)dialog.Content!).Children.OfType<ScrollViewer>()).Content;
                var text = Assert.IsType<TextBlock>(message);
                Assert.Equal(notice, text.Text);
                dialog.Close();
            }
            finally
            {
                SingleInstance.PipeNotice = null;
                if (window != null)
                {
                    foreach (var session in window.MainTabControl.Items.OfType<TabItem>()
                                 .Select(t => t.Content).OfType<QuerySessionControl>())
                        session.MarkClean();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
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
    public void OnWindowsEachDesktopSessionHasItsOwnPipe()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows has desktop sessions");
        var own = Process.GetCurrentProcess().SessionId;

        Assert.Equal(
            SingleInstance.WindowsPipeName(SingleInstance.PipeName, own),
            SingleInstance.PipeAddress(SingleInstance.PipeName));
        Assert.NotEqual(
            SingleInstance.WindowsPipeName(SingleInstance.PipeName, own + 1),
            SingleInstance.PipeAddress(SingleInstance.PipeName));
    }

    /// <summary>#1056: a Studio in another desktop session does not get this session's file.</summary>
    [Fact]
    public async Task OnWindowsAFileIsNotSentToTheStudioOfAnotherSession()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows has desktop sessions");
        var pipeName = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
        var cancellationToken = TestContext.Current.CancellationToken;
        using var other = BareServer(
            SingleInstance.WindowsPipeName(pipeName, SingleInstance.WindowsSessionId + 1));
        var receivedThere = ReceiveOneLineAsync(other, cancellationToken);

        Assert.False(PlanViewer.App.Program.TrySendToRunningInstance(
            "plan", maxAttempts: 1, slotIsHeld: true, pipeName));

        // With both sessions' Studios running, the one here gets the file.
        using var own = BareServer(
            SingleInstance.WindowsPipeName(pipeName, SingleInstance.WindowsSessionId));
        var receivedHere = ReceiveOneLineAsync(own, cancellationToken);
        Assert.True(PlanViewer.App.Program.TrySendToRunningInstance(
            "plan", maxAttempts: 1, slotIsHeld: true, pipeName));
        Assert.Equal("plan", await receivedHere.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
        Assert.False(receivedThere.IsCompleted);
    }

    /// <summary>
    /// The update case: a released build serves the bare name, which every session shares. It gets
    /// the file when it is in this session, whether or not it holds the slot.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OnWindowsAReleasedBuildGetsTheFileOnlyInItsOwnSession(bool sameSession, bool slotIsHeld)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows has desktop sessions");
        var cancellationToken = TestContext.Current.CancellationToken;
        var pipeName = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
        using var released = BareServer(pipeName);
        var received = ReceiveOneLineAsync(released, cancellationToken);

        var sent = PlanViewer.App.Program.TrySendToRunningInstance(
            "plan", maxAttempts: 1, slotIsHeld, pipeName,
            windowsSession: SingleInstance.WindowsSessionId + (sameSession ? 0 : 1));

        Assert.Equal(sameSession, sent);
        Assert.Equal(sameSession ? "plan" : null,
            await received.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }

    private static NamedPipeServerStream BareServer(string name) =>
        new(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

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
    public void OffWindowsTheLongestSocketPathStaysBesideTheLockAndALongerOneMovesUnderTmp()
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
        using var cleanup = new ShortFolderCleanup(tooLong);
        using (var server = SingleInstance.CreatePipeServer(folder: tooLong))
        {
            var moved = SingleInstance.PipeAddress(SingleInstance.PipeName, tooLong);
            Assert.Equal(Path.Combine(SingleInstance.ShortSocketFolder(tooLong), "pipe"), moved);
            Assert.StartsWith("/tmp/SQLPerformanceStudio-", moved);
            Assert.True(Encoding.UTF8.GetByteCount(moved) <= longest, moved);
            Assert.True(File.Exists(moved), "the server was to bind there");
        }

        var name = $"{SingleInstance.MutexName}_long_{Guid.NewGuid():N}";
        using var owner = SingleInstance.TryClaimSlot(name, tooLong);
        Assert.NotNull(owner);
        using var second = SingleInstance.TryClaimSlot(name, tooLong);
        Assert.Null(second);
    }

    [Fact]
    public async Task ASecondLaunchWithALongSettingsPathStillHandsItsFileOver()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var pipeName = $"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}";
        var name = $"{SingleInstance.MutexName}_long_{Guid.NewGuid():N}";
        using var own = new OwnFolder();
        var folder = Path.Combine(own.Path, new string('x', 100), "run");
        using var cleanup = new ShortFolderCleanup(folder);
        var file = Path.Combine(own.Path, "plan.sqlplan");
        File.WriteAllText(file, "<ShowPlanXML />");

        using var owner = SingleInstance.TryClaimSlot(name, folder);
        using var server = SingleInstance.CreatePipeServer(pipeName, folder);
        var received = ReceiveOneLineAsync(server, cancellationToken);

        using var second = SingleInstance.TryClaimSlot(name, folder);
        Assert.Null(second);
        Assert.True(PlanViewer.App.Program.TrySendToRunningInstance(
            file, maxAttempts: 4, slotIsHeld: true, pipeName, folder));

        Assert.Equal(file, await received.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }

    /// <summary>The owner takes its folder under /tmp with it, unless something else is in it (#881).</summary>
    [Fact]
    public void OffWindowsTheOwnersShortSocketFolderGoesWhenItExits()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket path");
        using var own = new OwnFolder();
        var folder = Path.Combine(own.Path, new string('r', 100), "run");
        using var cleanup = new ShortFolderCleanup(folder);
        var socket = SingleInstance.PipeAddress(SingleInstance.PipeName, folder);
        var shortFolder = Path.GetDirectoryName(socket)!;

        // With something else in it, the folder stays.
        var other = Path.Combine(shortFolder, "other");
        File.WriteAllText(other, "");
        SingleInstance.RemoveShortSocketFolder(folder);
        Assert.True(File.Exists(other));
        File.Delete(other);

        // The listener may not have closed its server by then, so the socket file is still there.
        using (SingleInstance.CreatePipeServer(folder: folder))
        {
            Assert.True(File.Exists(socket));
            SingleInstance.RemoveShortSocketFolder(folder);
            Assert.False(Directory.Exists(shortFolder));
        }

        Assert.True(Directory.Exists(Path.GetDirectoryName(shortFolder)!), "the per-user folder is shared");
    }

    /// <summary>A socket beside the lock file is left to the server that has it.</summary>
    [Fact]
    public void OffWindowsASocketBesideTheLockFileStaysWhenTheOwnerExits()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket file");
        using var own = new OwnFolder();
        using var server = SingleInstance.CreatePipeServer(folder: own.Path);

        SingleInstance.RemoveShortSocketFolder(own.Path);

        Assert.True(File.Exists(SingleInstance.PipeAddress(SingleInstance.PipeName, own.Path)));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void OffWindowsTwoLongSettingsPathsGetTwoSocketsInOwnerOnlyFolders()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket path");
        using var own = new OwnFolder();
        var first = Path.Combine(own.Path, new string('a', 100), "run");
        var second = Path.Combine(own.Path, new string('b', 100), "run");
        using var firstCleanup = new ShortFolderCleanup(first);
        using var secondCleanup = new ShortFolderCleanup(second);

        var one = SingleInstance.PipeAddress(SingleInstance.PipeName, first);
        var other = SingleInstance.PipeAddress(SingleInstance.PipeName, second);

        Assert.NotEqual(one, other);
        var folder = Path.GetDirectoryName(one)!;
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(folder));
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(Path.GetDirectoryName(folder)!));
    }

    /* ---- The lock call (#872) ------------------------------------------------------ */

    [Fact]
    public void OffWindowsAFileSystemThatRefusesTheLockDoesNotGiveTheSlot()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no lock file");
        var noLocks = OperatingSystem.IsLinux() ? 37 : 77; // ENOLCK
        var name = $"{SingleInstance.MutexName}_refused_{Guid.NewGuid():N}";
        using var own = new OwnFolder();

        var refused = Assert.Throws<IOException>(
            () => SingleInstance.TryClaimSlot(name, own.Path, _ => noLocks));
        Assert.Contains("refused the lock", refused.Message);

        // Nothing was left holding the file.
        using var afterwards = SingleInstance.TryClaimSlot(name, own.Path);
        Assert.NotNull(afterwards);
    }

    [Fact]
    public void OffWindowsAWouldBlockFromTheLockCallMeansTheSlotIsHeld()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no lock file");
        var wouldBlock = OperatingSystem.IsLinux() ? 11 : 35;
        var name = $"{SingleInstance.MutexName}_held_{Guid.NewGuid():N}";
        using var own = new OwnFolder();

        using var slot = SingleInstance.TryClaimSlot(name, own.Path, _ => wouldBlock);

        Assert.Null(slot);
    }

    [Fact]
    public void OffWindowsALockCallThatThrowsLetsGoOfTheFile()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no lock file");
        var name = $"{SingleInstance.MutexName}_thrown_{Guid.NewGuid():N}";
        using var own = new OwnFolder();
        SafeFileHandle? asked = null;

        var thrown = Assert.Throws<EntryPointNotFoundException>(() => SingleInstance.TryClaimSlot(
            name, own.Path, file =>
            {
                asked = file;
                throw new EntryPointNotFoundException("flock");
            }));
        Assert.Equal("flock", thrown.Message);

        Assert.True(asked!.IsClosed, "the lock file was left open");
        using var afterwards = SingleInstance.TryClaimSlot(name, own.Path);
        Assert.NotNull(afterwards);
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

    /// <summary>
    /// The folder check reads the owner from a tar entry, whose Uid is an int. This is the trip
    /// through the header that a user id of 2^31 or more has to survive (#872).
    /// </summary>
    [Fact]
    public void AUserIdOfTwoToThe31stOrMoreComesBackFromATarEntry()
    {
        const uint userId = 3_000_000_000;
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, TarEntryFormat.Gnu, leaveOpen: true))
            writer.WriteEntry(new GnuTarEntry(TarEntryType.Directory, "folder") { Uid = unchecked((int)userId) });
        archive.Position = 0;
        using var reader = new TarReader(archive);

        Assert.Equal(userId, unchecked((uint)reader.GetNextEntry()!.Uid));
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

    /// <summary>A cleaner can remove the socket under a long settings path, so the owner looks for it (#872).</summary>
    [Fact]
    public async Task OffWindowsASocketFileThatWentIsMadeAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket file");
        var cancellationToken = TestContext.Current.CancellationToken;
        using var own = new OwnFolder();
        var socket = SingleInstance.PipeAddress(SingleInstance.PipeName, own.Path);
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loop = ListenWithSocketCheck(own.Path, received, stop.Token);

        try
        {
            await UntilThereIs(socket, cancellationToken);
            File.Delete(socket);
            await UntilThereIs(socket, cancellationToken);

            Assert.True(PlanViewer.App.Program.TrySendToRunningInstance(
                SingleInstance.ActivateSentinel, maxAttempts: 4, folder: own.Path));
            Assert.Equal(
                SingleInstance.ActivateSentinel,
                await received.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
        }
        finally
        {
            await stop.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    /// <summary>
    /// A sender can have connected and not yet been taken when the check finds the file gone. A real
    /// server takes a sender at once, so the order is made here. The socket file is moved, which the
    /// check sees as gone, and the sender connects where it went once the loop has started the grace.
    /// The injected delay says when that is and never ends, so the grace takes no time.
    /// </summary>
    [Fact]
    public async Task OffWindowsASenderNotYetTakenWhenTheSocketFileGoesKeepsItsLine()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no socket file");
        var cancellationToken = TestContext.Current.CancellationToken;
        using var own = new OwnFolder();
        var socket = SingleInstance.PipeAddress(SingleInstance.PipeName, own.Path);
        // A socket stays reachable under the path its file is moved to.
        var moved = Path.Combine(own.Path, "moved");
        Directory.CreateDirectory(moved);
        var grace = TimeSpan.FromSeconds(30);
        var graceStarted = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var madeAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var servers = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var loop = Task.Run(
            () => SingleInstance.ListenAsync(
                () =>
                {
                    if (++servers > 1)
                        madeAgain.TrySetResult();
                    return SingleInstance.CreatePipeServer(folder: own.Path);
                },
                line =>
                {
                    received.TrySetResult(line);
                    return Task.CompletedTask;
                },
                SingleInstance.PipeReadLimit,
                stop.Token,
                delay: (asked, token) =>
                {
                    graceStarted.TrySetResult(asked);
                    return Task.Delay(Timeout.InfiniteTimeSpan, token);
                },
                socketFile: () => SingleInstance.PipeAddress(SingleInstance.PipeName, own.Path),
                socketCheck: TimeSpan.FromMilliseconds(50),
                socketGrace: grace),
            cancellationToken);

        try
        {
            await UntilThereIs(socket, cancellationToken);
            File.Move(socket, Path.Combine(moved, "pipe"));

            var first = await Task.WhenAny(graceStarted.Task, madeAgain.Task)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.True(first == graceStarted.Task, "the server was closed with no grace");
            Assert.Equal(grace, await graceStarted.Task);

            using (var client = SingleInstance.CreatePipeClient(folder: moved))
            {
                await client.ConnectAsync(5000, cancellationToken);
                using var writer = new StreamWriter(client);
                await writer.WriteLineAsync(SingleInstance.ActivateSentinel);
            }

            Assert.Equal(
                SingleInstance.ActivateSentinel,
                await received.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
        }
        finally
        {
            await stop.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    private static Task ListenWithSocketCheck(
        string folder, TaskCompletionSource<string?> received, CancellationToken cancellationToken) =>
        Task.Run(
            () => SingleInstance.ListenAsync(
                () => SingleInstance.CreatePipeServer(folder: folder),
                line =>
                {
                    received.TrySetResult(line);
                    return Task.CompletedTask;
                },
                SingleInstance.PipeReadLimit,
                cancellationToken,
                socketFile: () => SingleInstance.PipeAddress(SingleInstance.PipeName, folder),
                socketCheck: TimeSpan.FromMilliseconds(50),
                socketGrace: TimeSpan.FromMilliseconds(50)),
            TestContext.Current.CancellationToken);

    private static async Task UntilThereIs(string socket, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (!File.Exists(socket))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"no socket at {socket}");
            await Task.Delay(20, cancellationToken);
        }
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
/// Removes what a long lock folder leaves under <c>/tmp</c>. The per-user folder above it stays:
/// every such test shares it, and the app's own instances use it.
/// </summary>
internal sealed class ShortFolderCleanup(string lockFolder) : IDisposable
{
    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            return;

        var folder = SingleInstance.ShortSocketFolder(lockFolder);
        if (new FileInfo(folder).LinkTarget != null)
        {
            File.Delete(folder);
        }
        else if (Directory.Exists(folder))
        {
            File.Delete(Path.Combine(folder, "pipe"));
            Directory.Delete(folder);
        }
    }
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
