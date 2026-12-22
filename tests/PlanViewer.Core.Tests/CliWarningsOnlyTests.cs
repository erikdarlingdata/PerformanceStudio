using System.Text.Json;
using System.Text.RegularExpressions;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Tests;

/// <summary>
/// --warnings-only leaves out the operator tree, not the warnings that sit on its operators (#883). Both
/// plans here have most of their critical warnings on operators, and the summary counts them, so every
/// format has to list them.
/// </summary>
public class CliWarningsOnlyTests
{
    private static string PlanPath(string plan) => Path.Combine(AppContext.BaseDirectory, "Plans", plan);

    private static int ListedWarnings(string text) =>
        Regex.Matches(text, @"^  \[(Critical|Warning|Info)\]", RegexOptions.Multiline).Count;

    // Each statement's "Operator warnings:" section, up to what comes after it.
    private static string[] OperatorWarningSections(string text) =>
        Regex.Matches(
                text.Replace("\r\n", "\n"),
                @"^Operator warnings:\n.*?(?=^Missing indexes:|^=== |\z)",
                RegexOptions.Multiline | RegexOptions.Singleline)
            .Select(match => match.Value.TrimEnd())
            .ToArray();

    private static (int NodeId, string Type, string Message) Finding(JsonElement warning) => (
        warning.GetProperty("node_id").GetInt32(),
        warning.GetProperty("type").GetString()!,
        warning.GetProperty("message").GetString()!);

    // The warnings on a tree's operators, each operator before its children.
    private static IEnumerable<(int NodeId, string Type, string Message)> TreeFindings(JsonElement node) =>
        node.GetProperty("warnings").EnumerateArray().Select(Finding)
            .Concat(node.GetProperty("children").EnumerateArray().SelectMany(TreeFindings));

    private static int CountedWarnings(JsonElement summary) =>
        summary.GetProperty("total_warnings").GetInt32() + summary.GetProperty("info_findings").GetInt32()
        + summary.GetProperty("suppressed_warnings").GetInt32();

    [Theory]
    [InlineData("excellent-parallel-spill.sqlplan")]
    [InlineData("param-sniffing-posttypeid2.sqlplan")]
    public async Task WarningsOnlyText_ListsEveryWarningTheSummaryCounts(string plan)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var full = await CliProcess.RunAsync(
            AppContext.BaseDirectory, cancellationToken, "analyze", PlanPath(plan), "-o", "text");
        var run = await CliProcess.RunAsync(
            AppContext.BaseDirectory, cancellationToken, "analyze", PlanPath(plan), "-o", "text", "--warnings-only");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Operator warnings:", run.StandardOutput);
        Assert.DoesNotContain("Expensive operators:", run.StandardOutput);
        // The findings themselves, not only how many: a lost one and a repeated one would cancel out.
        Assert.NotEmpty(OperatorWarningSections(full.StandardOutput));
        Assert.Equal(OperatorWarningSections(full.StandardOutput), OperatorWarningSections(run.StandardOutput));
        var counted = Regex.Match(run.StandardOutput, @"^Warnings: (\d+) \(\d+ critical\)(?:, (\d+) info)?", RegexOptions.Multiline);
        var info = counted.Groups[2].Success ? int.Parse(counted.Groups[2].Value) : 0;
        Assert.Equal(int.Parse(counted.Groups[1].Value) + info, ListedWarnings(run.StandardOutput));
    }

    [Theory]
    [InlineData("excellent-parallel-spill.sqlplan")]
    [InlineData("param-sniffing-posttypeid2.sqlplan")]
    public async Task WarningsOnlyJson_ListsTheOperatorWarnings_WithoutTheTree(string plan)
    {
        var run = await CliProcess.RunAsync(
            AppContext.BaseDirectory, TestContext.Current.CancellationToken,
            "analyze", PlanPath(plan), "--warnings-only");

        Assert.Equal(0, run.ExitCode);
        using var json = JsonDocument.Parse(run.StandardOutput);
        AssertListsEveryWarning(json.RootElement);

        var full = await CliProcess.RunAsync(
            AppContext.BaseDirectory, TestContext.Current.CancellationToken, "analyze", PlanPath(plan));
        using var fullJson = JsonDocument.Parse(full.StandardOutput, AnalysisJson.Document);
        var expected = fullJson.RootElement.GetProperty("statements").EnumerateArray()
            .Select(s => TreeFindings(s.GetProperty("operator_tree")).ToArray())
            .ToArray();
        var actual = json.RootElement.GetProperty("statements").EnumerateArray()
            .Select(s => s.GetProperty("operator_warnings").EnumerateArray().Select(Finding).ToArray())
            .ToArray();

        Assert.NotEmpty(expected.SelectMany(findings => findings));
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i]);
    }

    [Fact]
    public void AStatementWithNoOperatorTree_GetsAnEmptyList()
    {
        var result = new AnalysisResult();
        result.Statements.Add(new StatementResult());

        PlanAnalysisRunner.KeepWarningsOnly(result);

        using var json = JsonDocument.Parse(PlanAnalysisRunner.SerializeResult(result, AnalysisJson.Indented));
        var statement = json.RootElement.GetProperty("statements")[0];
        Assert.Equal(0, statement.GetProperty("operator_warnings").GetArrayLength());
    }

    private static void AssertListsEveryWarning(JsonElement result)
    {
        var listed = 0;
        foreach (var statement in result.GetProperty("statements").EnumerateArray())
        {
            Assert.False(statement.TryGetProperty("operator_tree", out _));
            listed += statement.GetProperty("warnings").GetArrayLength();

            var operatorWarnings = statement.GetProperty("operator_warnings");
            listed += operatorWarnings.GetArrayLength();
            foreach (var warning in operatorWarnings.EnumerateArray())
            {
                Assert.True(warning.GetProperty("node_id").GetInt32() >= 0);
                Assert.NotEqual("", warning.GetProperty("operator").GetString());
            }
        }

        Assert.Equal(CountedWarnings(result.GetProperty("summary")), listed);
    }
}
