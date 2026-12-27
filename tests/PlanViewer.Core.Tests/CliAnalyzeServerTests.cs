using PlanViewer.Cli.Commands;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>"planview analyze" with --server (#1005).</summary>
public class CliAnalyzeServerTests
{
    private static string PlanPath(string plan) => Path.Combine(AppContext.BaseDirectory, "Plans", plan);

    private static async Task InTempDirectory(Func<string, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("planview-1005-");
        try
        {
            await test(directory.FullName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AServerErrorInBatch3Of4_KeepsThePlansOfTheFirstTwo_AndStillFails()
    {
        await InTempDirectory(async directory =>
        {
            var planXml = (await File.ReadAllTextAsync(PlanPath("row_goal_plan.sqlplan"), TestContext.Current.CancellationToken))
                .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
            var error = new StringWriter();
            const string script = "SELECT 1;\nGO\nSELECT 2;\nGO\nSELECT 1/0;\nGO\nSELECT 4;";
            var batches = ActualPlanExecutor.BuildBatchScripts(script, "db", null, null, false, out var settings);

            // The executor's own run loop, with each batch answering one plan until the server refuses one.
            Task<string?> Capture(Action leftOpen) => ActualPlanExecutor.CaptureAsync(
                settings, batches,
                _ => Task.CompletedTask,
                (text, plans) =>
                {
                    if (text.Contains("1/0", StringComparison.Ordinal))
                        throw SqlErrors.Create(8134, "Divide by zero error encountered.");
                    plans?.Add(planXml);
                    return Task.CompletedTask;
                },
                () => Task.FromResult<int?>(0),
                leftOpen,
                TestContext.Current.CancellationToken);

            var succeeded = await AnalyzeCommand.CaptureAndWriteAsync(
                "q", "q", script, Capture,
                directory, "both", compact: false, warningsOnly: false, AnalyzerConfig.Default, serverMetadata: null, error);

            Assert.False(succeeded);
            foreach (var file in new[] { "q.sqlplan", "q.analysis.json", "q.analysis.txt" })
                Assert.True(File.Exists(Path.Combine(directory, file)), file);
            Assert.Contains("SQL ERROR: Batch 3 of 4 failed (line 5: SELECT 1/0;)", error.ToString());
            Assert.Contains("Divide by zero error encountered. 2 batches ran before it.", error.ToString());
            Assert.Contains($"Kept 2 plans from the statements that ran: {Path.Combine(directory, "q.sqlplan")}", error.ToString());
        });
    }

    private static Task<string> PlanTextAsync() => File.ReadAllTextAsync(
        PlanPath("row_goal_plan.sqlplan"), TestContext.Current.CancellationToken);

    private static Task<bool> CaptureAndWrite(
        string directory, Func<Action, Task<string?>> capture, TextWriter error, string outputFormat = "both") =>
        AnalyzeCommand.CaptureAndWriteAsync(
            "q", "q", "SELECT 1;", capture,
            directory, outputFormat, compact: false, warningsOnly: false, AnalyzerConfig.Default, serverMetadata: null,
            error);

    private static Func<Action, Task<string?>> FailsWith(string? planXml) => _ => Task.FromException<string?>(
        new CaptureFailedException(
            "Batch 1 of 1 failed", planXml, SqlErrors.Create(8134, "Divide by zero error encountered.")));

    /// <summary>A run that got only estimated plans fails, and writes no plan file (#1056).</summary>
    [Fact]
    public async Task AnActualCaptureOfEstimatedPlansOnly_IsNotOk()
    {
        await InTempDirectory(async directory =>
        {
            var error = new StringWriter();

            Assert.False(await CaptureAndWrite(directory, _ => Task.FromException<string?>(
                new CaptureFailedException("estimated", null, new InvalidOperationException("estimated"))), error));

            Assert.Contains("ERROR: estimated", error.ToString());
            Assert.DoesNotContain("OK (", error.ToString());
            Assert.Empty(Directory.GetFiles(directory));
        });
    }

    [Fact]
    public async Task AnInputWithAPlan_WritesItsFiles_AndSucceeds()
    {
        await InTempDirectory(async directory =>
        {
            var planXml = await PlanTextAsync();
            var error = new StringWriter();

            var succeeded = await CaptureAndWrite(directory, _ => Task.FromResult<string?>(planXml), error);

            Assert.True(succeeded);
            foreach (var file in new[] { "q.sqlplan", "q.analysis.json", "q.analysis.txt" })
                Assert.True(File.Exists(Path.Combine(directory, file)), file);
            Assert.StartsWith("q ... OK (", error.ToString());
            Assert.DoesNotContain("earlier run", error.ToString());
        });
    }

    [Fact]
    public async Task AnInputWithNoPlan_Fails_AndWritesNothing()
    {
        await InTempDirectory(async directory =>
        {
            var error = new StringWriter();

            var succeeded = await CaptureAndWrite(directory, _ => Task.FromResult<string?>(null), error);

            Assert.False(succeeded);
            Assert.StartsWith("q ... NO PLAN (", error.ToString());
            Assert.DoesNotContain("earlier run", error.ToString());
            Assert.Empty(Directory.GetFiles(directory));
        });
    }

    [Fact]
    public async Task AFailureBeforeAnyPlan_SaysTheError_AndWritesNothing()
    {
        await InTempDirectory(async directory =>
        {
            var error = new StringWriter();

            var succeeded = await CaptureAndWrite(directory, FailsWith(null), error);

            Assert.False(succeeded);
            Assert.Contains("SQL ERROR: Batch 1 of 1 failed", error.ToString());
            Assert.DoesNotContain("Kept", error.ToString());
            Assert.Empty(Directory.GetFiles(directory));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedRun_NamesTheFilesOfAnEarlierRun(bool noPlan)
    {
        await InTempDirectory(async directory =>
        {
            var planPath = Path.Combine(directory, "q.sqlplan");
            var jsonPath = Path.Combine(directory, "q.analysis.json");
            await File.WriteAllTextAsync(planPath, "old", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(jsonPath, "old", TestContext.Current.CancellationToken);
            var error = new StringWriter();

            var succeeded = await CaptureAndWrite(
                directory, noPlan ? _ => Task.FromResult<string?>(null) : FailsWith(null), error);

            Assert.False(succeeded);
            Assert.Contains($"Left from an earlier run, not replaced: {planPath}, {jsonPath}", error.ToString());
            Assert.Equal("old", await File.ReadAllTextAsync(planPath, TestContext.Current.CancellationToken));
        });
    }

    [Fact]
    public async Task KeptPlansReplaceTheirOwnFiles_AndOnlyTheOthersAreFromAnEarlierRun()
    {
        await InTempDirectory(async directory =>
        {
            var planXml = await PlanTextAsync();
            var planPath = Path.Combine(directory, "q.sqlplan");
            var jsonPath = Path.Combine(directory, "q.analysis.json");
            foreach (var path in new[] { planPath, jsonPath })
            {
                await File.WriteAllTextAsync(path, "old", TestContext.Current.CancellationToken);
                File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            }
            var error = new StringWriter();

            var succeeded = await CaptureAndWrite(directory, FailsWith(planXml), error, outputFormat: "text");

            Assert.False(succeeded);
            Assert.Contains($"Left from an earlier run, not replaced: {jsonPath}{Environment.NewLine}", error.ToString());
        });
    }

    [Fact]
    public async Task KeptPlansThatCannotBeAnalyzed_AreNamedInTheMessage()
    {
        await InTempDirectory(async directory =>
        {
            var planPath = Path.Combine(directory, "q.sqlplan");
            var error = new StringWriter();

            var succeeded = await CaptureAndWrite(directory, FailsWith("<not a plan"), error);

            Assert.False(succeeded);
            Assert.Contains("Could not write all the files for the plans from the statements that ran: ", error.ToString());
            Assert.Contains($"The plans are in {planPath}", error.ToString());
            Assert.Equal("<not a plan", await File.ReadAllTextAsync(planPath, TestContext.Current.CancellationToken));
        });
    }

    [Theory]
    [InlineData]
    [InlineData("--database", "d", "--auth", "sql")]
    [InlineData("--login", "u", "--password", "x", "--password-stdin")]
    public async Task APlanFileNeedsNoDatabaseOrLogin(params string[] options)
    {
        await InTempDirectory(async directory =>
        {
            var run = await CliProcess.RunAsync(
                directory, TestContext.Current.CancellationToken,
                ["analyze", PlanPath("row_goal_plan.sqlplan"), "--server", "no-such-server.invalid", .. options]);

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("plan_source", run.StandardOutput);
        });
    }

    [Fact]
    public async Task APlanFileWithAServerNeedsNoEnvFile()
    {
        await InTempDirectory(async directory =>
        {
            var env = Path.Combine(directory, ".env");
            await File.WriteAllTextAsync(env, "PLANVIEW_DATABASE=d", TestContext.Current.CancellationToken);
            using var held = new FileStream(env, FileMode.Open, FileAccess.Read, FileShare.None);

            var run = await CliProcess.RunAsync(
                directory, TestContext.Current.CancellationToken,
                "analyze", PlanPath("row_goal_plan.sqlplan"), "--server", "no-such-server.invalid");

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("plan_source", run.StandardOutput);
        });
    }

    /// <summary>"" is no path anywhere, and Windows takes a value of spaces for no path too.</summary>
    [Theory]
    [InlineData("analyze", "")]
    [InlineData("analyze", "   ")]
    [InlineData("query-store", "")]
    [InlineData("query-store", "   ")]
    public async Task ABlankOutputDirectory_IsAnErrorWithNoStackTrace(string command, string value)
    {
        await InTempDirectory(async directory =>
        {
            string[] query = command == "analyze" ? ["-q", "SELECT 1"] : [];

            var run = await CliProcess.RunAsync(
                directory, TestContext.Current.CancellationToken,
                [command, "--server", "no-such-server.invalid", "--database", "d", "--login", "u", "--password", "x",
                    .. query, "--output-dir", value]);

            Assert.Equal(1, run.ExitCode);
            Assert.DoesNotContain("Unhandled exception", run.StandardError);
            if (value.Length == 0 || OperatingSystem.IsWindows())
                Assert.Contains("--output-dir needs a path", run.StandardError);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankFile_IsAnErrorWithNoStackTrace(string value)
    {
        await InTempDirectory(async directory =>
        {
            var run = await CliProcess.RunAsync(directory, TestContext.Current.CancellationToken, "analyze", value);

            Assert.Equal(1, run.ExitCode);
            Assert.DoesNotContain("Unhandled exception", run.StandardError);
            if (value.Length == 0 || OperatingSystem.IsWindows())
                Assert.Contains("file needs a path", run.StandardError);
        });
    }

    [Fact]
    public async Task AnOutputDirectoryThatCannotBeCreated_IsOneLine()
    {
        await InTempDirectory(async directory =>
        {
            var taken = Path.Combine(directory, "taken");
            await File.WriteAllTextAsync(taken, "a file", TestContext.Current.CancellationToken);

            var run = await CliProcess.RunAsync(
                directory, TestContext.Current.CancellationToken,
                "analyze", "--server", "no-such-server.invalid", "--database", "d", "--login", "u", "--password", "x",
                "-q", "SELECT 1", "--output-dir", taken);

            Assert.Equal(1, run.ExitCode);
            Assert.Contains($"Could not create the output directory {taken}: ", run.StandardError);
            Assert.DoesNotContain("Unhandled exception", run.StandardError);
            Assert.DoesNotContain("   at ", run.StandardError);
        });
    }
}
