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
            Assert.Contains($"Kept 2 plans from before the failure: {Path.Combine(directory, "q.sqlplan")}", error.ToString());
        });
    }

    [Theory]
    [InlineData]
    [InlineData("--database", "d", "--auth", "sql")]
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
