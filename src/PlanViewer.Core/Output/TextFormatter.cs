using System.Globalization;
using System.IO;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Output;

public static class TextFormatter
{
    /* Numbers in the report are formatted with `provider`, the invariant culture when it is null.
       This text is what the CLI prints and what the MCP tools return to a model, and the warning
       sentences inside it are always invariant (PlanAnalyzer), so a report that formatted its own
       figures in the machine's culture read "1,50 GB" above a warning saying "1,536 MB". A caller
       drawing the report on screen for the person at the keyboard passes CultureInfo.CurrentCulture. */
    public static string Format(AnalysisResult result, IFormatProvider? provider = null) =>
        FormatCancellable(result, CancellationToken.None, provider);

    internal static string FormatCancellable(
        AnalysisResult result, CancellationToken cancellationToken, IFormatProvider? provider = null)
    {
        using var writer = new StringWriter();
        WriteTextCancellable(result, writer, cancellationToken, provider);
        return writer.ToString();
    }

    public static void WriteText(AnalysisResult result, TextWriter writer, IFormatProvider? provider = null) =>
        WriteTextCancellable(result, writer, CancellationToken.None, provider);

    internal static void WriteTextCancellable(
        AnalysisResult result,
        TextWriter writer,
        CancellationToken cancellationToken,
        IFormatProvider? provider = null)
    {
        provider ??= CultureInfo.InvariantCulture;
        cancellationToken.ThrowIfCancellationRequested();
        // Server context (connected mode only)
        if (result.ServerContext != null)
        {
            WriteServerContext(result.ServerContext, writer, provider, cancellationToken);
        }
        else if (result.SqlServerBuild != null)
        {
            writer.WriteLine($"SQL Server: {result.SqlServerBuild}");
        }

        writer.WriteLine("=== Summary ===");
        writer.WriteLine($"Statements: {result.Summary.TotalStatements}");
        var info = result.Summary.InfoFindings > 0 ? $", {result.Summary.InfoFindings} info" : "";
        writer.WriteLine($"Warnings: {result.Summary.TotalWarnings} ({result.Summary.CriticalWarnings} critical){info}");
        if (result.Summary.SuppressedWarnings > 0)
            writer.WriteLine($"Suppressed warnings: {result.Summary.SuppressedWarnings}");
        writer.WriteLine($"Missing indexes: {result.Summary.MissingIndexes}");
        writer.WriteLine($"Actual stats: {(result.Summary.HasActualStats ? "yes" : "no (estimated plan)")}");
        if (result.Summary.WarningTypes.Count > 0)
        {
            writer.WriteLine("Warning types:");
            foreach (var wt in result.Summary.WarningTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteLine($"  {wt}");
            }
        }
        writer.WriteLine();

        for (int i = 0; i < result.Statements.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stmt = result.Statements[i];
            writer.WriteLine($"=== Statement {i + 1}: ===");
            writer.WriteLine(stmt.StatementText);
            writer.WriteLine();
            writer.WriteLine(string.Create(provider, $"Estimated cost: {stmt.EstimatedCost:N2}"));

            if (stmt.DegreeOfParallelism > 0)
            {
                var dopLine = string.Create(provider, $"DOP: {stmt.DegreeOfParallelism}");
                if (stmt.QueryTime != null && BenefitScorer.ParallelEfficiencyPercent(
                        stmt.QueryTime.CpuTimeMs, stmt.QueryTime.ExternalWaitMs,
                        stmt.QueryTime.ElapsedTimeMs, stmt.DegreeOfParallelism) is { } efficiency)
                {
                    dopLine += string.Create(provider, $" ({efficiency:N0}% efficient)");
                }
                writer.WriteLine(dopLine);
            }
            if (stmt.NonParallelReason != null)
                writer.WriteLine($"Serial reason: {stmt.NonParallelReason}");
            if (stmt.QueryTime != null)
                writer.WriteLine(string.Create(provider, $"Runtime: {stmt.QueryTime.ElapsedTimeMs:N0}ms elapsed, {stmt.QueryTime.CpuTimeMs:N0}ms CPU"));
            if (stmt.MemoryGrant != null && stmt.MemoryGrant.GrantedKB > 0)
            {
                var pctUsed = stmt.MemoryGrant.GrantedKB > 0
                    ? (double)stmt.MemoryGrant.MaxUsedKB / stmt.MemoryGrant.GrantedKB * 100 : 0;
                var share = result.ServerContext is { } server
                    ? MetricFormatter.FormatGrantShare(
                        stmt.MemoryGrant.GrantedKB, server.MaxServerMemoryMB ?? 0, server.PhysicalMemoryMB,
                        server.IsAzure, provider)
                    : null;
                var pctContext = share == null ? "" : $", {share}";
                writer.WriteLine(string.Create(provider, $"Memory grant: {FormatMemoryGrantKB(stmt.MemoryGrant.GrantedKB, provider)} granted, {FormatMemoryGrantKB(stmt.MemoryGrant.MaxUsedKB, provider)} used ({pctUsed:N0}% utilized{pctContext})"));
            }

            // Expensive operators — promoted to right after memory grant.
            // Answers "where did the time go?" before drilling into waits/warnings.
            if (stmt.OperatorTree != null)
            {
                var nodeTimings = new List<(OperatorResult Node, long OwnCpuMs, long OwnElapsedMs)>();
                CollectNodeTimings(stmt.OperatorTree, nodeTimings, cancellationToken);

                var topNodes = nodeTimings
                    .OrderByDescending(t => Math.Max(t.OwnCpuMs, t.OwnElapsedMs))
                    .Take(5)
                    .ToList();

                if (topNodes.Count > 0)
                {
                    writer.WriteLine("Expensive operators:");
                    var totalCpu = stmt.QueryTime?.CpuTimeMs > 0 ? stmt.QueryTime.CpuTimeMs : 0;
                    foreach (var (n, ownCpu, ownElapsed) in topNodes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var label = n.ObjectName != null
                            ? $"{n.PhysicalOp} ({n.ObjectName})"
                            : n.PhysicalOp;
                        var nodeId = $" (Node {n.NodeId})";

                        writer.WriteLine($"  {label}{nodeId}:");

                        // Timing on its own line
                        var timeParts = new List<string>();
                        if (ownCpu > 0)
                        {
                            var cpuPct = totalCpu > 0 ? string.Create(provider, $" ({ownCpu * 100.0 / totalCpu:N0}%)") : "";
                            timeParts.Add(string.Create(provider, $"{ownCpu:N0}ms CPU{cpuPct}"));
                        }
                        if (ownElapsed > 0)
                            timeParts.Add(string.Create(provider, $"{ownElapsed:N0}ms elapsed{ElapsedShare(ownElapsed, stmt.QueryTime, provider)}"));
                        if (timeParts.Count > 0)
                            writer.WriteLine($"    {string.Join(", ", timeParts)}");

                        var details = new List<string>();
                        if (n.ActualRows > 0)
                            details.Add(string.Create(provider, $"{n.ActualRows:N0} rows"));
                        if (n.ActualLogicalReads > 0)
                            details.Add(string.Create(provider, $"{n.ActualLogicalReads:N0} logical reads"));
                        if (n.ActualPhysicalReads > 0)
                            details.Add(string.Create(provider, $"{n.ActualPhysicalReads:N0} physical reads"));
                        if (n.ActualReadAheads > 0)
                            details.Add(string.Create(provider, $"{n.ActualReadAheads:N0} read-ahead reads"));
                        if (n.ActualLobLogicalReads > 0)
                            details.Add(string.Create(provider, $"{n.ActualLobLogicalReads:N0} LOB logical reads"));
                        if (n.ActualLobPhysicalReads > 0)
                            details.Add(string.Create(provider, $"{n.ActualLobPhysicalReads:N0} LOB physical reads"));
                        if (n.ActualLobReadAheads > 0)
                            details.Add(string.Create(provider, $"{n.ActualLobReadAheads:N0} LOB read-ahead reads"));
                        if (details.Count > 0)
                            writer.WriteLine($"    {string.Join(", ", details)}");
                    }
                }
            }

            if (stmt.WaitStats.Count > 0)
            {
                writer.WriteLine("Wait stats:");
                // Build a lookup from wait type to benefit %
                var benefitLookup = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var wb in stmt.WaitBenefits)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    benefitLookup[wb.WaitType] = wb.MaxBenefitPercent;
                }

                foreach (var w in stmt.WaitStats.OrderByDescending(w => w.WaitTimeMs))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var benefitTag = benefitLookup.TryGetValue(w.WaitType, out var pct) && MetricFormatter.ShowsBenefit(pct)
                        ? $" (up to {(pct >= 100 ? pct.ToString("N0", provider) : pct.ToString("N1", provider))}% benefit)"
                        : "";
                    writer.WriteLine(string.Create(provider, $"  {w.WaitType}: {w.WaitTimeMs:N0}ms{benefitTag}"));
                }
            }

            if (stmt.Parameters.Count > 0)
            {
                writer.WriteLine("Parameters:");
                foreach (var p in stmt.Parameters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sniff = !p.SniffingIssue ? "" : p.SniffingDoubt == null ? " [SNIFFING]" : " [POSSIBLE SNIFFING]";
                    writer.WriteLine($"  {p.Name} {p.DataType} = {ParameterValue(p)}{sniff}");
                    if (p.SniffingDoubt != null)
                        writer.WriteLine($"  -> {p.SniffingDoubt}");
                }
            }

            if (stmt.Warnings.Count > 0)
            {
                writer.WriteLine();
                writer.WriteLine("Plan warnings:");
                var hasDetailedMemoryGrant = stmt.Warnings.Any(w =>
                    w.Type == "Excessive Memory Grant" || w.Type == "Large Memory Grant");
                var sortedWarnings = stmt.Warnings
                    .Where(w => !(w.Type == "Memory Grant" && hasDetailedMemoryGrant))
                    .OrderByDescending(w => w.MaxBenefitPercent ?? -1)
                    .ThenBy(w => w.Severity switch { "Critical" => 0, "Warning" => 1, _ => 2 })
                    .ThenBy(w => w.Type);
                foreach (var w in sortedWarnings)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var benefitTag = MetricFormatter.ShowsBenefit(w.MaxBenefitPercent)
                        ? $" (up to {(w.MaxBenefitPercent!.Value >= 100 ? w.MaxBenefitPercent.Value.ToString("N0", provider) : w.MaxBenefitPercent.Value.ToString("N1", provider))}% benefit)"
                        : "";
                    var legacyTag = w.IsLegacy ? " [legacy]" : "";
                    writer.WriteLine($"  [{w.Severity}] {w.Type}{SourceTag(w.Source)}{legacyTag}{SuppressedTag(w)}{benefitTag}: {IndentContinuationLines(w.Message, writer.NewLine)}");
                    if (!string.IsNullOrEmpty(w.ActionableFix))
                        writer.WriteLine($"    Fix: {IndentContinuationLines(w.ActionableFix, writer.NewLine)}");
                }
            }

            // Without the tree (--warnings-only), the operators' warnings are in OperatorWarnings.
            var nodeWarnings = new List<WarningResult>();
            if (stmt.OperatorTree != null)
                CollectNodeWarnings(stmt.OperatorTree, nodeWarnings, cancellationToken);
            else if (stmt.OperatorWarnings != null)
                nodeWarnings.AddRange(stmt.OperatorWarnings);
            if (nodeWarnings.Count > 0)
            {
                writer.WriteLine();
                writer.WriteLine("Operator warnings:");
                WriteGroupedOperatorWarnings(nodeWarnings, writer, provider, cancellationToken);
            }

            if (stmt.MissingIndexes.Count > 0)
            {
                writer.WriteLine();
                writer.WriteLine("Missing indexes:");
                foreach (var mi in stmt.MissingIndexes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteLine(string.Create(provider, $"  {mi.Table} (impact: {mi.Impact:F0}%)"));
                    writer.WriteLine($"    {mi.CreateStatement}");
                }
            }

            writer.WriteLine();
        }
    }

    /// <summary>
    /// Both values when the plan has both and they differ, otherwise the one it has. A local variable
    /// has no compiled value, so an actual plan shows its runtime value. With neither it is "UNKNOWN" when
    /// an OPTIMIZE FOR hint says so, else "?".
    /// </summary>
    private static string ParameterValue(ParameterResult p)
    {
        var compiled = string.IsNullOrEmpty(p.CompiledValue) ? null : p.CompiledValue;
        var runtime = string.IsNullOrEmpty(p.RuntimeValue) ? null : p.RuntimeValue;
        if (compiled != null && runtime != null && compiled != runtime)
            return $"compiled {compiled}, runtime {runtime}";
        return compiled ?? runtime ?? p.CompiledText;
    }

    private static void WriteServerContext(
        ServerContextResult ctx,
        TextWriter writer,
        IFormatProvider provider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        writer.WriteLine("=== Server Context ===");

        // Server line: name + edition + version
        var edition = ctx.EditionLabel();

        var versionParts = new List<string>();
        if (ctx.ProductVersion != null) versionParts.Add(ctx.ProductVersion);
        if (ctx.ProductLevel != null && ctx.ProductLevel != "RTM") versionParts.Add(ctx.ProductLevel);
        var versionStr = versionParts.Count > 0 ? $", {string.Join(" ", versionParts)}" : "";

        if (edition != null)
            writer.WriteLine($"  Server: {ctx.ServerName} ({edition}{versionStr})");
        else
            writer.WriteLine($"  Server: {ctx.ServerName}");

        // Hardware
        if (ctx.CpuCount > 0)
            writer.WriteLine(string.Create(provider, $"  Hardware: {ctx.CpuCount} CPUs, {ctx.PhysicalMemoryMB:N0} MB RAM"));
        else if (ctx.HardwareNote != null)
            writer.WriteLine($"  Hardware: {ctx.HardwareNote}");

        // Instance settings
        if (ctx.SettingsNote != null)
            writer.WriteLine($"  Instance settings: {ctx.SettingsNote}");
        else
            writer.WriteLine(string.Create(provider, $"  MAXDOP: {ctx.MaxDop}  |  Cost threshold: {ctx.CostThresholdForParallelism}  |  Max memory: {ctx.MaxServerMemoryMB:N0} MB"));

        // Database
        if (ctx.DatabaseNote != null)
            writer.WriteLine($"  Database: {ctx.DatabaseNote}");
        if (ctx.Database != null)
        {
            var db = ctx.Database;
            writer.WriteLine($"  Database: {db.Name} (compat {db.CompatibilityLevel}, {db.CollationName})");

            // Notable settings — only show when they deviate from healthy defaults
            var notable = new List<string>();

            // Isolation — show if on
            if (db.SnapshotIsolationState > 0)
                notable.Add("Snapshot isolation: ON");
            if (db.ReadCommittedSnapshot)
                notable.Add("RCSI: ON");

            // Stats — warn if off
            if (!db.AutoCreateStats)
                notable.Add("Auto create stats: OFF");
            if (!db.AutoUpdateStats)
                notable.Add("Auto update stats: OFF");
            if (db.AutoUpdateStatsAsync)
                notable.Add("Auto update stats async: ON");

            // Parameterization
            if (db.ParameterizationForced)
                notable.Add("Forced parameterization: ON");

            if (notable.Count > 0)
            {
                foreach (var n in notable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteLine($"    {n}");
                }
            }
        }

        // Scoped configs: inside the database's facts, or beside the note that says there are none
        var scopedConfigs = ctx.Database?.NonDefaultScopedConfigs ?? ctx.NonDefaultScopedConfigs;
        var scopedConfigsNote = ctx.Database?.ScopedConfigsNote ?? ctx.ScopedConfigsNote;
        if (scopedConfigs is { Count: > 0 })
        {
            writer.WriteLine("  Non-default scoped configs:");
            foreach (var sc in scopedConfigs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteLine($"    {sc.Describe()}");
            }
        }
        else if (scopedConfigsNote != null)
        {
            writer.WriteLine($"  Database scoped configs: {scopedConfigsNote}");
        }

        writer.WriteLine();
    }

    private static void CollectNodeWarnings(
        OperatorResult node,
        List<WarningResult> warnings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        warnings.AddRange(node.Warnings);
        foreach (var child in node.Children)
            CollectNodeWarnings(child, warnings, cancellationToken);
    }

    private static void WriteGroupedOperatorWarnings(
        List<WarningResult> warnings,
        TextWriter writer,
        IFormatProvider provider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Sort by benefit descending (nulls last), then severity, then type
        var sorted = warnings
            .OrderByDescending(w => w.MaxBenefitPercent ?? -1)
            .ThenBy(w => w.Severity switch { "Critical" => 0, "Warning" => 1, _ => 2 })
            .ThenBy(w => w.Type)
            .ToList();

        // Split each message into "data | explanation" at the last sentence boundary
        // that starts with "The " (the harm assessment). Group by shared explanation.
        var entries = new List<(string Severity, string Operator, string Data, string? Explanation, double? Benefit, bool IsLegacy, string Source, string SuppressedTag)>();
        foreach (var w in sorted)
        {
            var msg = w.Message;
            string data;
            string? explanation = null;

            // Find the harm sentence: ". The overestimate/underestimate..."
            var splitIdx = msg.LastIndexOf(". The ", StringComparison.Ordinal);
            if (splitIdx > 0)
            {
                data = msg[..splitIdx].TrimEnd('.');
                explanation = msg[(splitIdx + 2)..];
            }
            else
            {
                data = msg;
            }

            entries.Add((w.Severity, w.Operator ?? "?", data, explanation, w.MaxBenefitPercent, w.IsLegacy, w.Source, SuppressedTag(w)));
        }

        /* Entries that share a severity and an explanation are listed together. An entry with no
           explanation shares nothing, so it is a group of its own, placed by its own benefit and severity.
           Entries are already sorted (benefit desc, severity, type)
           and keep that order inside a group. Groups go by their largest benefit, then severity, and
           on a tie the group with no smaller entries goes first. */
        var grouped = entries
            .Select((Entry, Index) => (Entry, Index))
            .GroupBy(
                e => (e.Entry.Severity, Explanation: e.Entry.Explanation ?? "", Alone: e.Entry.Explanation == null ? e.Index : -1),
                e => e.Entry)
            .OrderByDescending(g => g.Max(e => e.Benefit ?? -1))
            .ThenBy(g => g.Key.Severity switch { "Critical" => 0, "Warning" => 1, _ => 2 })
            .ThenByDescending(g => g.Min(e => e.Benefit ?? -1))
            .ToList();

        foreach (var group in grouped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = group.ToList();
            if (items.Count > 1 && group.Key.Explanation != "")
            {
                // Multiple operators with the same explanation — list compactly
                foreach (var item in items)
                {
                    var legacyTag = item.IsLegacy ? " [legacy]" : "";
                    var benefitTag = MetricFormatter.ShowsBenefit(item.Benefit)
                        ? $" (up to {(item.Benefit!.Value >= 100 ? item.Benefit.Value.ToString("N0", provider) : item.Benefit.Value.ToString("N1", provider))}% benefit)"
                        : "";
                    writer.WriteLine($"  [{item.Severity}] {item.Operator}{SourceTag(item.Source)}{legacyTag}{item.SuppressedTag}{benefitTag}: {IndentContinuationLines(item.Data, writer.NewLine)}");
                }
                writer.WriteLine($"  -> {group.Key.Explanation}");
            }
            else
            {
                // Unique explanation or no explanation — write individually
                foreach (var item in items)
                {
                    var full = item.Explanation != null ? $"{item.Data}. {item.Explanation}" : item.Data;
                    var legacyTag = item.IsLegacy ? " [legacy]" : "";
                    var benefitTag = MetricFormatter.ShowsBenefit(item.Benefit)
                        ? $" (up to {(item.Benefit!.Value >= 100 ? item.Benefit.Value.ToString("N0", provider) : item.Benefit.Value.ToString("N1", provider))}% benefit)"
                        : "";
                    writer.WriteLine($"  [{item.Severity}] {item.Operator}{SourceTag(item.Source)}{legacyTag}{item.SuppressedTag}{benefitTag}: {IndentContinuationLines(full, writer.NewLine)}");
                }
            }
        }
    }

    /// <summary>
    /// Formats a memory value given in KB to a human-readable string.
    /// Under 1,024 KB: show KB (e.g., "512 KB").
    /// 1,024 KB to 1,048,524 KB: show MB with 1 decimal (e.g., "533.3 MB").
    /// From 1,048,525 KB: show GB with 2 decimals (e.g., "2.14 GB").
    /// </summary>
    public static string FormatMemoryGrantKB(long kb, IFormatProvider? provider = null)
    {
        /* Null is the current culture, as it always was: the desktop panels that call this with no
           provider sit beside N0 figures that follow the machine, and must keep doing so. The text
           report passes its own provider. */
        provider ??= CultureInfo.CurrentCulture;

        if (kb < 1024)
            return kb.ToString("N0", provider) + " KB";
        // From 1,048,525 KB one decimal of a megabyte rounds to "1,024.0", so those are a gigabyte.
        if (kb < 1_048_525)
            return (kb / 1024.0).ToString("N1", provider) + " MB";
        return (kb / (1024.0 * 1024.0)).ToString("N2", provider) + " GB";
    }

    /// <summary>
    /// #436: marks the warnings SQL Server itself put in the plan, so they read differently from our
    /// inferences. Only the engine's are tagged — they are the minority and the ones carrying extra
    /// authority, and tagging all of them would just be noise on every line.
    /// </summary>
    private static string SourceTag(string? source) =>
        source == nameof(PlanViewer.Core.Models.PlanWarningSource.SqlServer) ? " [SQL Server]" : "";

    /// <summary>The " [suppressed: reason]" tag for a finding a .planview.json suppression matched (#651).</summary>
    private static string SuppressedTag(WarningResult w) =>
        w.IsSuppressed
            ? string.IsNullOrWhiteSpace(w.SuppressionReason)
                ? " [suppressed]"
                : $" [suppressed: {OneLine(w.SuppressionReason)}]"
            : "";

    /// <summary>
    /// What the second and later lines of a multi-line finding start with. It is deeper than any
    /// line the report writes after a finding, so AdviceContentBuilder can tell where one ends.
    /// </summary>
    public const string ContinuationIndent = "      ";

    /// <summary>
    /// Gives a multi-line message real line breaks, with its later lines indented under the finding.
    /// Every reader of this report (terminal, saved file, MCP, HTML export) shows the text as is.
    /// </summary>
    private static string IndentContinuationLines(string text, string newLine) =>
        text.Replace("\r\n", "\n").Replace("\n", newLine + ContinuationIndent);

    /// <summary>A suppression reason sits inside a finding's first line, so it stays on it.</summary>
    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// An operator's own elapsed time as a share of the time waited, as " (93%)", or
    /// " (90% of the 27,819ms waited)" when that is not the elapsed time. The findings use the same
    /// base and the same words. Empty when the statement has no elapsed time.
    /// </summary>
    internal static string ElapsedShare(long ownElapsedMs, QueryTimeResult? time, IFormatProvider provider)
    {
        if (time is not { ElapsedTimeMs: > 0 })
            return "";

        var waitedMs = time.WaitedMs ?? time.ElapsedTimeMs;
        var shareBase = PlanAnalyzer.ShareBase(waitedMs, time.ElapsedTimeMs, "", provider);
        return string.Create(provider, $" ({ownElapsedMs * 100.0 / waitedMs:N0}%{(shareBase == "" ? "" : " " + shareBase)})");
    }

    private static void CollectNodeTimings(
        OperatorResult node,
        List<(OperatorResult Node, long OwnCpuMs, long OwnElapsedMs)> timings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Skip exchanges — negligible own work, misleading elapsed times
        if (node.PhysicalOp != "Parallelism")
        {
            // Own times come from the analyzer (PlanAnalyzer.Timing), which works per thread,
            // looks through pass-through operators and subtracts whole batch zones. The row-mode
            // subtraction that used to live here took only a batch child's own time, so a
            // Stream Aggregate over a batch Sort was charged the Sort's whole subtree.
            var ownCpu = node.OwnCpuMs ?? 0;
            var ownElapsed = node.OwnElapsedMs ?? 0;

            // Own elapsed with no own CPU counts too: the children are already subtracted, so it
            // is time this operator spent waiting (a seek blocked on a lock, for one).
            if (ownCpu > 0 || ownElapsed > 0)
                timings.Add((node, ownCpu, ownElapsed));
        }

        foreach (var child in node.Children)
            CollectNodeTimings(child, timings, cancellationToken);
    }

}
