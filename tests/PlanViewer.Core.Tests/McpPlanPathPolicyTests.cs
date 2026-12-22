using System.Diagnostics;
using PlanViewer.Cli.ReplSurface;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Services;
using Repl;
using Repl.Mcp;

namespace PlanViewer.Core.Tests;

public sealed class McpPlanPathPolicyTests
{
    [Theory]
    [InlineData(true, false, StringComparison.OrdinalIgnoreCase)]
    [InlineData(false, true, StringComparison.OrdinalIgnoreCase)]
    [InlineData(false, false, StringComparison.Ordinal)]
    public void GetPathComparisonForPlatform_UsesFilesystemCompatibleCaseRules(
        bool isWindows,
        bool isMacOS,
        StringComparison expected)
    {
        Assert.Equal(expected, McpPlanPathPolicy.GetPathComparisonForPlatform(isWindows, isMacOS));
    }

    [Theory]
    [InlineData(@"C:\plans\query.sqlplan", false)]
    [InlineData(@"C:\plans\host.txt:query.sqlplan", true)]
    [InlineData(@"\\server\share\query.sqlplan", false)]
    public void ContainsWindowsAlternateDataStream_DistinguishesTheDriveDesignator(
        string path,
        bool expected)
    {
        Assert.Equal(expected, McpPlanPathPolicy.ContainsWindowsAlternateDataStream(path));
    }

    [Fact]
    public async Task OpenAsync_TimesOutUnresponsiveNativeRoots()
    {
        var roots = new HangingClientRoots();

        var exception = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await McpPlanPathPolicy.OpenAsync(
                "probe.sqlplan",
                roots,
                TestContext.Current.CancellationToken,
                TimeSpan.FromMilliseconds(20)));

