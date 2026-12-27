using PlanViewer.Core.Output;
using System.Text;
using PlanViewer.Cli;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Tests;

/// <summary>The files that query-store and analyze --server write (#1051, #1052).</summary>
public class CliExportFilesTests
{
    private const string NoServer = "no-such-server.invalid";

    private static readonly ServerMetadata Facts = new()
    {
        ServerName = "made-up-server",
        ProductVersion = "16.0.4000.1",
        Edition = "Standard Edition",
        CpuCount = 12,
        PhysicalMemoryMB = 65536
    };

    private static string PlanXml() =>
        File.ReadAllText(Path.Combine("Plans", "row_goal_plan.sqlplan"))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

    private static QueryStorePlan Plan() => new()
    {
        QueryId = 1,
        PlanId = 10,
        QueryHash = "0x1AB2C3D4",
        QueryText = "SELECT 1;",
        PlanXml = PlanXml(),
        CountExecutions = 5
    };

    private static Task<int> Export(
        string directory, string server, string database, List<QueryStorePlan> plans, TextWriter? log = null) =>
        QueryStoreCommand.ExportAsync(
            plans, server, database, "cpu", hoursBack: 24, directory, outputFormat: "both",
            compact: false, warningsOnly: false, AnalyzerConfig.Default,
            () => Task.FromResult<ServerMetadata?>(Facts), log ?? new StringWriter());

