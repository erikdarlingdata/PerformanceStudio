using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Web;

/// <summary>
/// Stateless formatting and predicate helpers shared across the web plan-viewer
/// page and its child components (operator properties panel, insights, warnings).
/// Pulled out of Index.razor so the same helper isn't duplicated per component;
/// imported via <c>@using static PlanViewer.Web.PlanViewFormat</c> in _Imports.razor
/// so call sites read identically to when these were local methods.
/// </summary>
public static class PlanViewFormat
{
    /* Numbers that go into an SVG or style attribute are CSS and SVG syntax, not display text. The
       browser's language sets the culture in Blazor WASM, and a decimal comma ("12,5") is not a
       valid length, so these always use the invariant culture. */

    /// <summary>An SVG coordinate with one decimal place, always with a decimal point.</summary>
    public static string SvgCoordinate(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>A CSS pixel length without the unit, whole numbers without a decimal part.</summary>
    public static string CssPixels(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The inline style for a connector line.</summary>
    public static string ConnectorStyle(double thickness) => "stroke-width: " + SvgCoordinate(thickness);

    public const string NotAPlanMessage = "This is not a SQL Server execution plan.";
    public const string CutOffPlanMessage = "The plan XML is cut off.";
    public const string UnreadablePlanMessage = "The plan XML could not be read.";
    public const string TooDeepForViewerMessage =
        "This plan's statements are nested too deeply for the web viewer. The desktop app can open plans nested up to 1,000 levels.";

    /* How deep statements (IF blocks, procedure and function bodies) can nest here. Blazor
       WebAssembly's interpreter has a 1 MB stack that no build setting raises, and running out of it
       ends the page. Measured in Edge, the page died at 938 nested statements, and at 453 nested IF
       blocks around 1,000 operators. SQL Server stops nesting procedures at 32. */
    public const int MaxStatementNesting = 300;

    /// <summary>Parses a plan for the page, refusing one too deeply nested for the browser.</summary>
    public static ParsedPlan ParseForViewer(string xml) => ShowPlanParser.Parse(xml, MaxStatementNesting);

    private static readonly Regex ShowPlanStart = new(@"<(\w+:)?ShowPlanXML\b");
    private static readonly Regex ShowPlanEnd = new(@"</(\w+:)?ShowPlanXML\s*>");

    /// <summary>The message for text the parser refused: plain words first, then the parser's detail.</summary>
    public static string PlanParseErrorMessage(string xml, string detail)
    {
        if (detail == ShowPlanParser.StatementNestingError)
            return TooDeepForViewerMessage;

        var plain = !ShowPlanStart.IsMatch(xml) ? NotAPlanMessage
            : !ShowPlanEnd.IsMatch(xml) ? CutOffPlanMessage
            : UnreadablePlanMessage;
        return $"{plain} {detail}";
    }

    /// <summary>The message for XML that parsed but has no statements in it.</summary>
    public static string NoStatementsErrorMessage(string xml, string noStatements) =>
        ShowPlanStart.IsMatch(xml) ? noStatements : NotAPlanMessage;

    /// <summary>
    /// The statement indexes in the order of their tabs: by elapsed time, or by estimated cost when
    /// no statement has one, highest first. The first one is the statement selected after a load.
    /// </summary>
    public static IEnumerable<int> StatementTabOrder(IReadOnlyList<StatementResult> statements)
    {
        var indexes = Enumerable.Range(0, statements.Count);
        // Keyed on whether any statement has an elapsed time, not on the plan being actual: an
        // actual plan with no QueryTimeStats would otherwise sort every tab by 0, i.e. not at all.
        if (statements.Any(s => s.QueryTime != null))
            return indexes.OrderByDescending(i => statements[i].QueryTime?.ElapsedTimeMs ?? 0);
        return indexes.OrderByDescending(i => statements[i].EstimatedCost);
    }

    /// <summary>
    /// The statement selected after a load: the first tab's, or 0 when there are no statements.
    /// </summary>
    public static int FirstTab(IReadOnlyList<StatementResult> statements) =>
        StatementTabOrder(statements).FirstOrDefault();

    /// <summary>
    /// One live share per page: a second one would replace the first link and its delete token.
    /// </summary>
    public static bool CanShare(bool isSharing, string? deleteToken) => !isSharing && deleteToken == null;

    /// <summary>
    /// A share that finishes after New Plan would put its link on the next plan's page, and a delete
    /// that fails after it would put its error there with the delete token already gone.
    /// </summary>
    public static bool CanStartOver(bool isSharing, bool isDeleting) => !isSharing && !isDeleting;

    /// <summary>The message left after a switch of input tab: one about the other tab's input goes.</summary>
    public static string? ErrorAfterTabSwitch(string from, string to, string? error) => from == to ? error : null;

    /// <summary>
    /// The page's address without <c>?share=</c>. An opened share link leaves it there, and once the
    /// reader is on a plan of their own a reload must not replace that with the shared one.
    /// </summary>
    public static string AddressWithoutShare(string address)
    {
        var uri = new Uri(address);
        var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        // Uri.Query has already decoded the letters of an encoded name, such as ?sh%61re=
        var kept = parts.Where(part => !part.Split('=')[0].Equals("share", StringComparison.OrdinalIgnoreCase)).ToList();
        if (kept.Count == parts.Length)
            return address;
        var query = kept.Count > 0 ? "?" + string.Join("&", kept) : "";
        return uri.GetLeftPart(UriPartial.Path) + query + uri.Fragment;
    }

    /// <summary>
    /// A shared plan's text report: the stored one, or one written from the result when the share
    /// has none, so that Export HTML, Share and Full Text Analysis still have it.
    /// </summary>
    public static string SharedText(string? stored, AnalysisResult result) =>
        stored ?? TextFormatter.Format(result, CultureInfo.CurrentCulture);

    /// <summary>False for the statement box (SELECT, INSERT and so on), which is not an operator and has no node id.</summary>
    /// <summary>
    /// Every operator of the tree under <paramref name="root"/>, each parent before its children
    /// and the children in plan order, without recursion.
    /// </summary>
    public static IEnumerable<PlanNode> OperatorsInTreeOrder(PlanNode root)
    {
        var pending = new Stack<PlanNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            yield return node;
            for (var i = node.Children.Count - 1; i >= 0; i--)
                pending.Push(node.Children[i]);
        }
    }

    public static bool HasPlanNodeId(PlanNode node) => node.NodeId >= 0;

    /// <summary>The line under the operator name in the properties panel.</summary>
    public static string PanelSubtitle(PlanNode node)
    {
        var cost = node.OperatorCostUnknown ? $"Cost: {OperatorCostNote.Unknown}" : $"Cost: {node.CostPercent}%";
        return HasPlanNodeId(node) ? $"Node {node.NodeId} \u00b7 {cost}" : cost;
    }

    public static string FormatKB(long kb) => TextFormatter.FormatMemoryGrantKB(kb);

    public static string FormatMs(long ms)
    {
        if (ms < 1000) return $"{ms:N0} ms";
        return $"{ms / 1000.0:F3} s";
    }

    public static string FormatTtl(int days) => days switch
    {
        1 => "1 day",
        < 30 => $"{days} days",
        30 => "1 month",
        90 => "3 months",
        180 => "6 months",
        365 => "1 year",
        _ => $"{days} days"
    };

    // Memory grant color tiers (#215 C1 + E8 + E9):
    // > 100%: over-used grant (red). Spill in plan: orange. Otherwise: tier by utilization.
    public static string GetMemoryGrantColorClass(double pctUsed, bool hasSpill)
    {
        if (pctUsed > 100) return "eff-bad";
        if (hasSpill) return "eff-warn";
        if (pctUsed >= 40) return "eff-good";
        if (pctUsed >= 20) return "eff-warn";
        return "eff-bad";
    }

    public static bool HasSpillInTree(OperatorResult? node)
    {
        if (node == null) return false;
        foreach (var w in node.Warnings)
            // "Sort Spill", "Hash Spill", "Exchange Spill", "Spill to TempDb" and "Spill Occurred";
            // the same test the HTML export uses.
            if (w.Type.Contains("Spill", StringComparison.Ordinal)) return true;
        foreach (var child in node.Children)
            if (HasSpillInTree(child)) return true;
        return false;
    }

    public static List<WarningResult> GetAllWarnings(StatementResult stmt)
    {
        var warnings = new List<WarningResult>(stmt.Warnings);
        if (stmt.OperatorTree != null)
            CollectNodeWarningsRecursive(stmt.OperatorTree, warnings);
        return warnings;
    }

    /// <summary>
    /// The critical and warning findings of a statement. Info findings and suppressed ones do not
    /// count, as in the analysis summary (#929).
    /// </summary>
    public static int CountWarnings(StatementResult stmt) =>
        GetAllWarnings(stmt).Count(w => !w.IsSuppressed && w.Severity != "Info");

    public static List<WarningResult> CollectNodeWarnings(OperatorResult node)
    {
        var warnings = new List<WarningResult>();
        CollectNodeWarningsRecursive(node, warnings);
        return warnings;
    }

    public static void CollectNodeWarningsRecursive(OperatorResult node, List<WarningResult> warnings)
    {
        warnings.AddRange(node.Warnings);
        foreach (var child in node.Children)
            CollectNodeWarningsRecursive(child, warnings);
    }

    public static string BuildTooltip(PlanNode node)
    {
        var parts = new List<string>();
        parts.Add(HasPlanNodeId(node) ? $"{node.PhysicalOp} (Node {node.NodeId})" : node.PhysicalOp);

        if (!string.IsNullOrEmpty(node.LogicalOp) && node.LogicalOp != node.PhysicalOp)
            parts.Add($"Logical: {node.LogicalOp}");

        if (node.HasActualStats)
        {
            /* ActualRows is the total for all executions, so the estimate beside it is the total
               too, printed by the same helpers as the operator box. */
            var expectedRows = RowEstimateHelper.GetExpectedRows(node);
            var (actualText, expectedText, _) = PlanRowAccuracy.PrintActualOfExpected(node.ActualRows, expectedRows);
            parts.Add($"Actual rows: {actualText}");
            parts.Add($"Estimated rows: {expectedText}");
            if (expectedRows != node.EstimateRows)
                parts.Add($"Estimated rows per execution: {MetricFormatter.FormatEstimatedRows(node.EstimateRows)}");
            if (node.ActualLogicalReads > 0) parts.Add($"Logical reads: {node.ActualLogicalReads:N0}");
            if (node.ActualPhysicalReads > 0) parts.Add($"Physical reads: {node.ActualPhysicalReads:N0}");
            if (node.ActualReadAheads > 0) parts.Add($"Read-ahead reads: {node.ActualReadAheads:N0}");
            if (node.ActualLobLogicalReads > 0) parts.Add($"LOB logical reads: {node.ActualLobLogicalReads:N0}");
            if (node.ActualLobPhysicalReads > 0) parts.Add($"LOB physical reads: {node.ActualLobPhysicalReads:N0}");
            if (node.ActualLobReadAheads > 0) parts.Add($"LOB read-ahead reads: {node.ActualLobReadAheads:N0}");
        }
        else
        {
            parts.Add($"Estimated rows: {MetricFormatter.FormatEstimatedRows(node.EstimateRows)}");
        }

        parts.Add($"Estimated cost: {OperatorCostNote.CostRowValue(node) ?? MetricFormatter.FormatCost(node.EstimatedOperatorCost)}");
        parts.Add($"Subtree cost: {OperatorCostNote.WithSubtreeNote(MetricFormatter.FormatCost(node.EstimatedTotalSubtreeCost), node)}");

        if (!string.IsNullOrEmpty(node.ObjectName)) parts.Add($"Object: {node.FullObjectName ?? node.ObjectName}");
        if (!string.IsNullOrEmpty(node.IndexName)) parts.Add($"Index: {node.IndexName}");
        if (!string.IsNullOrEmpty(node.SeekPredicates)) parts.Add($"Seek: {node.SeekPredicates}");
        if (!string.IsNullOrEmpty(node.Predicate)) parts.Add($"Predicate: {node.Predicate}");
        if (!string.IsNullOrEmpty(node.OrderBy)) parts.Add($"Order by: {node.OrderBy}");
        if (!string.IsNullOrEmpty(node.OutputColumns)) parts.Add($"Output: {node.OutputColumns}");

        foreach (var w in node.Warnings)
            parts.Add($"[{w.Severity}] {w.WarningType}: {w.Message}");

        return string.Join("\n", parts);
    }

    /// <summary>
    /// The text of an uploaded plan file, read as the desktop app reads it, so UTF-16 with no byte
    /// order mark is read too. The browser's stream can only be read asynchronously.
    /// </summary>
    public static Task<string> ReadUploadAsync(Stream upload) => PlanXml.ReadStreamAsync(upload);

    public static string GetOperatorLabel(PlanNode node)
    {
        if (node.PhysicalOp == "Parallelism" && !string.IsNullOrEmpty(node.LogicalOp) && node.LogicalOp != "Parallelism")
            return $"Parallelism ({node.LogicalOp})";
        return node.PhysicalOp;
    }

    public static bool HasPredicates(PlanNode node) =>
        !string.IsNullOrEmpty(node.SeekPredicates) ||
        !string.IsNullOrEmpty(node.Predicate) ||
        !string.IsNullOrEmpty(node.HashKeysProbe) ||
        !string.IsNullOrEmpty(node.HashKeysBuild) ||
        !string.IsNullOrEmpty(node.BuildResidual) ||
        !string.IsNullOrEmpty(node.ProbeResidual) ||
        !string.IsNullOrEmpty(node.MergeResidual) ||
        !string.IsNullOrEmpty(node.PassThru) ||
        !string.IsNullOrEmpty(node.SetPredicate) ||
        node.GuessedSelectivity;

    public static bool HasOperatorDetails(PlanNode node) =>
        !string.IsNullOrEmpty(node.OrderBy) ||
        !string.IsNullOrEmpty(node.GroupBy) ||
        !string.IsNullOrEmpty(node.TopExpression) ||
        !string.IsNullOrEmpty(node.InnerSideJoinColumns) ||
        !string.IsNullOrEmpty(node.OuterSideJoinColumns) ||
        !string.IsNullOrEmpty(node.OuterReferences) ||
        !string.IsNullOrEmpty(node.DefinedValues) ||
        !string.IsNullOrEmpty(node.HashKeys) ||
        !string.IsNullOrEmpty(node.PartitionColumns) ||
        !string.IsNullOrEmpty(node.SegmentColumn) ||
        !string.IsNullOrEmpty(node.ConstantScanValues) ||
        !string.IsNullOrEmpty(node.ActionColumn) ||
        !string.IsNullOrEmpty(node.OriginalActionColumn) ||
        !string.IsNullOrEmpty(node.OffsetExpression) ||
        !string.IsNullOrEmpty(node.TvfParameters) ||
        !string.IsNullOrEmpty(node.UdxName) ||
        !string.IsNullOrEmpty(node.UdxUsedColumns) ||
        !string.IsNullOrEmpty(node.TieColumns) ||
        !string.IsNullOrEmpty(node.PartitioningType) ||
        !string.IsNullOrEmpty(node.PartitionId) ||
        !string.IsNullOrEmpty(node.StarJoinOperationType) ||
        !string.IsNullOrEmpty(node.ProbeColumn) ||
        node.ManyToMany || node.SortDistinct || node.BitmapCreator ||
        node.NLOptimized || node.WithOrderedPrefetch || node.WithUnorderedPrefetch ||
        node.Remoting || node.LocalParallelism || node.StartupExpression ||
        node.DMLRequestSort || node.SpoolStack || node.WithTies ||
        node.IsStarJoin || node.InRow || node.ComputeSequence ||
        node.RowCount || node.GroupExecuted || node.RemoteDataAccess ||
        node.OptimizedHalloweenProtectionUsed ||
        node.NonClusteredIndexCount > 0 || node.TopRows > 0 ||
        node.RollupHighestLevel > 0 || node.ForceSeekColumnCount > 0 ||
        node.RollupLevels.Count > 0 || node.PrimaryNodeId > 0 ||
        node.StatsCollectionId > 0;

    /// <summary>True when the Memory Grant Info section has at least one row to show.</summary>
    public static bool HasMemoryGrantRows(MemoryGrantInfo grant) =>
        grant.GrantedMemoryKB > 0 || grant.MaxUsedMemoryKB > 0 || grant.RequestedMemoryKB > 0 ||
        grant.DesiredMemoryKB > 0 || grant.RequiredMemoryKB > 0 || grant.SerialRequiredMemoryKB > 0 ||
        grant.SerialDesiredMemoryKB > 0 || grant.GrantWaitTimeMs > 0 || grant.LastRequestedMemoryKB > 0 ||
        !string.IsNullOrEmpty(grant.IsMemoryGrantFeedbackAdjusted);

    public static bool HasMemoryInfo(PlanNode node) =>
        (node.MemoryGrantKB.HasValue && node.MemoryGrantKB > 0) ||
        (node.DesiredMemoryKB.HasValue && node.DesiredMemoryKB > 0) ||
        (node.MaxUsedMemoryKB.HasValue && node.MaxUsedMemoryKB > 0) ||
        node.InputMemoryGrantKB > 0 ||
        node.OutputMemoryGrantKB > 0 ||
        node.UsedMemoryGrantKB > 0 ||
        node.MemoryFractionInput > 0 ||
        node.MemoryFractionOutput > 0;
}
