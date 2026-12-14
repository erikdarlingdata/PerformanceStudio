using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;
using CorePlanSession = PlanViewer.Core.Models.PlanSession;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The MCP Query Store tool opens a plan session for each plan it fetches, and nothing frees them. The
/// catalog is shared with the desktop's plan tabs and capped at 32 sessions and a retained-bytes budget,
/// so after a few calls every later call (and the user's own work) was refused. Sessions an MCP call
/// opens are now owned by MCP: a later MCP call closes the oldest of them when it needs the room, and
/// never closes one the desktop registered.
/// </summary>
public sealed class McpSessionEvictionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static CorePlanSession Detached(string sessionId, string source) => new()
    {
        SessionId = sessionId,
        Label = sessionId,
        Source = source,
        Plan = new PlanViewer.Core.Models.ParsedPlan(),
        Analysis = new PlanViewer.Core.Output.AnalysisResult { PlanSource = source }
    };

    private static List<string> OpenMcpCall(
        PlanSessionManager manager,
        PlanOperations operations,
        string prefix,
        int count,
        long sourceBytes = 0)
    {
        var openedByThisCall = new HashSet<string>(StringComparer.Ordinal);
        var evicted = new List<string>();
        for (var index = 0; index < count; index++)
        {
            McpQueryStoreTools.AdmitMcpSession(
                manager,
                operations,
                Detached($"{prefix}-{index}", "query-store"),
                sourceBytes,
                openedByThisCall,
                evicted,
                Token);
        }

        return evicted;
    }

    [Fact]
    public void ANewCall_EvictsTheOldestMcpSessions_AndKeepsTheDesktopOnes()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        const int desktopTabs = 3;
        for (var tab = 0; tab < desktopTabs; tab++)
            manager.Register(Detached($"tab-{tab}", "file"));

        var firstCall = OpenMcpCall(manager, operations, "first", PlanOperations.DefaultMaxSessions - desktopTabs);
        Assert.Empty(firstCall);
        Assert.Equal(PlanOperations.DefaultMaxSessions, manager.GetAllSessions().Count);

        // The catalog is full. A second call asking for five more plans needs five slots.
        var secondCall = OpenMcpCall(manager, operations, "second", 5);

        Assert.Equal(
            Enumerable.Range(0, 5).Select(index => $"first-{index}").ToArray(),
            secondCall.ToArray());
        Assert.Equal(PlanOperations.DefaultMaxSessions, manager.GetAllSessions().Count);
        for (var tab = 0; tab < desktopTabs; tab++)
            Assert.NotNull(manager.GetSession($"tab-{tab}"));
        foreach (var evictedId in secondCall)
        {
            Assert.Null(manager.GetSession(evictedId));
            Assert.True(manager.WasEvicted(evictedId));
        }

        Assert.NotNull(manager.GetSession("first-5"));
        for (var index = 0; index < 5; index++)
            Assert.NotNull(manager.GetSession($"second-{index}"));
    }

    [Fact]
    public void AnEvictedSessionId_GetsAClearMessage_NotAGenericNotFound()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "old", PlanOperations.DefaultMaxSessions);
        var evicted = OpenMcpCall(manager, operations, "new", 1);
        var evictedId = Assert.Single(evicted);

        var evictedAnswer = McpPlanTools.SessionNotFound(manager, evictedId);
        var unknownAnswer = McpPlanTools.SessionNotFound(manager, "never-existed");

        Assert.Contains(evictedId, evictedAnswer, StringComparison.Ordinal);
        Assert.Contains("closed to make room", evictedAnswer, StringComparison.Ordinal);
        Assert.Contains("get_query_store_top", evictedAnswer, StringComparison.Ordinal);
        Assert.DoesNotContain("not found", evictedAnswer, StringComparison.Ordinal);
        Assert.Contains("not found", unknownAnswer, StringComparison.Ordinal);

        // A tool reaches the same answer through its session lookup.
        Assert.Equal(evictedAnswer, McpPlanTools.GetPlanWarnings(manager, operations, evictedId));
    }

    [Fact]
    public void EvictingASession_ReturnsItsRetainedBytesToTheBudget()
    {
        // 15 MiB of source is 30 MiB of retained estimate, so two fit in the 64 MiB budget and a third does not.
        const long sourceBytes = 15L * 1024 * 1024;
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "big", 2, sourceBytes);

        var evictedByThird = OpenMcpCall(manager, operations, "third", 1, sourceBytes);
        var evictedByFourth = OpenMcpCall(manager, operations, "fourth", 1, sourceBytes);

        Assert.Equal(["big-0"], evictedByThird);
        Assert.Equal(["big-1"], evictedByFourth);
        Assert.Equal(2, manager.GetAllSessions().Count);
    }

    [Fact]
    public void ACall_NeverEvictsThePlansItJustOpened_AndSaysWhyWhenThereIsNoRoom()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        const int desktopTabs = 3;
        for (var tab = 0; tab < desktopTabs; tab++)
            manager.Register(Detached($"tab-{tab}", "file"));

        // One call asks for more plans than the catalog holds beside the desktop tabs.
        var ex = Assert.Throws<InvalidOperationException>(
            () => OpenMcpCall(manager, operations, "own", PlanOperations.DefaultMaxSessions));

        Assert.Contains("No room", ex.Message, StringComparison.Ordinal);
        Assert.Equal(PlanOperations.DefaultMaxSessions, manager.GetAllSessions().Count);
        for (var tab = 0; tab < desktopTabs; tab++)
            Assert.NotNull(manager.GetSession($"tab-{tab}"));
        Assert.NotNull(manager.GetSession("own-0"));
        Assert.False(manager.WasEvicted("own-0"));
    }

    [Fact]
    public void APlanLargerThanTheWholeBudget_ClosesNothing_AndSaysItIsTooLarge()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "keep", 3);

        // 16 MiB of source is 32 MiB of estimate, and 10000 operators add 40 MiB: over the 64 MiB budget alone.
        var oversized = Detached("oversized", "query-store");
        var root = new PlanViewer.Core.Output.OperatorResult();
        for (var index = 0; index < 10_000; index++)
            root.Children.Add(new PlanViewer.Core.Output.OperatorResult());
        oversized.Analysis!.Statements.Add(new PlanViewer.Core.Output.StatementResult { OperatorTree = root });
        var evicted = new List<string>();

        var ex = Assert.Throws<InvalidOperationException>(
            () => McpQueryStoreTools.AdmitMcpSession(
                manager,
                operations,
                oversized,
                16L * 1024 * 1024,
                new HashSet<string>(StringComparer.Ordinal),
                evicted,
                Token));

        Assert.Contains("too large", ex.Message, StringComparison.Ordinal);
        Assert.Empty(evicted);
        Assert.Equal(3, manager.GetAllSessions().Count);
        for (var index = 0; index < 3; index++)
        {
            Assert.NotNull(manager.GetSession($"keep-{index}"));
            Assert.False(manager.WasEvicted($"keep-{index}"));
        }
        Assert.Null(manager.GetSession("oversized"));
    }

    [Fact]
    public void ADuplicateSessionId_ClosesNothing_AndReportsTheRealError()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "keep", 3);
        var evicted = new List<string>();

        var ex = Assert.Throws<InvalidOperationException>(
            () => McpQueryStoreTools.AdmitMcpSession(
                manager,
                operations,
                Detached("keep-1", "query-store"),
                0,
                new HashSet<string>(StringComparer.Ordinal),
                evicted,
                Token));

        Assert.Contains("already registered", ex.Message, StringComparison.Ordinal);
        Assert.Empty(evicted);
        Assert.Equal(3, manager.GetAllSessions().Count);
        for (var index = 0; index < 3; index++)
            Assert.False(manager.WasEvicted($"keep-{index}"));
    }

    [Fact]
    public void AFullCatalogOfDesktopTabs_IsNeverEvicted()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        for (var tab = 0; tab < PlanOperations.DefaultMaxSessions; tab++)
            manager.Register(Detached($"tab-{tab}", "file"));

        Assert.Throws<InvalidOperationException>(() => OpenMcpCall(manager, operations, "mcp", 1));

        Assert.Equal(PlanOperations.DefaultMaxSessions, manager.GetAllSessions().Count);
        Assert.All(manager.GetAllSessions(), session => Assert.Equal("file", session.Source));
    }

    [Fact]
    public void ASessionClosedByAnotherPath_IsNotRememberedAsEvicted()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "closed", 1);

        Assert.True(operations.Close("closed-0"));

        Assert.False(manager.WasEvicted("closed-0"));
        Assert.Null(manager.EvictOldestMcpOwned(operations, null));
    }

    [Fact]
    public async Task GetQueryStoreTop_RejectsAnUnknownOrderBy_WithTheAcceptedList()
    {
        var manager = new PlanSessionManager();

        var answer = await McpQueryStoreTools.GetQueryStoreTop(
            manager,
            new PlanOperations(manager),
            new ConnectionStore(),
            new InMemoryCredentialService(),
            "server",
            "database",
            Token,
            order_by: "cpu_time");

        Assert.StartsWith("Invalid order_by value 'cpu_time'", answer, StringComparison.Ordinal);
        foreach (var accepted in QueryStoreService.OrderByValues)
            Assert.Contains(accepted, answer, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOrderByList_IsOneListForTheCliAndTheMcpTool()
    {
        Assert.True(QueryStoreService.IsKnownOrderBy("avg-physical-reads"));
        Assert.True(QueryStoreService.IsKnownOrderBy("CPU"));
        Assert.False(QueryStoreService.IsKnownOrderBy("logical-reads"));
        Assert.False(QueryStoreService.IsKnownOrderBy(null));
        Assert.Same(QueryStoreService.OrderByValues, PlanViewer.Cli.Commands.QueryStoreCommand.OrderByValues);
    }

    [Fact]
    public void TheDesktopInstructions_CarryTheDataNotInstructionsSentence()
    {
        Assert.Contains(CollectedTextNotice.Sentence, McpInstructions.Text, StringComparison.Ordinal);
    }
}
