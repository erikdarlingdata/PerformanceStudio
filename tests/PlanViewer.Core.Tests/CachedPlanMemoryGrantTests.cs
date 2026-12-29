using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using PlanViewer.App.Services;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>A plan that never ran has no run time memory grant figures, whether it leaves them out or states a 0.</summary>
public class CachedPlanMemoryGrantTests
{
    private const string Serial = "SerialRequiredMemory=\"1024\" SerialDesiredMemory=\"173008\"";

    private static readonly string[] RunTimeFigures = ["requested_kb", "granted_kb", "max_used_kb", "grant_wait_ms"];

    private static AnalysisResult Result(string grantAttributes, bool withModel = true)
    {
        var xml = File.ReadAllText(Path.Combine("Plans", "capped-key-lookup-cost.sqlplan"))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        xml = Regex.Replace(xml, "<QueryPlan [^>]*>", $"$0<MemoryGrantInfo {grantAttributes} />");
        if (!withModel)
            xml = Regex.Replace(xml, " CardinalityEstimationModelVersion=\"[^\"]*\"", "");
        return ResultMapper.Map(ShowPlanParser.Parse(xml), "test");
    }

    /// <summary>The statement in JSON with nulls written, so a figure that is left out is left out everywhere.</summary>
    private static JsonElement Statement(AnalysisResult result) =>
        JsonSerializer.SerializeToElement(result).GetProperty("statements")[0];

    [Fact]
    public void ACachedPlan_LeavesOutTheFiguresItDoesNotHave()
    {
        var result = Result(Serial, withModel: false);
        var statement = Statement(result);
        var grant = statement.GetProperty("memory_grant");

        Assert.All(RunTimeFigures, name => Assert.False(grant.TryGetProperty(name, out _), name));
        Assert.Equal(173008, grant.GetProperty("desired_kb").GetInt64());
        Assert.Equal(1024, grant.GetProperty("serial_required_kb").GetInt64());
        Assert.False(statement.TryGetProperty("cardinality_estimation_model", out _));

        var html = HtmlExporter.Export(result, "");
        Assert.Contains(TextFormatter.FormatMemoryGrantKB(173008) + " desired", html);
        Assert.DoesNotContain(" granted", html);
        Assert.DoesNotContain("CE Model", html);
        Assert.DoesNotContain("Memory grant:", TextFormatter.Format(result));
    }

    /// <summary>SQL Server 2022 writes GrantedMemory="0" MaxUsedMemory="0" into a plan that never ran.</summary>
    [Fact]
    public void AZeroInAPlanThatNeverRan_IsLeftOut()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("Issue1058/bare_one_partition_estimated.sqlplan");
        var grants = JsonSerializer.SerializeToElement(ResultMapper.Map(plan, "test")).GetProperty("statements")
            .EnumerateArray().Where(s => s.TryGetProperty("memory_grant", out var g) && g.ValueKind == JsonValueKind.Object)
            .Select(s => s.GetProperty("memory_grant")).ToList();

        Assert.NotEmpty(grants);
        Assert.All(grants, grant => Assert.All(RunTimeFigures, name => Assert.False(grant.TryGetProperty(name, out _), name)));

        var all = Statement(Result(Serial + " " + StatedZeros)).GetProperty("memory_grant");
        Assert.All(RunTimeFigures, name => Assert.False(all.TryGetProperty(name, out _), name));
    }

    private const string StatedZeros =
        "RequestedMemory=\"0\" GrantedMemory=\"0\" MaxUsedMemory=\"0\" GrantWaitTime=\"0\"";

    /// <summary>Either element of an actual plan says that the statement ran.</summary>
    [Theory]
    [InlineData("QueryTimeStats")]
    [InlineData("RunTimeInformation")]
    public void AStatedZeroInAnActualPlan_StaysAZero(string kept)
    {
        var xml = ActualPlan(StatedZeros);
        xml = kept == "QueryTimeStats"
            ? Regex.Replace(xml, "<RunTimeInformation>.*?</RunTimeInformation>", "", RegexOptions.Singleline)
            : Regex.Replace(xml, "<QueryTimeStats[^>]*/>", "");
        Assert.Contains("<" + kept, xml);
        Assert.Single(new[] { "<QueryTimeStats", "<RunTimeInformation" }, e => xml.Contains(e, StringComparison.Ordinal));

        var grant = Statement(ResultMapper.Map(ShowPlanParser.Parse(xml), "test")).GetProperty("memory_grant");

        Assert.All(RunTimeFigures, name => Assert.Equal(0, grant.GetProperty(name).GetInt64()));
    }

    private static string ActualPlan(string grantAttributes) => Regex.Replace(
        File.ReadAllText(Path.Combine("Plans", "memory_grant_wait_plan.sqlplan"))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\""),
        "<MemoryGrantInfo [^>]*>", $"<MemoryGrantInfo {grantAttributes} />");

    /// <summary>A grant whose use the plan does not state did not use 0 KB.</summary>
    [Fact]
    public void AGrantWithNoRecordedUse_SaysSo()
    {
        var result = ResultMapper.Map(ShowPlanParser.Parse(ActualPlan("GrantedMemory=\"2048\"")), "test");

        var text = TextFormatter.Format(result);
        Assert.Contains("granted, use not recorded", text);
        Assert.DoesNotContain("0 KB used", text);

        var html = HtmlExporter.Export(result, "");
        Assert.Contains("not recorded", html);
        Assert.DoesNotContain("0 KB (0%)", html);

        HeadlessUi.Run(() =>
        {
            var line = AdviceContentBuilder.Build("", result).GetLogicalDescendants().OfType<SelectableTextBlock>()
                .Select(b => b.Inlines?.Text ?? b.Text ?? "")
                .Single(l => l.StartsWith("Memory grant: ", StringComparison.Ordinal));
            Assert.EndsWith("granted, use not recorded", line);
        });
    }

    /// <summary>A share that an older version saved has a 0 where the plan named no model.</summary>
    [Fact]
    public void AnOlderShareWithModelZero_PrintsNoModel()
    {
        var saved = JsonSerializer.Serialize(Result(Serial));
        Assert.Contains("\"cardinality_estimation_model\":160", saved);
        Assert.Contains("CE Model", HtmlExporter.Export(JsonSerializer.Deserialize<AnalysisResult>(saved)!, ""));

        var older = JsonSerializer.Deserialize<AnalysisResult>(
            saved.Replace("\"cardinality_estimation_model\":160", "\"cardinality_estimation_model\":0"))!;
        Assert.DoesNotContain("CE Model", HtmlExporter.Export(older, ""));
    }
}
