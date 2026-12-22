using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #891: the decisions behind the web page's buttons, tabs, address and shared report, and the
/// benefit thresholds of the desktop surfaces that #882 did not cover.
/// </summary>
public class WebViewerIssue891Tests
{
    [Theory]
    [InlineData(false, null, true)]
    [InlineData(true, null, false)]
    [InlineData(false, "token", false)]
    public void OneLiveShareAtATime(bool sharing, string? deleteToken, bool expected) =>
        Assert.Equal(expected, PlanViewFormat.CanShare(sharing, deleteToken));

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void NewPlanWaitsForAShareOrDelete(bool sharing, bool deleting, bool expected) =>
        Assert.Equal(expected, PlanViewFormat.CanStartOver(sharing, deleting));

    [Fact]
    public void AnErrorStaysUntilTheOtherInputTabIsChosen()
    {
        Assert.Equal("bad", PlanViewFormat.ErrorAfterTabSwitch("paste", "paste", "bad"));
        Assert.Null(PlanViewFormat.ErrorAfterTabSwitch("paste", "upload", "bad"));
    }

    [Theory]
    [InlineData("https://x.test/app/?share=abc", "https://x.test/app/")]
    [InlineData("https://x.test/app/?share=abc&a=1", "https://x.test/app/?a=1")]
    [InlineData("https://x.test/?a=1&SHARE=abc#top", "https://x.test/?a=1#top")]
    [InlineData("https://x.test/?sh%61re=abc&a=%26", "https://x.test/?a=%26")]
    [InlineData("https://x.test/?a=1", "https://x.test/?a=1")]
    [InlineData("https://x.test", "https://x.test")]
    public void TheAddressLosesOnlyTheShare(string address, string expected) =>
        Assert.Equal(expected, PlanViewFormat.AddressWithoutShare(address));

    /* The cheaper statement ran longest. One with no time of its own comes last. */
    [Fact]
    public void TheTabsAreInOrderOfElapsedTimeWhenAnyStatementHasOne()
    {
        static StatementResult Statement(double cost, long? elapsedMs) => new()
        {
            EstimatedCost = cost,
            QueryTime = elapsedMs is { } ms ? new QueryTimeResult { ElapsedTimeMs = ms } : null
        };
        List<StatementResult> statements = [Statement(90, null), Statement(50, 10), Statement(1, 700)];

        Assert.Equal([2, 1, 0], PlanViewFormat.StatementTabOrder(statements));
        Assert.Equal(2, PlanViewFormat.FirstTab(statements));
    }

    [Fact]
    public void TheFirstTabOfNoStatementsIsZero() => Assert.Equal(0, PlanViewFormat.FirstTab([]));

    [Fact]
    public void AShareWithNoTextGetsOneFromItsResult()
    {
        var result = new AnalysisResult { Statements = { new StatementResult { StatementText = "SELECT 891" } } };

        Assert.Equal("stored", PlanViewFormat.SharedText("stored", result));
        Assert.Contains("SELECT 891", PlanViewFormat.SharedText(null, result), StringComparison.Ordinal);
    }

    /// <summary>The number on a statement's tab: its own and its operators' warnings, as the summary counts them (#929).</summary>
    [Fact]
    public void TheTabCountLeavesOutInfoAndSuppressedFindings()
    {
        static WarningResult Finding(string severity, bool suppressed = false) =>
            new() { Type = severity, Severity = severity, Message = "m", IsSuppressed = suppressed };

        var statement = new StatementResult
        {
            Warnings = { Finding("Critical"), Finding("Info") },
            OperatorTree = new OperatorResult
            {
                Warnings = { Finding("Warning", suppressed: true) },
                Children = { new OperatorResult { Warnings = { Finding("Warning"), Finding("Info") } } }
            }
        };

        Assert.Equal(2, PlanViewFormat.CountWarnings(statement));
        Assert.Equal(5, PlanViewFormat.GetAllWarnings(statement).Count);
    }

