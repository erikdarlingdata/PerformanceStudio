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

    private static CorePlanSession Detached(string sessionId, string source, string? queryText = null) => new()
    {
        SessionId = sessionId,
        Label = sessionId,
        Source = source,
        Plan = new PlanViewer.Core.Models.ParsedPlan(),
        Analysis = new PlanViewer.Core.Output.AnalysisResult { PlanSource = source },
        QueryText = queryText
    };

    private static List<string> OpenMcpCall(
        PlanSessionManager manager,
        PlanOperations operations,
        string prefix,
        int count,
        long sourceBytes = 0)
    {
        var evictCeiling = manager.BeginMcpCall();
        var evicted = new List<string>();
        for (var index = 0; index < count; index++)
        {
            McpQueryStoreTools.AdmitMcpSession(
                manager,
                operations,
                Detached($"{prefix}-{index}", "query-store"),
                sourceBytes,
                evictCeiling,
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
                manager.BeginMcpCall(),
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
                manager.BeginMcpCall(),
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
        Assert.Null(manager.EvictOldestMcpOwned(operations, long.MaxValue));
    }

    [Fact]
    public void WhenClosingEveryEarlierPlanCannotMakeRoom_NothingIsClosed()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "old", 3);

        // The desktop registers its tabs without the cap: 32 tabs and 3 MCP plans make 35 sessions.
        // Closing all 3 leaves 32, which is still full.
        for (var tab = 0; tab < PlanOperations.DefaultMaxSessions; tab++)
            manager.Register(Detached($"tab-{tab}", "file"));

        var ex = Assert.Throws<InvalidOperationException>(() => OpenMcpCall(manager, operations, "new", 1));

        Assert.Equal(McpQueryStoreTools.NoRoomMessage, ex.Message);
        Assert.Equal(PlanOperations.DefaultMaxSessions + 3, manager.GetAllSessions().Count);
        for (var index = 0; index < 3; index++)
        {
            Assert.NotNull(manager.GetSession($"old-{index}"));
            Assert.False(manager.WasEvicted($"old-{index}"));
        }
    }

    [Fact]
    public void WhenThisCallsOwnPlansFillTheBudget_EarlierPlansAreNotClosed()
    {
        // 15 MiB of source is 30 MiB of estimate. The earlier plan holds 2 MiB; this call's first two
        // plans hold 60 MiB; a third would need 30 MiB more and closing the 2 MiB plan cannot make that fit.
        const long sourceBytes = 15L * 1024 * 1024;
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "old", 1, 1024 * 1024);

        var ex = Assert.Throws<InvalidOperationException>(
            () => OpenMcpCall(manager, operations, "own", 3, sourceBytes));

        Assert.Equal(McpQueryStoreTools.NoRoomMessage, ex.Message);
        Assert.NotNull(manager.GetSession("old-0"));
        Assert.False(manager.WasEvicted("old-0"));
        Assert.NotNull(manager.GetSession("own-0"));
        Assert.NotNull(manager.GetSession("own-1"));
        Assert.Null(manager.GetSession("own-2"));
        Assert.Equal(3, manager.GetAllSessions().Count);
    }

    [Fact]
    public void TwoCallsRunningAtOnce_NeverCloseEachOthersPlans()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "old", 2);

        // Both calls start before either opens a plan, then they take turns.
        var ceilingA = manager.BeginMcpCall();
        var ceilingB = manager.BeginMcpCall();
        var evictedA = new List<string>();
        var evictedB = new List<string>();
        const int fill = (PlanOperations.DefaultMaxSessions - 2) / 2;
        for (var index = 0; index < fill; index++)
        {
            McpQueryStoreTools.AdmitMcpSession(
                manager, operations, Detached($"a-{index}", "query-store"), 0, ceilingA, evictedA, Token);
            McpQueryStoreTools.AdmitMcpSession(
                manager, operations, Detached($"b-{index}", "query-store"), 0, ceilingB, evictedB, Token);
        }

        Assert.Equal(PlanOperations.DefaultMaxSessions, manager.GetAllSessions().Count);

        // The catalog is full. Each call may close one earlier plan; after that only plans of the
        // other running call are left, and those are out of reach.
        McpQueryStoreTools.AdmitMcpSession(
            manager, operations, Detached("a-extra", "query-store"), 0, ceilingA, evictedA, Token);
        McpQueryStoreTools.AdmitMcpSession(
            manager, operations, Detached("b-extra", "query-store"), 0, ceilingB, evictedB, Token);
        Assert.Equal(["old-0"], evictedA);
        Assert.Equal(["old-1"], evictedB);

        var exA = Assert.Throws<InvalidOperationException>(() => McpQueryStoreTools.AdmitMcpSession(
            manager, operations, Detached("a-more", "query-store"), 0, ceilingA, evictedA, Token));
        var exB = Assert.Throws<InvalidOperationException>(() => McpQueryStoreTools.AdmitMcpSession(
            manager, operations, Detached("b-more", "query-store"), 0, ceilingB, evictedB, Token));

        Assert.Equal(McpQueryStoreTools.HeldByAnotherLoadMessage, exA.Message);
        Assert.Equal(McpQueryStoreTools.HeldByAnotherLoadMessage, exB.Message);
        Assert.Equal(["old-0"], evictedA);
        Assert.Equal(["old-1"], evictedB);
        for (var index = 0; index < fill; index++)
        {
            Assert.NotNull(manager.GetSession($"a-{index}"));
            Assert.NotNull(manager.GetSession($"b-{index}"));
            Assert.False(manager.WasEvicted($"a-{index}"));
            Assert.False(manager.WasEvicted($"b-{index}"));
        }
        Assert.NotNull(manager.GetSession("a-extra"));
        Assert.NotNull(manager.GetSession("b-extra"));
        Assert.Equal(PlanOperations.DefaultMaxSessions, manager.GetAllSessions().Count);
    }

    [Fact]
    public void ACallStartedLater_CanCloseEarlierPlans_ButNotThoseOpenedSinceItStarted()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "old", PlanOperations.DefaultMaxSessions - 1);
        var ceiling = manager.BeginMcpCall();
        OpenMcpCall(manager, operations, "other", 1);

        Assert.Equal(
            Enumerable.Range(0, PlanOperations.DefaultMaxSessions - 1).Select(index => $"old-{index}").ToArray(),
            manager.GetEvictableMcpSessions(ceiling).ToArray());
        Assert.DoesNotContain("other-0", manager.GetEvictableMcpSessions(ceiling));
        Assert.Contains("other-0", manager.GetEvictableMcpSessions(manager.BeginMcpCall()));
    }

    [Fact]
    public void TheQueryText_IsChargedToTheBudget_AndGivenBackOnceOnClose()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        const int sourceBytes = 1000;
        const int queryTextLength = 100_000;

        var withoutText = Detached("plain", "query-store");
        var withText = Detached("long", "query-store", new string('x', queryTextLength));
        var plainEstimate = PlanOperations.EstimateSnapshotBytes(withoutText, sourceBytes, Token);
        var longEstimate = PlanOperations.EstimateSnapshotBytes(withText, sourceBytes, Token);
        Assert.Equal(plainEstimate + (2L * queryTextLength), longEstimate);

        Assert.Equal(0, operations.RetainedEstimateBytes);
        operations.AdmitSnapshot(withText, sourceBytes, Token);
        Assert.Equal(longEstimate, operations.RetainedEstimateBytes);

        Assert.True(operations.Close("long"));
        Assert.Equal(0, operations.RetainedEstimateBytes);
        Assert.False(operations.Close("long"));
        Assert.Equal(0, operations.RetainedEstimateBytes);
    }

    [Fact]
    public void AHugeQueryText_CountsTowardTheWholeBudgetLimit()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        OpenMcpCall(manager, operations, "keep", 2);
        var evicted = new List<string>();

        // 40 million characters are 80 MB of estimate, over the 64 MiB budget on their own.
        var ex = Assert.Throws<InvalidOperationException>(() => McpQueryStoreTools.AdmitMcpSession(
            manager,
            operations,
            Detached("huge", "query-store", new string('x', 40_000_000)),
            0,
            manager.BeginMcpCall(),
            evicted,
            Token));

        Assert.Contains("too large", ex.Message, StringComparison.Ordinal);
        Assert.Empty(evicted);
        Assert.Equal(2, manager.GetAllSessions().Count);
    }

    [Fact]
    public void APlanOverTheByteLimit_IsRefusedBeforeAnyParsing_WithAFixedMessage()
    {
        // Under the parser's character limit but over the byte limit: three bytes a character.
        var multiByte = new string('€', 6_000_000);
        Assert.True(multiByte.Length < PlanXml.MaxCharacters);
        var ascii = new string('a', (int)PlanOperations.DefaultMaxPlanFileBytes + 1);

        var multiByteEx = Assert.Throws<InvalidOperationException>(() => McpQueryStoreTools.MeasurePlanXml(multiByte));
        var asciiEx = Assert.Throws<InvalidOperationException>(() => McpQueryStoreTools.MeasurePlanXml(ascii));

        Assert.Equal(McpQueryStoreTools.PlanTooLargeMessage, multiByteEx.Message);
        Assert.Equal(McpQueryStoreTools.PlanTooLargeMessage, asciiEx.Message);
        Assert.Equal(15_000_000, McpQueryStoreTools.MeasurePlanXml(new string('€', 5_000_000)));
        Assert.Equal(3, McpQueryStoreTools.MeasurePlanXml("abc"));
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
    public void AnEmptyFetchWithoutFilters_SaysThereIsNoQueryStoreData()
    {
        const string expected = "No Query Store data found in [db1] for the last 168 hours.";

        Assert.Equal(expected, McpQueryStoreTools.NoPlansMessage("db1", 168, null));
        // A filter object whose values the query ignores narrows nothing.
        Assert.Equal(expected, McpQueryStoreTools.NoPlansMessage("db1", 168, new PlanViewer.Core.Models.QueryStoreFilter
        {
            MinExecutions = 0,
            MinCpuMs = -1,
            QueryTextSearch = "  ",
            IncludeQueryIds = [],
        }));
    }

    [Fact]
    public void AnEmptyFetchWithFilters_SaysNoQueryMatchedAndNamesTheFilters()
    {
        var answer = McpQueryStoreTools.NoPlansMessage("db1", 24, new PlanViewer.Core.Models.QueryStoreFilter
        {
            QueryId = 7,
            MinExecutions = 1_000_000,
            ExecutionTypeDescs = ["Aborted", "Exception"],
            IgnorePlanIds = [3],
            EscapeBrackets = true,
        });

        Assert.Equal(
            "No query in [db1] matched the filters (query_id, execution_type, min_executions, ignore_plan_ids) in the last 24 hours.",
            answer);
        Assert.DoesNotContain("No Query Store data", answer, StringComparison.Ordinal);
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
