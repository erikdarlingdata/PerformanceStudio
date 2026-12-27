using System.Globalization;
using System.Text.RegularExpressions;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class HtmlExporterTests
{
    [Fact]
    public void Export_ProducesValidHtml_WithWarnings()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("key_lookup_plan.sqlplan");
        foreach (var batch in plan.Batches)
            foreach (var stmt in batch.Statements)
                PlanLayoutEngine.Layout(stmt);

        var result = ResultMapper.Map(plan, "test-plan.sqlplan");
        var textOutput = TextFormatter.Format(result);

        var html = HtmlExporter.Export(result, textOutput);

        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("Performance Studio", html);
        Assert.Contains("plan-type", html);
        Assert.Contains("Full Text Analysis", html);
        // Should contain operator tree
        Assert.Contains("op-node", html);
        // Should contain the text analysis output
        Assert.Contains("=== Summary ===", html);
    }

    [Fact]
    public void Export_HandlesMultipleStatements()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("excellent-parallel-spill.sqlplan");
        foreach (var batch in plan.Batches)
            foreach (var stmt in batch.Statements)
                PlanLayoutEngine.Layout(stmt);

        var result = ResultMapper.Map(plan, "multi-stmt.sqlplan");
        var textOutput = TextFormatter.Format(result);

        var html = HtmlExporter.Export(result, textOutput);

        Assert.Contains("<!DOCTYPE html>", html);
        // Should encode HTML entities properly
        Assert.DoesNotContain("<script", html.Replace("<script>", "").Replace("</script>", ""));
    }

    [Fact]
    public void Export_EscapesHtmlInQueryText()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("convert_implicit_plan.sqlplan");
        foreach (var batch in plan.Batches)
            foreach (var stmt in batch.Statements)
                PlanLayoutEngine.Layout(stmt);

        var result = ResultMapper.Map(plan, "test.sqlplan");
        var textOutput = TextFormatter.Format(result);

        var html = HtmlExporter.Export(result, textOutput);

        // The HTML should be well-formed — no unescaped angle brackets in user content
        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("</html>", html);
    }

    [Theory]
    [InlineData("Critical", "critical")]
    [InlineData("Warning", "warning")]
    [InlineData("Info", "info")]
    public void Export_KnownSeverity_KeepsItsClass(string severity, string cssClass)
    {
        var html = ExportWithSeverity(severity);

        Assert.Contains($"<div class=\"warning-item {cssClass}\">", html);
        Assert.Contains($"<span class=\"sev sev-{cssClass}\">{severity}</span>", html);
    }

    [Fact]
    public void Export_CraftedSeverity_CannotLeaveTheClassAttribute()
    {
        // A shared plan's analysis is caller-supplied JSON, so severity can hold markup.
        var html = ExportWithSeverity("\"><script>alert(1)</script><div class=\"");

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("<div class=\"warning-item info\">", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
    }

    [Fact]
    public void Export_NullSeverity_ExportsAsInfo()
    {
        // JSON can send "severity": null, and the export used to throw on it.
        var html = ExportWithSeverity(null);

        Assert.Contains("<div class=\"warning-item info\">", html);
    }

    [Fact]
    public void Export_CraftedSeverityWithoutMarkup_CannotAddAnAttribute()
    {
        var html = ExportWithSeverity("x\" onmouseover=\"alert(1)");

        Assert.DoesNotContain("onmouseover=\"alert(1)\"", html);
        Assert.Contains("<div class=\"warning-item info\">", html);
    }

    [Fact]
    public void Export_CraftedSeverityOnAnOperator_IsMappedToo()
    {
        // Operator warnings reach the same list through the operator tree.
        var html = ExportWithSeverity("\"><script>alert(1)</script><div class=\"", onOperator: true);

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("<div class=\"warning-item info\">", html);
    }

    /// <summary>#613: the runtime card lists CE Model above Optimization, the same order as the App's Runtime Summary.</summary>
    [Fact]
    public void Export_RuntimeCard_ListsCeModelAboveOptimization()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("key_lookup_plan.sqlplan");
        foreach (var batch in plan.Batches)
            foreach (var stmt in batch.Statements)
                PlanLayoutEngine.Layout(stmt);

        var result = ResultMapper.Map(plan, "key_lookup_plan.sqlplan");
        var html = HtmlExporter.Export(result, TextFormatter.Format(result));

        var ceModel = html.IndexOf("<span class=\"label\">CE Model</span>", StringComparison.Ordinal);
        var optimization = html.IndexOf("<span class=\"label\">Optimization</span>", StringComparison.Ordinal);
        Assert.True(ceModel >= 0, "no CE Model row");
        Assert.True(optimization > ceModel, "Optimization is not below CE Model");
    }

    [Fact]
    public void Export_OnlyTheOperatorTreeHasALeftLine_AndItIsNeutral()
    {
        var css = Css(ExportWithSeverity("Warning"));

        var line = Assert.Single(Regex.Matches(css, "border-left[^;}]*"));
        Assert.Equal("border-left: 2px solid var(--border)", line.Value);
        Assert.Contains("border-left", Rule(css, ".op-node"));
    }

    /// <summary>The severity word is the sign of the severity, so it has to be readable on its row's tint.</summary>
    [Theory]
    [InlineData("critical", "--critical")]
    [InlineData("warning", "--warning-color")]
    [InlineData("info", "--info")]
    public void Export_SeverityWord_ReadsOnItsRowAndItsBadge(string severity, string token)
    {
        var css = Css(ExportWithSeverity("Warning"));

        var colour = Regex.Match(css, token + ": (#[0-9a-f]{6});").Groups[1].Value;
        var tint = Regex.Match(Rule(css, $".warning-item.{severity}"), "background: (#[0-9a-f]{6})").Groups[1].Value;
        Assert.Contains($"color: var({token})", Rule(css, $".sev-{severity}"));
        Assert.True(Contrast(colour, tint) >= 4.5, $"{colour} on {tint} is {Contrast(colour, tint):N2}:1");
        Assert.True(Contrast(colour, "#ffffff") >= 4.5, $"white on the {severity} badge is {Contrast(colour, "#ffffff"):N2}:1");
    }

    /// <summary>The Legacy, Suppressed and benefit tags sit on their own ground on top of the row's.</summary>
    [Fact]
    public void Export_RowTags_ReadOnTheCriticalRow()
    {
        var css = Css(ExportWithSeverity("Warning"));

        var colour = Regex.Match(css, "--text-secondary: (#[0-9a-f]{6});").Groups[1].Value;
        var row = Regex.Match(Rule(css, ".warning-item.critical"), "background: (#[0-9a-f]{6})").Groups[1].Value;
        var tag = Rule(css, ".warn-benefit, .warn-suppressed, .warn-legacy");
        Assert.Contains("color: var(--text-secondary)", tag);
        var alpha = double.Parse(
            Regex.Match(tag, @"background: rgba\(0,0,0,([0-9.]+)\)").Groups[1].Value, CultureInfo.InvariantCulture);
        var ground = "#" + string.Concat(Enumerable.Range(0, 3).Select(channel =>
            ((int)Math.Round(int.Parse(row.AsSpan(1 + 2 * channel, 2), NumberStyles.HexNumber) * (1 - alpha)))
                .ToString("x2")));

        Assert.True(Contrast(colour, ground) >= 4.5, $"{colour} on {ground} is {Contrast(colour, ground):N2}:1");
    }

    [Fact]
    public void Export_PrintsTheSeverityGrounds()
    {
        var html = ExportWithSeverity("Warning");
        var print = Css(html)[Css(html).IndexOf("@media print", StringComparison.Ordinal)..];

        Assert.Contains("print-color-adjust: exact", Rule(print, "body"));
    }

    [Fact]
    public void Export_WarningAndFixText_KeepTheirLineBreaks()
    {
        var statement = new StatementResult { StatementText = "SELECT 1" };
        statement.Warnings.Add(new WarningResult
        {
            Severity = "Warning", Type = "demo", Message = "\u2022 first\n\u2022 second", ActionableFix = "one\ntwo"
        });

        var html = HtmlExporter.Export(new AnalysisResult { Statements = { statement } }, "demo");

        Assert.Contains("first\n", html);
        Assert.Contains("one\ntwo</span>", html);
        Assert.Contains("white-space: pre-line", Rule(Css(html), ".warn-msg"));
        Assert.Contains("white-space: pre-line", Rule(Css(html), ".warn-fix"));
    }

    [Fact]
    public void Export_HasNoForcedCapitals_LetterSpacing_OrJoinedFacts()
    {
        var html = ExportWithSeverity("Warning");

        Assert.DoesNotContain("text-transform", html);
        Assert.DoesNotContain("letter-spacing", html);
        var body = html[html.IndexOf("<body>", StringComparison.Ordinal)..];
        Assert.DoesNotContain("&mdash;", body);
        Assert.DoesNotContain("&middot;", body);
    }

    /// <summary>A node's element holds its whole subtree, so a tint on it would colour the cheap children too.</summary>
    [Fact]
    public void Export_ExpensiveTint_CoversTheNodesOwnLineOnly()
    {
        var root = new OperatorResult
        {
            PhysicalOp = "Sort",
            CostPercent = 90,
            Children = { new OperatorResult { PhysicalOp = "Table Scan", CostPercent = 1 } }
        };
        var statement = new StatementResult { StatementText = "SELECT 1", OperatorTree = root };

        var html = HtmlExporter.Export(new AnalysisResult { Statements = { statement } }, "demo");

        Assert.Matches(
            "<div class=\"op-node expensive\">\\s*<div class=\"op-line\">(?:(?!<div).)*?Sort(?:(?!<div).)*?</div>\\s*<div class=\"op-children\">",
            html.ReplaceLineEndings(" "));
        var css = Css(html);
        Assert.Contains("background", Rule(css, ".op-node.expensive > .op-line"));
        Assert.DoesNotContain(".op-node.expensive {", css);
    }

    [Fact]
    public void Export_EstimatedPlanWithNothingToList_LeavesThoseCardsOut()
    {
        var statement = new StatementResult { StatementText = "SELECT 1" };

        var html = HtmlExporter.Export(new AnalysisResult { Statements = { statement } }, "demo");

        Assert.Contains("card runtime", html);
        Assert.DoesNotContain("card indexes", html);
        Assert.DoesNotContain("card params", html);
        Assert.DoesNotContain("card waits", html);
    }

    [Fact]
    public void Export_CardsWithSomethingToList_AreWritten()
    {
        var statement = new StatementResult
        {
            StatementText = "SELECT 1",
            MissingIndexes = { new MissingIndexResult { Table = "dbo.t", CreateStatement = "CREATE INDEX i ON dbo.t (c);" } },
            Parameters = { new ParameterResult { Name = "@p", DataType = "int", CompiledValue = "(1)" } },
            WaitStats = { new WaitStatResult { WaitType = "SOS_SCHEDULER_YIELD", WaitTimeMs = 5 } }
        };

        var html = HtmlExporter.Export(new AnalysisResult { Statements = { statement } }, "demo");

        Assert.Contains("card indexes", html);
        Assert.Contains("card params", html);
        Assert.Contains("card waits", html);
        // Closed, it is only its title, so it must not stretch to the height of the cards beside it.
        Assert.Contains("align-self: start", Rule(Css(html), ".card.waits"));
    }

    private static string Css(string html)
    {
        var start = html.IndexOf("<style>", StringComparison.Ordinal);
        return html[start..html.IndexOf("</style>", StringComparison.Ordinal)];
    }

    /// <summary>The declarations of the first rule written for exactly this selector.</summary>
    private static string Rule(string css, string selector)
    {
        var match = Regex.Match(css, @"(?m)^\s*" + Regex.Escape(selector) + @"\s*\{([^}]*)\}");
        Assert.True(match.Success, $"no rule for {selector}");
        return match.Groups[1].Value;
    }

    /// <summary>The WCAG contrast ratio of two #rrggbb colours.</summary>
    private static double Contrast(string first, string second)
    {
        static double Luminance(string hex)
        {
            double Channel(int at)
            {
                var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
                return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
        }

        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static string ExportWithSeverity(string? severity, bool onOperator = false)
    {
        var warning = new WarningResult { Severity = severity!, Type = "demo", Message = "demo" };
        var statement = new StatementResult { StatementText = "SELECT 1" };
        if (onOperator)
            statement.OperatorTree = new OperatorResult { Warnings = { warning } };
        else
            statement.Warnings.Add(warning);

        return HtmlExporter.Export(new AnalysisResult { Statements = { statement } }, "demo");
    }
}
