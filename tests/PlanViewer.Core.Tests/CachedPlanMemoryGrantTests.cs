using System.Text.Json;
using System.Text.RegularExpressions;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>A cached plan carries only the serial memory grant figures, and a figure it lacks is not a 0.</summary>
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

    [Fact]
    public void AStatedZeroStaysAZero()
    {
        var statement = Statement(Result(
            Serial + " RequestedMemory=\"0\" GrantedMemory=\"0\" MaxUsedMemory=\"0\" GrantWaitTime=\"0\""));

        Assert.All(RunTimeFigures, name =>
            Assert.Equal(0, statement.GetProperty("memory_grant").GetProperty(name).GetInt64()));
        Assert.Equal(160, statement.GetProperty("cardinality_estimation_model").GetInt32());
    }
}
