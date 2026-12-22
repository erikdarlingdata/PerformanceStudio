using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The server and database facts are read in parts, so that a part the server refuses costs only
/// its own values (#834): the hardware needs VIEW SERVER STATE, and SQL Server 2016 has no
/// <c>is_value_default</c> on its database scoped configurations.
/// </summary>
public class ServerMetadataServiceTests
{
    private const string Sql2016 = "13.00.6300";

    [Fact]
    public async Task ALoginWithoutViewServerStateLosesOnlyTheHardware()
    {
        var server = new FakeSqlServer("16.00.4000") { DeniesServerState = true };

        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            server, TestContext.Current.CancellationToken);

        Assert.Equal("16.0.4000.1", metadata.ProductVersion);
        Assert.Equal("Developer Edition (64-bit)", metadata.Edition);
        Assert.Equal(8, metadata.MaxDop);
        Assert.Equal(50, metadata.CostThresholdForParallelism);
        Assert.Equal(4096, metadata.MaxServerMemoryMB);
        Assert.Equal(0, metadata.CpuCount);
        Assert.Equal(0, metadata.PhysicalMemoryMB);
        Assert.True(metadata.HardwareUnavailable);
        // What the Query Store screens ask before they show wait stats.
        Assert.True(metadata.SupportsQueryStoreWaitStats);
    }

    [Fact]
    public async Task TheHardwareIsReadWhenTheLoginMayReadIt()
    {
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            new FakeSqlServer("16.00.4000"), TestContext.Current.CancellationToken);

        Assert.Equal(16, metadata.CpuCount);
        Assert.Equal(65536, metadata.PhysicalMemoryMB);
        Assert.False(metadata.HardwareUnavailable);
        Assert.Equal(8, metadata.MaxDop);
    }

    [Fact]
    public async Task On2016OnlyTheSettingsThatDifferFromTheirDefaultsAreListed()
    {
        var server = new FakeSqlServer(Sql2016)
        {
            ScopedRows =
            {
                ("MAXDOP", "4", null),
                ("LEGACY_CARDINALITY_ESTIMATION", "0", "0"),
                ("PARAMETER_SNIFFING", "0", null),
                ("QUERY_OPTIMIZER_HOTFIXES", "0", "1"),
                // Its default is not known, so nothing says that somebody set it.
                ("A_LATER_SETTING", "1", null)
            }
        };

        var db = await ReadDatabase(server);

        Assert.Equal(
            new[] { "MAXDOP", "PARAMETER_SNIFFING", "QUERY_OPTIMIZER_HOTFIXES" },
            db.NonDefaultScopedConfigs.Select(c => c.Name));
        Assert.Equal("1", db.NonDefaultScopedConfigs[2].ValueForSecondary);
        AssertDatabaseSettings(db);
    }

    [Fact]
    public async Task On2016ADatabaseLeftAtTheDefaultsListsNothing()
    {
        var server = new FakeSqlServer(Sql2016)
        {
            ScopedRows =
            {
                ("MAXDOP", "0", null),
                ("LEGACY_CARDINALITY_ESTIMATION", "0", null),
                ("PARAMETER_SNIFFING", "1", null),
                ("QUERY_OPTIMIZER_HOTFIXES", "0", null)
            }
        };

        var db = await ReadDatabase(server);

        Assert.Empty(db.NonDefaultScopedConfigs);
        AssertDatabaseSettings(db);
    }

    [Theory]
    [InlineData("12.00.2000")] // Azure SQL Database and Managed Instance
    [InlineData("14.00.3500")]
    [InlineData("16.00.4000")]
    public async Task LaterVersionsAndAzureListWhatTheServerMarksAsNotDefault(string version)
    {
        // The server filters on is_value_default, so every row it returns is listed as it is.
        var server = new FakeSqlServer(version) { ScopedRows = { ("IDENTITY_CACHE", "0", null) } };

        var db = await ReadDatabase(server);

        Assert.Equal("IDENTITY_CACHE", Assert.Single(db.NonDefaultScopedConfigs).Name);
        Assert.Contains("is_value_default = 0", server.LastQuery);
    }

    [Fact]
    public async Task TheDatabaseIsFoundWhenItsIdsDiffer()
    {
        var db = await ReadDatabase(new FakeSqlServer("12.00.2000") { DatabaseIdsDiffer = true });

        Assert.Equal("db", db.Name);
        AssertDatabaseSettings(db);
    }

    [Fact]
    public async Task ADatabaseWithNoRowReadsAsNotAvailable()
    {
        var metadata = Server("16.00.4000");
        metadata.Database = await ReadDatabase(new FakeSqlServer("16.00.4000") { DatabaseRowMissing = true });

        var result = Analyze(metadata);

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture);
        Assert.Contains("  Database: not available", text);
        Assert.DoesNotContain("compat 0", text);
        Assert.DoesNotContain("Auto create stats", text);
        Assert.Equal("not available", Json(result).GetProperty("database_note").GetString());
        HeadlessUi.Run(() =>
        {
            var lines = AdviceLines(result);
            Assert.Equal("not available", lines[lines.IndexOf("Database") + 1]);
        });
    }

    [Fact]
    public async Task ADatabaseWithNoRowKeepsTheScopedConfigsThatWereRead()
    {
        var server = new FakeSqlServer("16.00.4000") { DatabaseRowMissing = true };
        server.ScopedRows.Add(("MAXDOP", "4", null));
        var metadata = Server("16.00.4000");
        metadata.Database = await ReadDatabase(server);

        var result = Analyze(metadata);

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture).ReplaceLineEndings("\n");
        Assert.Contains("  Database: not available\n  Non-default scoped configs:\n    MAXDOP = 4\n", text);
        var json = Json(result);
        Assert.Equal("not available", json.GetProperty("database_note").GetString());
        var config = Assert.Single(json.GetProperty("non_default_scoped_configs").EnumerateArray());
        Assert.Equal("MAXDOP", config.GetProperty("name").GetString());
        Assert.False(json.TryGetProperty("non_default_scoped_configs_note", out _));
        HeadlessUi.Run(() => Assert.Contains("MAXDOP = 4", AdviceLines(result)));
    }

    [Fact]
    public async Task ADatabaseWithNoRowAndRefusedScopedConfigsSaysBoth()
    {
        var metadata = Server("16.00.4000");
        metadata.Database = await ReadDatabase(
            new FakeSqlServer("16.00.4000") { DatabaseRowMissing = true, RefusesScopedConfigs = true });

        var result = Analyze(metadata);

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture);
        Assert.Contains("  Database: not available", text);
        Assert.Contains("  Database scoped configs: could not be read", text);
        Assert.Equal("could not be read", Json(result).GetProperty("non_default_scoped_configs_note").GetString());
        HeadlessUi.Run(() =>
        {
            var lines = AdviceLines(result);
            Assert.Equal("could not be read", lines[lines.IndexOf("Scoped configs") + 1]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePlanViewersServerContextCardSaysTheDatabaseIsNotAvailable(bool refusesScopedConfigs)
    {
        var metadata = Server("16.00.4000");
        metadata.Database = await ReadDatabase(new FakeSqlServer("16.00.4000")
        {
            DatabaseRowMissing = true,
            RefusesScopedConfigs = refusesScopedConfigs
        });

        HeadlessUi.Run(() =>
        {
            var lines = ServerContextLines(metadata);

            Assert.Equal("not available", lines[lines.IndexOf("Database") + 1]);
            Assert.Equal(refusesScopedConfigs, lines.Contains("Scoped configs"));
            Assert.DoesNotContain(lines, line => line.Contains("compat"));
        });
    }

    [Fact]
    public async Task AFailedScopedReadKeepsTheDatabaseSettings()
    {
        var server = new FakeSqlServer("16.00.4000") { RefusesScopedConfigs = true };

        var db = await ReadDatabase(server);

        Assert.Empty(db.NonDefaultScopedConfigs);
        Assert.True(db.ScopedConfigsUnavailable);
        AssertDatabaseSettings(db);
    }

    [Fact]
    public async Task AServerBeforeScopedSettingsIsNotAskedForThemAndSaysNothing()
    {
        var server = new FakeSqlServer("12.00.6000");

        var db = await ReadDatabase(server);

        Assert.DoesNotContain(server.Queries, q => q.Contains("database_scoped_configurations"));
        Assert.False(db.ScopedConfigsUnavailable);
    }

    [Theory]
    [InlineData("sys.configurations")]
    [InlineData("dm_os_sys_info")]
    [InlineData("database_scoped_configurations")]
    public async Task ACancelledReadIsNotTakenForARefusedOne(string cancelled)
    {
        using var cts = new CancellationTokenSource();
        var server = new FakeSqlServer("16.00.4000") { CancelOn = (cancelled, cts, 0) };

        // SqlClient reports the cancel as a SqlException, the type the three reads catch.
        await Assert.ThrowsAsync<SqlException>(async () =>
        {
            await ServerMetadataService.ReadServerMetadataAsync(server, cts.Token);
            await ServerMetadataService.ReadDatabaseMetadataAsync(server, Server("16.00.4000"), cts.Token);
        });
    }

    [Fact]
    public async Task TheReportsSayWhatCouldNotBeRead()
    {
        var result = Analyze(await ReadRefused());

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture);
        Assert.Contains("  Hardware: could not be read", text);
        Assert.Contains("  Database scoped configs: could not be read", text);

        var context = Json(result);
        Assert.Equal("could not be read", context.GetProperty("hardware_note").GetString());
        Assert.Equal(
            "could not be read",
            context.GetProperty("database").GetProperty("non_default_scoped_configs_note").GetString());
    }

    [Fact]
    public async Task TheReportsSayNothingWhenEverythingWasReadAndNothingWasSet()
    {
        var server = new FakeSqlServer("16.00.4000");
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            server, TestContext.Current.CancellationToken);
        metadata.Database = await ReadDatabase(server);

        var result = Analyze(metadata);

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture);
        Assert.DoesNotContain("could not be read", text);
        Assert.DoesNotContain("scoped configs", text);

        var context = Json(result);
        Assert.False(context.TryGetProperty("hardware_note", out _));
        Assert.False(context.GetProperty("database").TryGetProperty("non_default_scoped_configs_note", out _));
    }

    [Fact]
    public async Task TheAdviceCardsSayWhatCouldNotBeRead()
    {
        var result = Analyze(await ReadRefused());

        HeadlessUi.Run(() =>
        {
            var lines = AdviceLines(result);

            Assert.Equal("could not be read", lines[lines.IndexOf("Hardware") + 1]);
            Assert.Equal("could not be read", lines[lines.IndexOf("Scoped configs") + 1]);
        });
    }

    [Fact]
    public async Task ThePlanViewersServerContextCardSaysWhatCouldNotBeRead()
    {
        var metadata = await ReadRefused();

        HeadlessUi.Run(() =>
        {
            var lines = ServerContextLines(metadata);

            Assert.Equal("could not be read", lines[lines.IndexOf("Hardware") + 1]);
            Assert.Equal("could not be read", lines[lines.IndexOf("Scoped configs") + 1]);
        });
    }

    [Fact]
    public void AValueThatDiffersOnTheSecondaryIsLabelledAsTheSecondarys()
    {
        var metadata = Server("16.00.4000");
        metadata.Database = new DatabaseMetadata
        {
            Name = "db",
            NonDefaultScopedConfigs =
            {
                new ScopedConfigItem { Name = "MAXDOP", Value = "0", ValueForSecondary = "4" },
                new ScopedConfigItem { Name = "PARAMETER_SNIFFING", Value = "0", ValueForSecondary = "0" },
                new ScopedConfigItem { Name = "QUERY_OPTIMIZER_HOTFIXES", Value = "1" }
            }
        };

        var result = Analyze(metadata);
        var expected = new[]
        {
            "MAXDOP = 0 (secondary: 4)",
            "PARAMETER_SNIFFING = 0",
            "QUERY_OPTIMIZER_HOTFIXES = 1"
        };

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture)
            .ReplaceLineEndings("\n").Split('\n');
        foreach (var line in expected)
            Assert.Contains("    " + line, text);

        HeadlessUi.Run(() =>
        {
            var lines = AdviceLines(result);
            foreach (var line in expected)
                Assert.Contains(line, lines);
        });
    }

    [Fact]
    public void TheJsonLeavesUnknownHardwareOutAndKeepsKnownHardware()
    {
        var unknown = ServerContextJson(new ServerMetadata { MaxDop = 8 });

        Assert.False(unknown.TryGetProperty("cpu_count", out _));
        Assert.False(unknown.TryGetProperty("physical_memory_mb", out _));
        Assert.Equal(8, unknown.GetProperty("max_dop").GetInt32());

        var known = ServerContextJson(new ServerMetadata { CpuCount = 16, PhysicalMemoryMB = 65536 });

        Assert.Equal(16, known.GetProperty("cpu_count").GetInt32());
        Assert.Equal(65536, known.GetProperty("physical_memory_mb").GetInt64());
    }

    /* A sovereign cloud's host was taken for a box server of version 12: the wait stats hidden
       and the scoped settings not read. */
    [Theory]
    [InlineData(5, "made-up.database.usgovcloudapi.net")]
    [InlineData(5, "made-up.database.chinacloudapi.cn")]
    [InlineData(5, "sql.contoso.example")]
    [InlineData(8, "made-up.a1b2c3.database.windows.net")]
    [InlineData(null, "made-up.database.usgovcloudapi.net")]
    public async Task AnAzureSqlServerHasItsViewsAtVersion12(int? edition, string host)
    {
        var server = AzureServer(edition, host);

        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            server, TestContext.Current.CancellationToken);
        await ServerMetadataService.ReadDatabaseMetadataAsync(
            server, metadata, TestContext.Current.CancellationToken);

        Assert.Equal(edition, metadata.EngineEdition);
        Assert.True(metadata.IsAzure);
        Assert.True(metadata.SupportsQueryStoreWaitStats);
        Assert.Contains(server.Queries, q => q.Contains("database_scoped_configurations"));
        // The host machine's CPUs and memory are not asked for, so none of it has failed.
        Assert.DoesNotContain(server.Queries, q => q.Contains("dm_os_sys_info"));
        Assert.Equal((0, 0L, false),
            (metadata.CpuCount, metadata.PhysicalMemoryMB, metadata.HardwareUnavailable));
    }

    [Fact]
    public async Task TheServersAnswerBeatsAnAzureHostName()
    {
        var server = new FakeSqlServer("16.00.4000") { Host = "made-up.database.windows.net" };

        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            server, TestContext.Current.CancellationToken);

        Assert.False(metadata.IsAzure);
        Assert.Equal((16, 65536L), (metadata.CpuCount, metadata.PhysicalMemoryMB));
    }

    /* Synapse is an Azure service without those two views. */
    [Theory]
    [InlineData(6)]
    [InlineData(11)]
    public async Task SynapseKeepsTheAnswerOfItsVersion(int edition)
    {
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            AzureServer(edition, "made-up.sql.azuresynapse.net"), TestContext.Current.CancellationToken);

        Assert.True(metadata.IsAzure);
        Assert.False(metadata.SupportsScopedConfigs);
        Assert.False(metadata.SupportsQueryStoreWaitStats);
    }

    [Theory]
    [InlineData(3, "fake", true)]
    [InlineData(5, "made-up.database.windows.net", false)]
    [InlineData(8, "made-up.a1b2c3.database.windows.net", false)]
    public async Task TheReportsGiveHardwareOnlyForAServerOfItsOwn(int edition, string host, bool hardware)
    {
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            AzureServer(edition, host), TestContext.Current.CancellationToken);
        var result = Analyze(metadata);

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture);
        Assert.Equal(hardware, text.Contains("Hardware:"));

        var context = Json(result);
        Assert.Equal(hardware, context.TryGetProperty("cpu_count", out _));
        Assert.Equal(!hardware, context.GetProperty("is_azure").GetBoolean());
        // Only an Azure service says which one it is, so a box server's JSON is as it was.
        Assert.Equal(!hardware, context.TryGetProperty("engine_edition", out var named));
        if (!hardware)
            Assert.Equal(edition, named.GetInt32());

        HeadlessUi.Run(() =>
        {
            Assert.Equal(hardware, AdviceLines(result).Contains("Hardware"));
            Assert.Equal(hardware, ServerContextLines(metadata).Contains("Hardware"));
        });
    }

    /* The edition decides what is Azure and whether a script may USE, so a refused settings read
       must not take it along. */
    [Theory]
    [InlineData(3, "fake")]
    [InlineData(5, "sql.contoso.example")]
    [InlineData(8, "sql.contoso.example")]
    public async Task ARefusedSettingsReadKeepsWhatTheServerIs(int edition, string host)
    {
        var server = new FakeSqlServer("16.00.4000")
        {
            EngineEdition = edition,
            Host = host,
            RefusesConfigurations = true
        };

        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            server, TestContext.Current.CancellationToken);

        Assert.Equal((edition, "Developer Edition (64-bit)", edition != 3),
            (metadata.EngineEdition, metadata.Edition, metadata.IsAzure));
        Assert.True(metadata.SettingsUnavailable);
        // The hardware is still read, on a server of one's own.
        Assert.Equal(edition == 3 ? 16 : 0, metadata.CpuCount);
    }

    [Fact]
    public async Task ASettingsErrorThatEndsTheConnectionKeepsWhatTheServerIs()
    {
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            new FakeSqlServer("16.00.4000") { ClosesOnRefusedConfigurations = true },
            TestContext.Current.CancellationToken);

        Assert.Equal((3, "Developer Edition (64-bit)"), (metadata.EngineEdition, metadata.Edition));
        Assert.True(metadata.SettingsUnavailable);
        Assert.True(metadata.HardwareUnavailable);
    }

    [Fact]
    public async Task SettingsThatCouldNotBeReadAreNotReportedAsZero()
    {
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            new FakeSqlServer("16.00.4000") { RefusesConfigurations = true },
            TestContext.Current.CancellationToken);
        var result = Analyze(metadata);

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture);
        Assert.Contains("  Instance settings: could not be read", text);
        Assert.DoesNotContain("MAXDOP:", text);
        Assert.DoesNotContain("Max memory", text);

        var context = Json(result);
        Assert.Equal("could not be read", context.GetProperty("settings_note").GetString());
        Assert.False(context.TryGetProperty("max_dop", out _));
        Assert.False(context.TryGetProperty("cost_threshold_for_parallelism", out _));
        Assert.False(context.TryGetProperty("max_server_memory_mb", out _));

        HeadlessUi.Run(() =>
        {
            var lines = AdviceLines(result);
            Assert.Equal("could not be read", lines[lines.IndexOf("Instance") + 1]);

            var card = ServerContextLines(metadata);
            Assert.Equal("could not be read", card[card.IndexOf("Instance settings") + 1]);
            Assert.DoesNotContain("MAXDOP", card);
            Assert.DoesNotContain("Max memory", card);
        });
    }

    /* A MAXDOP of 0 is a setting, "no limit", and is printed and written as one. */
    [Fact]
    public void AMaxDopOfZeroThatWasReadIsStillReported()
    {
        var result = Analyze(new ServerMetadata { MaxDop = 0 });

        Assert.Contains("MAXDOP: 0", TextFormatter.Format(result, CultureInfo.InvariantCulture));
        Assert.Equal(0, Json(result).GetProperty("max_dop").GetInt32());
        Assert.False(Json(result).TryGetProperty("settings_note", out _));
    }

    [Theory]
    [InlineData(3, "made-up", "Developer Edition")]
    [InlineData(5, "made-up.database.windows.net", "Azure SQL")]
    [InlineData(8, "made-up.a1b2c3.database.windows.net", "Azure SQL")]
    [InlineData(12, "made-up.database.fabric.microsoft.com", "Azure SQL")]
    [InlineData(null, "made-up.database.windows.net", "Azure SQL")]
    // Synapse and the Fabric warehouse read as their own edition string.
    [InlineData(6, "made-up.sql.azuresynapse.net", "Developer Edition")]
    [InlineData(11, "made-up-ondemand.sql.azuresynapse.net", "Developer Edition")]
    public async Task TheReportsNameTheEdition(int? edition, string host, string label)
    {
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            AzureServer(edition, host), TestContext.Current.CancellationToken);
        var result = Analyze(metadata);
        var version = metadata.ProductVersion;

        var text = TextFormatter.Format(result, CultureInfo.InvariantCulture);
        Assert.Contains($"  Server: TESTSERVER ({label}, {version})", text);
        HeadlessUi.Run(() => Assert.Contains(AdviceLines(result), line => line.Contains($"{label} {version}")));
    }

    private static FakeSqlServer AzureServer(int? edition, string host) =>
        edition is 1 or 2 or 3 or 4
            ? new FakeSqlServer("16.00.4000") { EngineEdition = edition, Host = host }
            : new FakeSqlServer("12.00.2000")
            {
                EngineEdition = edition,
                Host = host,
                ProductVersion = "12.0.2000.8",
            };

    private static JsonElement ServerContextJson(ServerMetadata metadata) => Json(Analyze(metadata));

    private static AnalysisResult Analyze(ServerMetadata metadata) =>
        ResultMapper.Map(
            PlanTestHelper.LoadAndAnalyze("row_goal_plan.sqlplan"), "row_goal_plan.sqlplan", metadata);

    private static JsonElement Json(AnalysisResult result)
    {
        var json = JsonSerializer.Serialize(result, AnalysisJson.Indented);

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = AnalysisJson.MaxDepth });
        return document.RootElement.GetProperty("server_context").Clone();
    }

    /* The plan viewer's Server Context card, as the text of its cells. On the UI thread. */
    private static List<string> ServerContextLines(ServerMetadata metadata)
    {
        var viewer = new PlanViewerControl();
        var xml = File.ReadAllText(Path.Combine("Plans", "row_goal_plan.sqlplan"))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        Assert.True(viewer.LoadPlan(xml, "row_goal_plan.sqlplan"), viewer.LastLoadError);
        var window = new Window { Content = viewer, Width = 1400, Height = 900 };
        window.Show();
        window.UpdateLayout();
        viewer.Metadata = metadata;

        return viewer.FindControl<StackPanel>("ServerContextContent")!
            .GetLogicalDescendants().OfType<TextBlock>().Select(b => b.Text ?? "").ToList();
    }

    private static List<string> AdviceLines(AnalysisResult result) =>
        AdviceContentBuilder.Build("", result)
            .GetLogicalDescendants().OfType<SelectableTextBlock>()
            .Select(b => b.Inlines?.Text ?? b.Text ?? "")
            .ToList();

    /* What a login that may read neither the hardware nor the scoped settings gets. */
    private static async Task<ServerMetadata> ReadRefused()
    {
        var server = new FakeSqlServer("16.00.4000") { DeniesServerState = true, RefusesScopedConfigs = true };
        var metadata = await ServerMetadataService.ReadServerMetadataAsync(
            server, TestContext.Current.CancellationToken);
        metadata.Database = await ReadDatabase(server);
        return metadata;
    }

    private static ServerMetadata Server(string version) =>
        new() { ProductVersion = version, IsAzure = version.StartsWith("12.00.2") };

    private static Task<DatabaseMetadata> ReadDatabase(FakeSqlServer server) =>
        ServerMetadataService.ReadDatabaseMetadataAsync(
            server, Server(server.ServerVersion), TestContext.Current.CancellationToken);

    private static void AssertDatabaseSettings(DatabaseMetadata db)
    {
        Assert.Equal(130, db.CompatibilityLevel);
        Assert.True(db.IsReadCommittedSnapshotOn);
        Assert.True(db.IsAutoCreateStatsOn);
        Assert.True(db.IsAutoUpdateStatsOn);
    }
}
