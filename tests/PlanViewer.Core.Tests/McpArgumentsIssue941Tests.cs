using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using CorePlanSession = PlanViewer.Core.Models.PlanSession;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What an MCP client is told when a call cannot do what it asked (#941): which argument is missing or
/// of the wrong type, what a Query Store hash has to look like, and why a Query Store plan had no room.
/// </summary>
[Collection("SettingsFileStore serial")]
public class McpArgumentsIssue941Tests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<List<CallToolResult>> CallAsync(
        params (string Tool, string ArgumentsJson)[] calls)
    {
        await using var server = await McpHostServiceTests.RunningServer.StartAsync(Token, new OneSavedConnection());
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = server.Address,
                TransportMode = HttpTransportMode.StreamableHttp
            }),
            cancellationToken: Token);

        var results = new List<CallToolResult>();
        foreach (var (tool, json) in calls)
        {
            var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
                .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
            results.Add(await client.CallToolAsync(tool, arguments, cancellationToken: Token));
        }

        return results;
    }

    private static string TextOf(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(result.Content[0]).Text;

    [Theory]
    [InlineData("analyze_plan", "{}", "session_id", "string")]
    [InlineData("analyze_plan", """{"session_id":null}""", "session_id", "string")]
    [InlineData("analyze_plan", """{"session_id":5}""", "session_id", "string")]
    [InlineData("get_expensive_operators", """{"session_id":"a","top":"five"}""", "top", "integer")]
    [InlineData("get_expensive_operators", """{"session_id":"a","top":2.5}""", "top", "integer")]
    [InlineData("get_expensive_operators", """{"session_id":"a","top":null}""", "top", "integer")]
    [InlineData("get_expensive_operators", """{"session_id":"a","top":3000000000}""", "top", "integer")]
    [InlineData("get_query_store_top", """{"connection_name":"a"}""", "database", "string")]
    [InlineData("get_query_store_top", """{"connection_name":"a","database":"b","escape_brackets":"yes"}""",
        "escape_brackets", "boolean")]
    public async Task ABadArgument_IsNamedWithWhatItShouldBe(string tool, string json, string argument, string type)
    {
        var result = Assert.Single(await CallAsync((tool, json)));

        Assert.True(result.IsError);
        var text = TextOf(result);
        Assert.Contains($"'{argument}'", text, StringComparison.Ordinal);
        Assert.Contains(type, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAnswerNeverRepeatsTheValue_AndNamesEveryBadArgument()
    {
        var result = Assert.Single(await CallAsync(
            ("get_expensive_operators", """{"top":"hunter2-do-not-echo"}""")));

        var text = TextOf(result);
        Assert.Contains("'session_id'", text, StringComparison.Ordinal);
        Assert.Contains("'top'", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// An extra argument is ignored, a number may come as a string, and a null stands for "not given"
    /// where the argument can be null.
    /// </summary>
    [Fact]
    public async Task AnExtraArgument_ANumberAsAString_AndANull_AreAccepted()
    {
        var results = await CallAsync(
            ("get_expensive_operators", """{"session_id":"a"}"""),
            ("get_expensive_operators", """{"session_id":"a","top":"5","no_such_argument":[1,2]}"""),
            ("get_plan_warnings", """{"session_id":"a","severity":null}"""),
            ("get_query_store_top",
                """{"connection_name":"no-such","database":"b","query_id":null,"top":"3","module":null,"order_by":"cpu"}"""));

        foreach (var result in results)
            Assert.NotEqual(true, result.IsError);
        const string nothingLoaded = "No plans are currently loaded in the application.";
        Assert.Equal(nothingLoaded, TextOf(results[0]));
        Assert.Equal(nothingLoaded, TextOf(results[1]));
        Assert.Equal(nothingLoaded, TextOf(results[2]));
        AssertNoSuchConnection("no-such", TextOf(results[3]));
    }

    /* A list of its own: the saved connections are whatever the machine, or another test, left. */
    private sealed class OneSavedConnection : ConnectionStore
    {
        public override List<ServerConnection> Load() => [new() { ServerName = "the-saved-one" }];
    }

    private sealed class NoSavedConnections : ConnectionStore
    {
        public override List<ServerConnection> Load() => [];
    }

    [Fact]
    public async Task WithNoSavedConnections_TheAnswerSaysToAddOne()
    {
        const string addOne = "No saved connections. Add a connection in the application via the query editor toolbar.";

        Assert.Equal(addOne, McpPlanTools.GetConnections(new NoSavedConnections()));
        Assert.Equal(addOne, await TopByQueryHashAsync("", new NoSavedConnections()));
    }

    private static void AssertNoSuchConnection(string name, string answer) =>
        Assert.StartsWith($"Connection '{name}' not found. Available: the-saved-one", answer, StringComparison.Ordinal);

    private static Task<string> TopByQueryHashAsync(string hash, ConnectionStore? saved = null) =>
        McpQueryStoreTools.GetQueryStoreTop(
            new PlanSessionManager(),
            new PlanOperations(new PlanSessionManager()),
            saved ?? new OneSavedConnection(),
            new InMemoryCredentialService(),
            "no-such-connection",
            "database",
            Token,
            query_hash: hash);

    [Theory]
    [InlineData("zzz")]
    [InlineData("0x1AB2C3D4")]
    [InlineData("0xDBFFDA1D3DCDE8ZZ")]
    public async Task ABadQueryHash_IsRefusedByName_BeforeAnyConnection(string hash)
    {
        var answer = await TopByQueryHashAsync(hash);

        Assert.Contains("query_hash", answer, StringComparison.Ordinal);
        Assert.Contains("16 hex digits", answer, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DBFFDA1D3DCDE822")]
    [InlineData(" 0xDBFFDA1D3DCDE822 ")]
    [InlineData("")]
    public async Task AGoodQueryHash_GoesOnToTheConnection(string hash)
    {
        var answer = await TopByQueryHashAsync(hash);

        AssertNoSuchConnection("no-such-connection", answer);
    }

    private static CorePlanSession Detached(string sessionId) => new()
    {
        SessionId = sessionId,
        Label = sessionId,
        Source = "query-store",
        Plan = new PlanViewer.Core.Models.ParsedPlan(),
        Analysis = new PlanViewer.Core.Output.AnalysisResult { PlanSource = "query-store" }
    };

    /* Two calls run at once and the first fills the application. The second cannot close the plans of a
       call that runs beside it, and says that is why. */
    [Fact]
    public void RoomHeldByALoadRunningBesideThisOne_IsSaidSo_AndARetryGetsIn()
    {
        var manager = new PlanSessionManager();
        var operations = new PlanOperations(manager);
        var first = manager.BeginMcpCall();
        var second = manager.BeginMcpCall();
        for (var index = 0; index < PlanOperations.DefaultMaxSessions; index++)
        {
            McpQueryStoreTools.AdmitMcpSession(
                manager, operations, Detached($"a-{index}"), 0, first, new List<string>(), Token);
        }

        var error = Assert.Throws<InvalidOperationException>(() => McpQueryStoreTools.AdmitMcpSession(
            manager, operations, Detached("b"), 0, second, new List<string>(), Token));

        Assert.Contains("another Query Store load", error.Message, StringComparison.Ordinal);
        Assert.Contains("again", error.Message, StringComparison.Ordinal);

        var retry = manager.BeginMcpCall();
        var evicted = new List<string>();
        McpQueryStoreTools.AdmitMcpSession(manager, operations, Detached("b"), 0, retry, evicted, Token);
        Assert.Equal(["a-0"], evicted);
    }

    private const string Posts = "SELECT @n = COUNT_BIG(*) FROM dbo.Posts WHERE Score > @a;";

    [Theory]
    [InlineData("(@n bigint,@a int)", "@n bigint, @a int")]
    [InlineData("(@n decimal(10,2),@a nvarchar(max))", "@n decimal(10,2), @a nvarchar(max)")]
    [InlineData("(@n [dbo].[My Type],@a numeric(18, 0))", "@n [dbo].[My Type], @a numeric(18, 0)")]
    public void ALocalVariable_IsDeclaredFromTheStatementsParameterList(string prefix, string declarations)
    {
        var script = ReproScriptBuilder.BuildReproScript(prefix + Posts, "db", planXml: null, isolationLevel: null);

        Assert.Contains($"N'{declarations}',", script, StringComparison.Ordinal);
        Assert.Contains("@n = ?", script, StringComparison.Ordinal);
        Assert.Contains("@a = ?", script, StringComparison.Ordinal);
        Assert.Contains("Parameters with missing values (set to ?): @n, @a.", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Variables in query without values", script, StringComparison.Ordinal);
    }

    /* The list comes off a server. A type that is not a plain type name is not copied into the script. */
    [Theory]
    [InlineData("(@n int = 5,@a int)")]
    [InlineData("(@n dbo.Ids READONLY,@a int)")]
    [InlineData("(@n int /* x */ NULL,@a int)")]
    public void ATypeThatIsNotAPlainName_IsNotDeclared_AndTheOthersStillAre(string prefix)
    {
        var script = ReproScriptBuilder.BuildReproScript(prefix + Posts, "db", planXml: null, isolationLevel: null);

        Assert.Contains("Variables in query without values: @n.", script, StringComparison.Ordinal);
        Assert.Contains("N'@a int',", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("(@n int'; DROP TABLE dbo.x; --,@a int)")]
    [InlineData("(@n int */ DROP TABLE dbo.x /*,@a int)")]
    [InlineData("(@n int; DROP TABLE dbo.x,@a int)")]
    public void HostileTextInTheList_NeverReachesTheScript(string prefix)
    {
        var script = ReproScriptBuilder.BuildReproScript(prefix + Posts, "db", planXml: null, isolationLevel: null);

        Assert.DoesNotContain("DROP", script, StringComparison.Ordinal);
        Assert.DoesNotContain("@n = ?", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ANameInThePlansParameterListIsNotDeclaredAgainFromTheStatementsList()
    {
        var planXml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plans", "key_lookup_plan.sqlplan"));

        var script = ReproScriptBuilder.BuildReproScript(
            "(@n bigint,@1 smallint,@2 nvarchar(4000))SELECT @n = COUNT_BIG(*) FROM dbo.Users AS u " +
            "WHERE u.Reputation = @1 AND u.DisplayName = @2;",
            "db", planXml, isolationLevel: null);

        Assert.Contains("N'@2 nvarchar(4000), @1 smallint, @n bigint',", script, StringComparison.Ordinal);
        Assert.Contains("@1 = 942", script, StringComparison.Ordinal);
        Assert.Contains("@n = ?", script, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryOrderByValue_HasItsNumberInThePlanRow()
    {
        var plan = new PlanViewer.Core.Models.QueryStorePlan
        {
            CountExecutions = 4,
            TotalCpuTimeUs = 8000, AvgCpuTimeUs = 2000,
            TotalDurationUs = 12000, AvgDurationUs = 3000,
            TotalLogicalIoReads = 40, AvgLogicalIoReads = 10,
            TotalLogicalIoWrites = 44, AvgLogicalIoWrites = 11,
            TotalPhysicalIoReads = 48, AvgPhysicalIoReads = 12,
            TotalMemoryGrantPages = 1024, AvgMemoryGrantPages = 256
        };
        var fields = new Dictionary<string, (string Field, double Value)>
        {
            ["cpu"] = ("total_cpu_ms", 8),
            ["avg-cpu"] = ("avg_cpu_ms", 2),
            ["duration"] = ("total_duration_ms", 12),
            ["avg-duration"] = ("avg_duration_ms", 3),
            ["reads"] = ("total_logical_reads", 40),
            ["avg-reads"] = ("avg_logical_reads", 10),
            ["writes"] = ("total_logical_writes", 44),
            ["avg-writes"] = ("avg_logical_writes", 11),
            ["physical-reads"] = ("total_physical_reads", 48),
            ["avg-physical-reads"] = ("avg_physical_reads", 12),
            ["memory"] = ("total_memory_mb", 8),
            ["avg-memory"] = ("avg_memory_mb", 2),
            ["executions"] = ("executions", 4)
        };

        foreach (var loadError in new[] { null, "no room" })
        {
            var row = JsonSerializer.SerializeToElement(
                McpQueryStoreTools.PlanRow(plan, "id", "label", 0, 0, loadError));

            foreach (var orderBy in QueryStoreService.OrderByValues)
                Assert.Equal(fields[orderBy].Value, row.GetProperty(fields[orderBy].Field).GetDouble());
            Assert.Equal(loadError is null, row.GetProperty("loaded").GetBoolean());
        }
    }

    /* Get Actual Plan and Run Repro run what this builds. A variable with no value was not declared
       there, so the server refused the query. It must not start sending a ? instead. */
    [Fact]
    public void TheScriptThatGetsRun_IsNotChangedByTheStatementsParameterList()
    {
        var (_, query) = ReproScriptBuilder.BuildExecutionScripts(
            "(@n bigint,@a int)" + Posts, "db", planXml: null, isolationLevel: null, isAzureSqlDb: false);

        Assert.Equal(Posts, query);
    }
}