    private static async Task InTempDirectory(Func<string, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("planview-export-");
        try
        {
            await test(directory.FullName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Summary(string directory) => Path.Combine(directory, QueryStoreCommand.SummaryFileName);

    private static List<string> Rows(string directory) =>
        File.ReadAllLines(Summary(directory)).Where(l => l.StartsWith(" 1 ", StringComparison.Ordinal)).ToList();

    private static Task<CliProcess.Outcome> QueryStore(string directory, string server, string database) =>
        CliProcess.RunAsync(
            directory, TestContext.Current.CancellationToken,
            "query-store", "--server", server, "--database", database, "--login", "u", "--password", "x");

    [Theory]
    [InlineData(NoServer, "Other")]
    [InlineData("other.invalid", "Sales")]
    public async Task AFolderWithTheExportOfAnotherDatabase_IsRefused_AndKeepsItsFiles(string server, string database)
    {
        await InTempDirectory(async directory =>
        {
            await Export(directory, NoServer, "Sales", [Plan()]);
            var before = Directory.GetFiles(directory).ToDictionary(f => f, File.ReadAllText);

            var run = await QueryStore(directory, server, database);

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("--output-dir", run.StandardError);
            Assert.Contains($"{NoServer}/Sales", run.StandardError);
            Assert.DoesNotContain("Checking Query Store", run.StandardError);
            Assert.Equal(before, Directory.GetFiles(directory).ToDictionary(f => f, File.ReadAllText));
        });
    }

    [Fact]
    public async Task TheSameDatabase_IsNotRefused()
    {
        await InTempDirectory(async directory =>
        {
            await Export(directory, NoServer, "Sales", [Plan()]);

            var run = await QueryStore(directory, NoServer.ToUpperInvariant(), "sales");

            Assert.Contains("Checking Query Store", run.StandardError);
            Assert.DoesNotContain("--output-dir", run.StandardError);
        });
    }

    [Theory]
    [InlineData("=== Query Store Analysis: Sales (1 plan, top by cpu, last 24h) ===", null)]
    [InlineData("=== Query Store Analysis: Sales (25 queries, top by cpu, last 24h) ===", null)]
    [InlineData("=== Query Store Analysis: Sales (old) (2 plans, top by cpu, last 24h) ===", "Sales (old)")]
    [InlineData("=== Query Store Analysis: Other (25 queries, top by cpu, last 24h) ===", "Other")]
    public async Task ASummaryWithNoRecord_IsJudgedByTheDatabaseItNames(string firstLine, string? other)
    {
        await InTempDirectory(async directory =>
        {
            await Export(directory, "srv", "Sales", [Plan()]);
            await File.WriteAllTextAsync(Summary(directory), firstLine, TestContext.Current.CancellationToken);

            var refused = await Record.ExceptionAsync(() => QueryStoreExportFolder.CheckAsync(directory, "srv", "Sales"));

            if (other is null)
                Assert.Null(refused);
            else
                Assert.Contains($" {other}. ", Assert.IsType<ExportRefusedException>(refused).Message);
        });
    }

    private static void DeletePlans(string directory)
    {
        foreach (var file in Directory.GetFiles(directory, "query_*_plan_*"))
            File.Delete(file);
    }

    private static async Task AssertRefusedByTheCommand(string directory)
    {
        var before = Directory.GetFiles(directory).ToDictionary(f => f, File.ReadAllText);

        var run = await QueryStore(directory, NoServer, "Sales");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("--output-dir", run.StandardError);
        Assert.DoesNotContain("Checking Query Store", run.StandardError);
        Assert.DoesNotContain("   at ", run.StandardError);
        Assert.Equal(before, Directory.GetFiles(directory).ToDictionary(f => f, File.ReadAllText));
    }

    /// <summary>An empty export of another database, or one whose plans a script moved away.</summary>
    [Fact]
    public async Task ASummaryWithNoPlanFiles_LeavesTheFolderFree()
    {
        await InTempDirectory(async directory =>
        {
            await Export(directory, NoServer, "Other", [Plan()]);
            DeletePlans(directory);

            var run = await QueryStore(directory, NoServer, "Sales");
            Assert.Contains("Checking Query Store", run.StandardError);

            Assert.Equal(0, await Export(directory, NoServer, "Sales", [Plan()]));
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Notes of my own")]
    [InlineData("")]
    public async Task PlanFilesWithNoSummaryOfAnExport_AreRefused(string? summary)
    {
        await InTempDirectory(async directory =>
        {
            await Export(directory, NoServer, "Other", [Plan()]);
            File.Delete(Summary(directory));
            if (summary is not null)
                await File.WriteAllTextAsync(Summary(directory), summary, TestContext.Current.CancellationToken);

            await AssertRefusedByTheCommand(directory);
        });
    }

    [Fact]
    public async Task ASummaryThatIsAFolder_IsRefused()
    {
        await InTempDirectory(async directory =>
        {
            Directory.CreateDirectory(Summary(directory));

            await AssertRefusedByTheCommand(directory);
        });
    }

    [Fact]
    public async Task ASummaryThatCannotBeRead_IsRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows keeps every other program out of an open file");

        await InTempDirectory(async directory =>
        {
            await Export(directory, NoServer, "Sales", [Plan()]);
            CliProcess.Outcome run;
            using (new FileStream(Summary(directory), FileMode.Open, FileAccess.Read, FileShare.None))
                run = await QueryStore(directory, NoServer, "Sales");

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("--output-dir", run.StandardError);
            Assert.DoesNotContain("   at ", run.StandardError);
        });
    }

    /// <summary>The second one passed its first check while the folder was still empty.</summary>
    [Fact]
    public async Task AnExportThatStartsWhileAnotherOneRuns_WritesNothing()
    {
        await InTempDirectory(async directory =>
        {
            Exception? second = null;
            var log = new WatchingWriter(text =>
            {
                if (text.StartsWith("[1/1]", StringComparison.Ordinal))
                    second = Record.Exception(() => Export(directory, "srv", "Other", [Plan()]).GetAwaiter().GetResult());
            });

            Assert.Equal(0, await Export(directory, "srv", "Sales", [Plan()], log));

            Assert.NotNull(second);
            Assert.Contains("--output-dir", second.Message);
            Assert.Contains("Database: Sales", await File.ReadAllTextAsync(
                Summary(directory), TestContext.Current.CancellationToken));
        });
    }

    /// <summary>The check of another export, or a virus scanner, has the summary open at the last write.</summary>
    [Fact]
    public async Task ASummaryInUseAtTheEnd_IsWrittenWhenItIsFree()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows refuses to replace an open file");

        await InTempDirectory(async directory =>
        {
            FileStream? held = null;
            var log = new WatchingWriter(text =>
            {
                if (text.StartsWith("OK (", StringComparison.Ordinal))
                    held = new FileStream(Summary(directory), FileMode.Open, FileAccess.Read, FileShare.None);
            });
            var refused = 0;
            QueryStoreExportFolder.SummaryInUse = folder =>
            {
                if (folder == directory && ++refused == 1)
                    held!.Dispose();
            };
            try
            {
                Assert.Equal(0, await Export(directory, "srv", "Sales", [Plan()], log));
            }
            finally
            {
                QueryStoreExportFolder.SummaryInUse = null;
                held?.Dispose();
            }

            Assert.True(refused > 0);
            Assert.DoesNotContain(QueryStoreExportFolder.NotFinished, await File.ReadAllLinesAsync(
                Summary(directory), TestContext.Current.CancellationToken));
        });
    }

    /// <summary>It is a link itself, to a pipe or a terminal that has no path.</summary>
    [Fact]
    public async Task ASummaryLinkedToStandardOutput_IsADevice()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "/dev/stdout");

        await InTempDirectory(directory =>
        {
            File.CreateSymbolicLink(Summary(directory), "/dev/stdout");

            var target = StagedFile.FinalTarget(Summary(directory));

            Assert.Equal("/dev/stdout", target);
            Assert.True(StagedFile.IsDevice(target));
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfTwoExportsAtOnce_OnlyOneWrites(bool summaryIsThere)
    {
        for (var round = 0; round < 10; round++)
        {
            await InTempDirectory(async directory =>
            {
                if (summaryIsThere)
                {
                    await Export(directory, "srv", "Earlier", [Plan()]);
                    DeletePlans(directory);
                }

                using var together = new Barrier(2);
                var runs = new[] { "One", "Two" }.Select(database => Task.Factory.StartNew(() =>
                {
                    together.SignalAndWait(TestContext.Current.CancellationToken);
                    return Record.Exception(() => Export(directory, "srv", database, [Plan()]).GetAwaiter().GetResult());
                }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                var results = await Task.WhenAll(runs);

                Assert.Single(results, r => r is null);
                Assert.Contains("--output-dir", Assert.Single(results, r => r is not null)!.Message);
                Assert.Contains(results[0] is null ? "Database: One" : "Database: Two",
                    await File.ReadAllTextAsync(Summary(directory), TestContext.Current.CancellationToken));
            });
        }
    }

    [Fact]
    public async Task PlansOfAnEarlierRunThatStay_AreNamed()
    {
        await InTempDirectory(async directory =>
        {
            var second = Plan();
            second.PlanId = 11;
            await Export(directory, "srv", "Sales", [Plan(), second]);
            foreach (var file in Directory.GetFiles(directory))
                File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            var log = new StringWriter();
            await Export(directory, "srv", "Sales", [Plan()], log);

            var line = Assert.Single(log.ToString().Split(Environment.NewLine), l => l.Contains("query_1_plan_11.sqlplan"));
            Assert.Contains("query_1_plan_11.analysis.json", line);
            Assert.DoesNotContain("query_1_plan_10", line);
            Assert.Equal(6, Directory.GetFiles(directory, "query_*").Length);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFolderWhoseServerIsNotKnown_IsSaidSo(bool known)
    {
        await InTempDirectory(async directory =>
        {
            await Export(directory, "srv", "Sales", [Plan()]);
            if (!known)
            {
                await File.WriteAllTextAsync(Summary(directory),
                    "=== Query Store Analysis: Sales (1 plan, top by cpu, last 24h) ===", TestContext.Current.CancellationToken);
            }

            var log = new StringWriter();
            Assert.Equal(0, await Export(directory, "srv", "Sales", [Plan()], log));

            Assert.Equal(!known, log.ToString().Contains("another server"));
        });
    }

    /// <summary>A summary sent to a device goes to it, and the link stays.</summary>
    [Fact]
    public async Task ASummaryLinkedToADevice_IsWrittenToIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "/dev/null");

        await InTempDirectory(async directory =>
        {
            File.CreateSymbolicLink(Summary(directory), "/dev/null");

            Assert.Equal(0, await Export(directory, "srv", "Sales", [Plan()]));
            await OutputFile.WriteAsync("/dev/null", "text");

            Assert.Equal("/dev/null", new FileInfo(Summary(directory)).LinkTarget);
            Assert.Equal(3, Directory.GetFiles(directory, "query_*").Length);
        });
    }

    [Fact]
    public async Task ARunWithNoData_LeavesASummaryWithNoRows()
    {
        await InTempDirectory(async directory =>
        {
            await Export(directory, "srv", "Sales", [Plan()]);
            Assert.Single(Rows(directory));

            var failed = await Export(directory, "srv", "Sales", []);

            Assert.Equal(0, failed);
            Assert.Empty(Rows(directory));
            var lines = await File.ReadAllLinesAsync(Summary(directory), TestContext.Current.CancellationToken);
            Assert.Contains("(0 plans, top by cpu", lines[0]);
            Assert.Contains("Query ID", lines[2]);
            Assert.Equal(["Server: srv", "Database: Sales"], lines[^2..]);
        });
    }

    /* The log is written before the first plan's files, so this sees what a run stopped there leaves. */
    [Fact]
    public async Task ARunThatIsStopped_LeavesItsOwnServerAndDatabase()
    {
        await InTempDirectory(async directory =>
        {
            string? during = null;
            var log = new WatchingWriter(text =>
            {
                if (text.StartsWith("[1/1]", StringComparison.Ordinal))
                    during = File.ReadAllText(Summary(directory));
            });

            await Export(directory, "srv", "Sales", [Plan()], log);

            Assert.NotNull(during);
            Assert.Contains("Not finished", during);
            Assert.Contains("Server: srv", during);
            Assert.DoesNotContain("Not finished", await File.ReadAllTextAsync(
                Summary(directory), TestContext.Current.CancellationToken));
        });
    }

    [Fact]
    public async Task QueryStoreReports_HaveTheServerFacts()
    {
        await InTempDirectory(async directory =>
        {
            Assert.Equal(0, await Export(directory, "srv", "Sales", [Plan()]));

            await AssertServerFacts(directory, "query_1_plan_10");
        });
    }

    [Fact]
    public async Task LiveCaptureReports_HaveTheServerFacts()
    {
        await InTempDirectory(async directory =>
        {
            Assert.True(await Capture(directory, PlanXml(), new StringWriter()));

            await AssertServerFacts(directory, "q");
        });
    }

    private static async Task AssertServerFacts(string directory, string label)
    {
        var json = await File.ReadAllTextAsync(
            Path.Combine(directory, $"{label}.analysis.json"), TestContext.Current.CancellationToken);
        var context = System.Text.Json.JsonDocument.Parse(json, new() { MaxDepth = 1000 })
            .RootElement.GetProperty("server_context");
        Assert.Contains("made-up-server", context.GetRawText());
        Assert.Contains("12 CPUs", await File.ReadAllTextAsync(
            Path.Combine(directory, $"{label}.analysis.txt"), TestContext.Current.CancellationToken));
    }

    private static Task<bool> Capture(string directory, string planXml, TextWriter error) =>
        AnalyzeCommand.CaptureAndWriteAsync(
            "q", "q", "SELECT 1;", _ => Task.FromResult<string?>(planXml),
            directory, "both", compact: false, warningsOnly: false, AnalyzerConfig.Default, Facts, error);

    /* Half a surrogate pair has no UTF-8 form, so the write fails after it has begun, as on a full disk. */
    [Fact]
    public async Task AWriteThatFails_LeavesTheEarlierPlan()
    {
        await InTempDirectory(async directory =>
        {
            var planPath = Path.Combine(directory, "q.sqlplan");
            await File.WriteAllTextAsync(planPath, "good", TestContext.Current.CancellationToken);

            Assert.False(await Capture(directory, new string('x', 100_000) + '\uD800' + "x", new StringWriter()));

            Assert.Equal("good", await File.ReadAllTextAsync(planPath, TestContext.Current.CancellationToken));
            Assert.Equal([planPath], Directory.GetFiles(directory));
        });
    }

    [Fact]
    public async Task AReportThatFailsHalfWay_LeavesTheEarlierOne()
    {
        await InTempDirectory(async directory =>
        {
            var path = Path.Combine(directory, "q.analysis.txt");
            await File.WriteAllTextAsync(path, "good", TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<IOException>(() => OutputFile.WriteAsync(path, writer =>
            {
                writer.Write(new string('x', 100_000));
                throw new IOException("disk full");
            }));

            Assert.Equal("good", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal([path], Directory.GetFiles(directory));
        });
    }

    [Fact]
    public async Task ALinkedFile_StaysALink_AndTheFileKeepsItsPermissions()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a link needs a privilege on Windows, and it has no mode bits");
        if (OperatingSystem.IsWindows())
            return;

        await InTempDirectory(async directory =>
        {
            var real = Path.Combine(directory, "real.txt");
            var link = Path.Combine(directory, "link.txt");
            await File.WriteAllTextAsync(real, "old", TestContext.Current.CancellationToken);
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
#pragma warning disable CA1416 // skipped on Windows above
            File.SetUnixFileMode(real, mode);
            File.CreateSymbolicLink(link, real);

            await OutputFile.WriteAsync(link, "new");

            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.Equal("new", await File.ReadAllTextAsync(real, TestContext.Current.CancellationToken));
            Assert.Equal(mode, File.GetUnixFileMode(real));
#pragma warning restore CA1416
        });
    }

    [Theory]
    [InlineData("analyze", null, true)]
    [InlineData("analyze", "false", false)]
    [InlineData("query-store", null, true)]
    [InlineData("query-store", "false", false)]
    public async Task AnExplicitTrustCertFalse_WinsOverTheEnvFile(string command, string? value, bool fileIsUsed)
    {
        await InTempDirectory(async directory =>
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, ".env"), $"PLANVIEW_SERVER={NoServer}\nPLANVIEW_TRUST_CERT=true\n",
                TestContext.Current.CancellationToken);
            string[] args = [command, "--server", NoServer, "--database", "d", "--login", "u", "--password", "x"];
            if (command == "analyze")
                args = [.. args, "--query", "SELECT 1", "--estimated"];
            if (value is not null)
                args = [.. args, "--trust-cert", value];

            var run = await CliProcess.RunAsync(directory, TestContext.Current.CancellationToken, args);

            Assert.Equal(fileIsUsed, run.StandardError.Contains("PLANVIEW_TRUST_CERT"));
        });
    }

    [Fact]
    public void TrustCertFalse_KeepsValidationOn_ForTheServerTheFileNames()
    {
        var env = new EnvFile("/work/.env", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLANVIEW_SERVER"] = "srv",
            ["PLANVIEW_TRUST_CERT"] = "true"
        });

        Assert.Equal(false, env.Fill(new ConnectionSettings("srv", "d", null, false)).TrustCert);
        Assert.Equal(true, env.Fill(new ConnectionSettings("srv", "d", null, null)).TrustCert);
    }

    private sealed class WatchingWriter(Action<string> onWrite) : StringWriter
    {
        public override void Write(string? value)
        {
            onWrite(value ?? "");
            base.Write(value);
        }
    }
}