    [Theory]
    [InlineData(0.4, false)]
    [InlineData(0.5, true)]
    [InlineData(double.NaN, false)]
    public void TheWaitStripShowsABenefitFromHalfAPercent(double benefit, bool shown)
    {
        var statement = new PlanStatement
        {
            WaitStats = { new WaitStatInfo { WaitType = "CXPACKET", WaitTimeMs = 10, WaitCount = 1 } },
            WaitBenefits = { new WaitBenefit { WaitType = "CXPACKET", MaxBenefitPercent = benefit } },
        };
        var texts = new List<string>();

        HeadlessUi.Run(() =>
        {
            var control = new PlanViewerControl();
            Call(control, "ShowWaitStats", statement);
            texts.AddRange(Texts(control));
        });

        Assert.Contains("CXPACKET", texts);
        Assert.Equal(shown, texts.Any(t => t.StartsWith("up to ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0.4, false)]
    [InlineData(0.5, true)]
    [InlineData(null, false)]
    [InlineData(double.NaN, false)]
    public void TheRootTooltipShowsABenefitFromHalfAPercent(double? benefit, bool shown)
    {
        var node = new PlanNode { NodeId = 1, PhysicalOp = "Sort", LogicalOp = "Sort" };
        var warnings = new List<PlanWarning> { Warning("Sort Spill", benefit) };
        var texts = new List<string>();

        HeadlessUi.Run(() =>
        {
            var content = (Control)Call(new PlanViewerControl(), "BuildNodeTooltipContent", node, warnings)!;
            texts.AddRange(Texts(content));
        });

        var line = Assert.Single(texts, t => t.Contains("Sort Spill", StringComparison.Ordinal));
        Assert.Equal(shown, line.Contains(": up to ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(0.04, false)]
    [InlineData(0.05, true)]
    [InlineData(12.5, true)]
    public void ThePlanAndOperatorListHeadersLeaveOutABenefitThatRoundsToZero(double benefit, bool shown)
    {
        var root = new PlanNode { NodeId = -1, PhysicalOp = "SELECT", LogicalOp = "SELECT" };
        var child = new PlanNode { NodeId = 1, PhysicalOp = "Sort", LogicalOp = "Sort", Parent = root };
        child.Warnings.Add(Warning("Sort Spill", benefit));
        root.Children.Add(child);
        var statement = new PlanStatement { RootNode = root, PlanWarnings = { Warning("Memory Grant", benefit) } };
        var onRoot = new List<string>();
        var onOperator = new List<string>();

        HeadlessUi.Run(() =>
        {
            var control = new PlanViewerControl();
            var current = typeof(PlanViewerControl)
                .GetField("_currentStatement", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.True(current is not null, "PlanViewerControl._currentStatement no longer exists under that name.");
            current!.SetValue(control, statement);
            Call(control, "ShowPropertiesPanel", root);
            onRoot.AddRange(Texts(control));
            Call(control, "ShowPropertiesPanel", child);
            onOperator.AddRange(Texts(control));
        });

        foreach (var (type, texts) in new[] { ("Memory Grant", onRoot), ("Sort Spill", onRoot), ("Sort Spill", onOperator) })
        {
            var header = Assert.Single(texts, t => t.StartsWith($"\u26A0 {type}", StringComparison.Ordinal));
            Assert.Equal(shown, header.Contains("% benefit", StringComparison.Ordinal));
        }
    }

    private static PlanWarning Warning(string type, double? benefit) => new()
    {
        WarningType = type, Message = "m", Severity = PlanWarningSeverity.Warning, MaxBenefitPercent = benefit
    };

    private static object? Call(PlanViewerControl control, string name, params object[] arguments)
    {
        var method = typeof(PlanViewerControl).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(method is not null, $"PlanViewerControl.{name} no longer exists under that name.");
        return method!.Invoke(control, arguments);
    }

    private static IEnumerable<string> Texts(Control root) =>
        root.GetLogicalDescendants().Prepend(root).OfType<TextBlock>().Select(t => t.Text ?? "");
}