        Assert.Contains("timed out", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    // What the client is told, through the command: each failure has its own code, and neither says
    // that the path was refused, because no path was looked at.
    [Fact]
    public async Task PlanOpen_WithRootsThatNeverAnswer_AnswersRootsTimeout()
    {
        var answer = await OpenThroughTheCommand(
            new HangingClientRoots(),
            rootsTimeout: TimeSpan.FromMilliseconds(20));

        Assert.Equal("roots_timeout", answer.Code);
        Assert.NotEqual(McpPlanPathPolicy.RefusedMessage, answer.Message);
    }

    [Fact]
    public async Task PlanOpen_WithRootsThatCannotBeRead_AnswersRootsUnavailable()
    {
        var log = new StringWriter();

        var answer = await OpenThroughTheCommand(new FailingClientRoots(), log);

        Assert.Equal("roots_unavailable", answer.Code);
        Assert.Equal("Could not read the MCP client's roots.", answer.Message);
        // The client is not told why, so the log has to be.
        Assert.Contains("The client answered with an error.", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAsync_DeniesAdvertisedEmptyRoots()
    {
        var roots = new StubClientRoots(isSupported: true, hasSoftRoots: false, []);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await McpPlanPathPolicy.OpenAsync(
                "probe.sqlplan",
                roots,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OpenAsync_ForAClientWithoutRoots_AllowsOnlyTheCurrentDirectory()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var roots = new StubClientRoots(isSupported: false, hasSoftRoots: false, []);
        var name = $"no-roots-{Guid.NewGuid():N}.sqlplan";
        var inside = Path.Combine(Directory.GetCurrentDirectory(), name);
        var outside = Path.Combine(Path.GetTempPath(), name);
        try
        {
            await File.WriteAllTextAsync(inside, "<plan />", cancellationToken);
            await File.WriteAllTextAsync(outside, "<plan />", cancellationToken);

            await using (var authorized = await McpPlanPathPolicy.OpenAsync(name, roots, cancellationToken))
                Assert.Equal(name, authorized.Label);

            var refused = await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
                await McpPlanPathPolicy.OpenAsync(outside, roots, cancellationToken));
            Assert.Equal(McpPlanPathPolicy.RefusedMessage, refused.Message);
        }
        finally
        {
            File.Delete(inside);
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task OpenAsync_AllowsAPlanUnderTheFilesystemRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"root-plan-{Guid.NewGuid():N}.sqlplan");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"), path);
        try
        {
            var filesystemRoot = Path.GetPathRoot(path)!;
            var roots = new StubClientRoots(
                isSupported: true,
                hasSoftRoots: false,
                [new McpClientRoot(new Uri(filesystemRoot), "filesystem")]);

            await using var authorized = await McpPlanPathPolicy.OpenAsync(
                path,
                roots,
                TestContext.Current.CancellationToken);

            Assert.Equal(Path.GetFileName(path), authorized.Label);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_ValidatesAndReturnsTheSameOpenedHandle()
    {
        var temporary = Path.Combine(Path.GetTempPath(), $"mcp-handle-{Guid.NewGuid():N}");
        var root = Path.Combine(temporary, "root");
        var slot = Path.Combine(root, "slot");
        var originalSlot = Path.Combine(root, "slot-original");
        var outside = Path.Combine(temporary, "outside");
        Directory.CreateDirectory(slot);
        Directory.CreateDirectory(outside);
        var fileName = "plan.sqlplan";
        var expected = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"),
            TestContext.Current.CancellationToken);
        var replacement = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Plans", "top_above_scan_plan.sqlplan"),
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(slot, fileName),
            expected,
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(outside, fileName),
            replacement,
            TestContext.Current.CancellationToken);

        try
        {
            var roots = new StubClientRoots(
                isSupported: true,
                hasSoftRoots: false,
                [new McpClientRoot(new Uri(root + Path.DirectorySeparatorChar), "plans")]);
            await using var authorized = await McpPlanPathPolicy.OpenAsync(
                Path.Combine("slot", fileName),
                roots,
                TestContext.Current.CancellationToken);

            var swapped = false;
            try
            {
                Directory.Move(slot, originalSlot);
                Directory.CreateSymbolicLink(slot, outside);
                swapped = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Some platforms deny the rename or symbolic-link creation while the handle is open.
            }

            using var reader = new StreamReader(authorized.Stream, leaveOpen: true);
            var openedContent = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.Equal(expected, openedContent);
            if (swapped)
            {
                Assert.Equal(
                    replacement,
                    await File.ReadAllTextAsync(
                        Path.Combine(slot, fileName),
                        TestContext.Current.CancellationToken));
            }

            authorized.Stream.Position = 0;
            var operations = new PlanOperations(new InMemoryPlanCatalog());
            var opened = await operations.OpenAsync(
                authorized.Stream,
                authorized.Label,
                TestContext.Current.CancellationToken);
            Assert.Equal(fileName, opened.Label);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public async Task OpenAsync_AllowsBothSpellingsOfARootThatGoesThroughALink()
    {
        using var tree = new TempTree();
        var real = tree.Folder("real");
        tree.Plan("real", "plans", "query.sqlplan");
        var link = tree.Link("link", real);
        var roots = RootsAt(Path.Combine(link, "plans"));

        await AssertOpensAsync(roots, Path.Combine(link, "plans", "query.sqlplan"));
        await AssertOpensAsync(roots, Path.Combine(real, "plans", "query.sqlplan"));
        await AssertOpensAsync(roots, "query.sqlplan");
    }

    [Fact]
    public async Task OpenAsync_RefusesALinkInsideARootThatPointsOutside()
    {
        using var tree = new TempTree();
        var root = tree.Folder("root");
        var outside = tree.Folder("outside");
        tree.Plan("outside", "query.sqlplan");
        var escape = tree.Link(Path.Combine("root", "escape"), outside);
        var linkedRoot = tree.Link("linked-root", root);

        await AssertRefusedAsync(RootsAt(root), Path.Combine(escape, "query.sqlplan"));
        await AssertRefusedAsync(RootsAt(root), Path.Combine("escape", "query.sqlplan"));
        await AssertRefusedAsync(RootsAt(linkedRoot), Path.Combine(linkedRoot, "escape", "query.sqlplan"));
    }

    [Fact]
    public async Task OpenAsync_RefusesParentTraversalAndASiblingWithTheSamePrefix()
    {
        using var tree = new TempTree();
        var root = tree.Folder("plans");
        var sibling = tree.Plan("plans-old", "query.sqlplan");
        var roots = RootsAt(root);

        await AssertRefusedAsync(roots, sibling);
        await AssertRefusedAsync(roots, Path.Combine(root, "..", "plans-old", "query.sqlplan"));
        await AssertRefusedAsync(roots, Path.Combine("..", "plans-old", "query.sqlplan"));
    }

    [Fact]
    public async Task OpenAsync_RefusesDevicePathsAndAlternateDataStreams()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Device paths and data streams are Windows forms.");
        using var tree = new TempTree();
        var root = tree.Folder("plans");
        var plan = tree.Plan("plans", "query.sqlplan");
        var host = Path.Combine(root, "host.txt");
        await File.WriteAllTextAsync(host, "host", TestContext.Current.CancellationToken);
        File.Copy(plan, host + ":hidden.sqlplan");
        var roots = RootsAt(root);

        await AssertRefusedAsync(roots, @"\\?\" + plan);
        await AssertRefusedAsync(roots, @"\\.\" + plan);
        await AssertRefusedAsync(roots, host + ":hidden.sqlplan");
        await AssertRefusedAsync(roots, "host.txt:hidden.sqlplan");
    }

    [Fact]
    public async Task OpenAsync_AllowsAPlanUnderASubstDriveRoot()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "subst drives are a Windows feature.");
        using var tree = new TempTree();
        var target = tree.Folder("target");
        tree.Plan("target", "plans", "query.sqlplan");
        tree.Plan("outside.sqlplan");
        var drive = FreeDriveLetter();
        Assert.SkipUnless(RunTool("subst.exe", $"{drive}: \"{target}\""), "subst did not make a drive.");
        try
        {
            foreach (var root in new[] { $@"{drive}:\", $@"{drive}:\plans" })
            {
                var roots = RootsAt(root);
                await AssertOpensAsync(roots, $@"{drive}:\plans\query.sqlplan");
                await AssertRefusedAsync(roots, Path.Combine(tree.Root, "outside.sqlplan"));
            }

            await AssertOpensAsync(RootsAt($@"{drive}:\plans"), "query.sqlplan");
        }
        finally
        {
            RunTool("subst.exe", $"{drive}: /D");
        }
    }

    [Fact]
    public async Task OpenAsync_AllowsAMappedDriveRootButNotTheShareTheClientDidNotName()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Mapped drives are a Windows feature.");
        using var tree = new TempTree();
        var target = tree.Folder("target");
        tree.Plan("target", "query.sqlplan");
        var volume = Path.GetPathRoot(target)!;
        var share = $@"\\localhost\{volume[0]}$\{target[volume.Length..]}";
        var drive = FreeDriveLetter();
        Assert.SkipUnless(
            RunTool("net.exe", $"use {drive}: \"{share}\" /persistent:no"),
            "This account cannot map the local administrative share.");
        try
        {
            var roots = RootsAt($@"{drive}:\");

            await AssertOpensAsync(roots, $@"{drive}:\query.sqlplan");
            await AssertOpensAsync(roots, "query.sqlplan");
            await AssertRefusedAsync(roots, Path.Combine(share, "query.sqlplan"));
        }
        finally
        {
            RunTool("net.exe", $"use {drive}: /delete /y");
        }
    }

    [Theory]
    [InlineData(@"Z:\plans", @"\\server\share\plans", false)]
    [InlineData(@"\\server\link", @"\\server\share\plans", false)]
    [InlineData(@"S:\", @"C:\work", true)]
    [InlineData("/tmp/plans", "/private/tmp/plans", true)]
    public void GetRootSpellings_NeverAddsAUncPath(string advertised, string finalPath, bool addsFinalPath)
    {
        string[] expected = addsFinalPath ? [advertised, finalPath] : [advertised];

        Assert.Equal(expected, McpPlanPathPolicy.GetRootSpellings(advertised, finalPath));
    }

    [Theory]
    [InlineData("/c:/Users/x", true, "c:/Users/x")]
    [InlineData("/c:/", true, "c:/")]
    [InlineData("/c:", true, "/c:")]
    [InlineData(@"C:\Users\x", true, @"C:\Users\x")]
    [InlineData("/c%3A/x", true, "/c%3A/x")]
    [InlineData("/c:/Users/x", false, "/c:/Users/x")]
    public void GetAdvertisedPath_DropsTheSlashBeforeAWindowsDriveLetter(
        string localPath,
        bool isWindows,
        string expected)
    {
        Assert.Equal(expected, McpPlanPathPolicy.GetAdvertisedPath(localPath, isWindows));
    }

    [Fact]
    public async Task OpenAsync_AcceptsARootWithAnEncodedDriveColon()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Drive letters are a Windows form.");
        using var tree = new TempTree();
        var root = tree.Folder("plans");
        var plan = tree.Plan("plans", "query.sqlplan");
        var encoded = new Uri(root).AbsoluteUri;
        var colon = encoded.IndexOf(':', "file:".Length);
        var uri = string.Concat(
            encoded.AsSpan(0, colon - 1),
            char.ToLowerInvariant(encoded[colon - 1]).ToString(),
            "%3A",
            encoded.AsSpan(colon + 1));
        Assert.StartsWith("/", new Uri(uri).LocalPath);

        await AssertOpensAsync(RootsFromUri(uri), plan);
        await AssertOpensAsync(RootsFromUri(uri), "query.sqlplan");
    }

    [Fact]
    public async Task OpenAsync_DecodesARootOnce()
    {
        using var tree = new TempTree();
        var literal = tree.Plan("a%2Fb", "query.sqlplan");
        var nested = tree.Plan("a", "b", "query.sqlplan");
        var roots = RootsFromUri(new Uri(tree.Root).AbsoluteUri.TrimEnd('/') + "/a%252Fb");

        await AssertOpensAsync(roots, literal);
        await AssertRefusedAsync(roots, nested);
    }

    [Theory]
    [InlineData("/plans/%2E%2E")]
    [InlineData("/plans/%2e%2e/outside")]
    [InlineData("/plans/.%2E")]
    [InlineData("/plans/..%2Foutside")]
    [InlineData("/plans%2F..%2Foutside")]
    public async Task OpenAsync_DropsARootWithAnEncodedParentSegment(string suffix)
    {
        using var tree = new TempTree();
        tree.Folder("plans");
        var outside = tree.Plan("outside", "query.sqlplan");
        var roots = RootsFromUri(new Uri(tree.Root).AbsoluteUri.TrimEnd('/') + suffix);

        var exception = await AssertRefusedAsync(roots, outside);

        Assert.Contains("usable file root", exception.Message, StringComparison.Ordinal);
    }

    private static StubClientRoots RootsAt(string folder) =>
        RootsFromUri(new Uri(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar).AbsoluteUri);

    private static StubClientRoots RootsFromUri(string uri) =>
        new(isSupported: true, hasSoftRoots: false, [new McpClientRoot(new Uri(uri), "plans")]);

    private static async Task AssertOpensAsync(IMcpClientRoots roots, string path)
    {
        await using var authorized = await McpPlanPathPolicy.OpenAsync(
            path,
            roots,
            TestContext.Current.CancellationToken);

        Assert.Equal(Path.GetFileName(path), authorized.Label);
    }

    private static Task<UnauthorizedAccessException> AssertRefusedAsync(IMcpClientRoots roots, string path) =>
        Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        {
            await using var authorized = await McpPlanPathPolicy.OpenAsync(
                path,
                roots,
                TestContext.Current.CancellationToken);
        });

    private static char FreeDriveLetter()
    {
        var used = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        return "ZYXWVUTSRQPONM".First(letter => !used.Contains(letter));
    }

    private static bool RunTool(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        // An empty input ends a password prompt instead of leaving the test waiting at it.
        process.StandardInput.Close();
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
        {
            process.Kill();
            return false;
        }

        return process.ExitCode == 0;
    }

    /// <summary>A temporary folder with plans and directory links, removed on dispose.</summary>
    private sealed class TempTree : IDisposable
    {
        private readonly List<string> _links = [];

        public string Root { get; } =
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mcp-paths-{Guid.NewGuid():N}")).FullName;

        public string Folder(params string[] parts) =>
            Directory.CreateDirectory(Path.Combine([Root, .. parts])).FullName;

        public string Plan(params string[] parts)
        {
            var path = Path.Combine([Root, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"), path);
            return path;
        }

        // A junction on Windows, which needs no special right, and a symbolic link elsewhere.
        public string Link(string name, string target)
        {
            var link = Path.Combine(Root, name);
            if (OperatingSystem.IsWindows())
                Assert.True(RunTool("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\""), "mklink failed.");
            else
                Directory.CreateSymbolicLink(link, target);
            _links.Add(link);
            return link;
        }

        public void Dispose()
        {
            // The link goes first, by itself, so that nothing behind it is deleted through it.
            foreach (var link in _links)
            {
                if (OperatingSystem.IsWindows())
                    Directory.Delete(link);
                else
                    File.Delete(link);
            }

            Directory.Delete(Root, recursive: true);
        }
    }

    // A plan that is there to open, so that only the roots can be the reason it is not.
    private static async Task<IReplResult> OpenThroughTheCommand(
        IMcpClientRoots roots,
        TextWriter? errorLog = null,
        TimeSpan? rootsTimeout = null)
    {
        var catalog = new InMemoryPlanCatalog();
        var module = new PlanReplModule(catalog, new PlanOperations(catalog))
        {
            ErrorLog = errorLog ?? TextWriter.Null
        };
        var path = Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");
        Assert.True(File.Exists(path), $"Plan not found: {path}");

        var answer = await module.OpenAsync(
            path,
            roots,
            TestContext.Current.CancellationToken,
            rootsTimeout);

        Assert.Empty(catalog.GetAllSessions());
        return Assert.IsAssignableFrom<IReplResult>(answer);
    }

    private sealed class FailingClientRoots : IMcpClientRoots
    {
        public bool IsSupported => true;
        public bool HasSoftRoots => false;
        public IReadOnlyList<McpClientRoot> Current => [];

        public ValueTask<IReadOnlyList<McpClientRoot>> GetAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The client answered with an error.");

        public void SetSoftRoots(IEnumerable<McpClientRoot> roots) => throw new NotSupportedException();
        public void ClearSoftRoots() => throw new NotSupportedException();
    }

    private sealed class HangingClientRoots : IMcpClientRoots
    {
        public bool IsSupported => true;
        public bool HasSoftRoots => false;
        public IReadOnlyList<McpClientRoot> Current => [];

        public async ValueTask<IReadOnlyList<McpClientRoot>> GetAsync(
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return [];
        }

        public void SetSoftRoots(IEnumerable<McpClientRoot> roots) => throw new NotSupportedException();
        public void ClearSoftRoots() => throw new NotSupportedException();
    }

    private sealed class StubClientRoots(
        bool isSupported,
        bool hasSoftRoots,
        IReadOnlyList<McpClientRoot> roots) : IMcpClientRoots
    {
        public bool IsSupported { get; } = isSupported;
        public bool HasSoftRoots { get; } = hasSoftRoots;
        public IReadOnlyList<McpClientRoot> Current => roots;

        public ValueTask<IReadOnlyList<McpClientRoot>> GetAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(roots);

        public void SetSoftRoots(IEnumerable<McpClientRoot> newRoots) =>
            throw new NotSupportedException();

        public void ClearSoftRoots() => throw new NotSupportedException();
    }
}
