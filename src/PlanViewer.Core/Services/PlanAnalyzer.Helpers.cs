using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class PlanAnalyzer
{
    /* MarkLegacyWarnings matches on WarningType alone, and a type name is not unique to us:
       "Implicit Conversion" is rule 29's legacy-listed type AND what the parser stamps on the
       engine's own PlanAffectingConvert element (Source = SqlServer). Matching by name only
       therefore branded the ENGINE's record "[SQL Server] [legacy]" — a badge that exists to
       flag our un-migrated rules on a warning that is not ours at all. TryOverrideSeverity
       matched by name too until #575, and routed a user's rule-number override onto engine
       warnings the rule never produced (its Contains matching sent every engine Spill variant
       to rule 7 and "Memory Grant" to rule 9). Legacy status and rule severity are facts about
       OUR rules, so anything the engine said is skipped by both. */
    private static void MarkLegacyWarnings(PlanStatement stmt)
    {
        foreach (var w in stmt.PlanWarnings)
        {
            if (w.Source != PlanWarningSource.SqlServer && LegacyWarningTypes.Contains(w.WarningType))
                w.IsLegacy = true;
        }
        if (stmt.RootNode != null)
            MarkLegacyWarningsOnTree(stmt.RootNode);
    }

    private static void MarkLegacyWarningsOnTree(PlanNode node)
    {
        foreach (var w in node.Warnings)
        {
            if (w.Source != PlanWarningSource.SqlServer && LegacyWarningTypes.Contains(w.WarningType))
                w.IsLegacy = true;
        }
        foreach (var child in node.Children)
            MarkLegacyWarningsOnTree(child);
    }

    /* #456 follow-up: the analyzer walks every statement — stored procedure and UDF bodies
       included — through PlanStatements.EnumerateAll, but this pass still walked batch.Statements,
       so a user's severity override applied to a warning on the outer batch and silently did not
       apply to the identical warning inside an EXEC <procedure> body. (MarkLegacyWarnings does not
       have this problem: it is called per-statement from inside the analyzer's EnumerateAll loop,
       so it was carried along when that loop learned to descend.) */
    private static void ApplySeverityOverrides(ParsedPlan plan, AnalyzerConfig cfg)
    {
        foreach (var stmt in PlanStatements.EnumerateAll(plan))
        {
            foreach (var w in stmt.PlanWarnings)
                TryOverrideSeverity(w, cfg);

            if (stmt.RootNode != null)
                ApplyOverridesToTree(stmt.RootNode, cfg);
        }
    }

    private static void ApplyOverridesToTree(PlanNode node, AnalyzerConfig cfg)
    {
        foreach (var w in node.Warnings)
            TryOverrideSeverity(w, cfg);
        foreach (var child in node.Children)
            ApplyOverridesToTree(child, cfg);
    }

    private static void TryOverrideSeverity(PlanWarning warning, AnalyzerConfig cfg)
    {
        /* The engine's warnings carry no rule number because no rule of ours produced them; see
           the comment on MarkLegacyWarnings for what the name-only matching did to them here. */
        if (warning.Source == PlanWarningSource.SqlServer)
            return;

        /* #575: the rule that emits a finding stamps its number on it. Overrides used to find the
           rule by matching WarningType against a rule-to-name table, and that table had no entry
           for rules 34-37 and 39, for two of rule 30's three finding types, or for rule 10's RID
           Lookup, so an override for any of them was silently ignored. */
        if (warning.RuleNumber is not int ruleNumber)
            return;

        var overrideSeverity = cfg.GetSeverityOverride(ruleNumber);
        if (overrideSeverity == null) return;

        if (Enum.TryParse<PlanWarningSeverity>(overrideSeverity, ignoreCase: true, out var severity))
            warning.Severity = severity;
    }

    /// Determines whether a row estimate mismatch actually caused observable harm.
    /// Returns a description of the harm, or null if the bad estimate is benign.
    ///
    /// False-positive suppression (from reviewer feedback):
    /// - Root node (no parent) that did not spill — nothing above to be harmed by the bad estimate
    /// - Sort that didn't spill — the estimate was wrong but no harm done
    ///
    /// Real harm:
    /// - The node itself has a spill warning (bad estimate → bad memory grant)
    /// - The node is a join (wrong join type or excessive inner side work)
    /// - A parent join may have chosen the wrong strategy based on bad row count
    /// - A parent Sort/Hash spilled (downstream estimate caused bad grant)
    /// </summary>
    /// <summary>
    /// Returns a short label describing what a wait type means (e.g., "I/O: reading from disk").
    /// Public for use by UI components that annotate wait stats inline.
    /// </summary>
    public static string GetWaitLabel(string waitType)
    {
        var wt = waitType.ToUpperInvariant();
        return wt switch
        {
            _ when wt.StartsWith("PAGEIOLATCH") => "I/O: reading data from disk",
            _ when wt.Contains("IO_COMPLETION") => "I/O: spills to TempDB or eager writes",
            _ when wt == "SOS_SCHEDULER_YIELD" => "CPU: scheduler yielding",
            _ when wt.StartsWith("CXPACKET") || wt.StartsWith("CXCONSUMER") => "parallelism: thread skew",
            _ when wt.StartsWith("CXSYNC") => "parallelism: exchange synchronization",
            _ when wt == "HTBUILD" => "hash: building hash table",
            _ when wt == "HTDELETE" => "hash: cleaning up hash table",
            _ when wt == "HTREPARTITION" => "hash: repartitioning",
            _ when wt.StartsWith("HT") => "hash operation",
            _ when wt == "BPSORT" => "batch sort",
            _ when wt == "BMPBUILD" => "bitmap filter build",
            _ when wt.Contains("MEMORY_ALLOCATION_EXT") => "memory allocation",
            _ when wt.StartsWith("PAGELATCH") => "page latch: in-memory contention",
            _ when wt.StartsWith("LATCH_") => "latch contention",
            _ when wt.StartsWith("LCK_") => "lock contention",
            _ when wt == "LOGBUFFER" => "transaction log writes",
            _ when wt == "ASYNC_NETWORK_IO" => "network: client not consuming results",
            _ when wt == "SOS_PHYS_PAGE_CACHE" => "physical page cache contention",
            _ => ""
        };
    }

    /// <summary>
    /// Returns true if the statement has significant I/O waits (PAGEIOLATCH_*, IO_COMPLETION).
    /// Used for severity elevation decisions where I/O specifically indicates disk access.
    /// Thresholds: I/O waits >= 20% of total wait time AND >= 100ms absolute.
    /// </summary>
    private static bool HasSignificantIoWaits(List<WaitStatInfo> waits)
    {
        if (waits.Count == 0)
            return false;

        var totalMs = waits.Sum(w => w.WaitTimeMs);
        if (totalMs == 0)
            return false;

        long ioMs = 0;
        foreach (var w in waits)
        {
            var wt = w.WaitType.ToUpperInvariant();
            if (wt.StartsWith("PAGEIOLATCH") || wt.Contains("IO_COMPLETION"))
                ioMs += w.WaitTimeMs;
        }

        var pct = (double)ioMs / totalMs * 100;
        return ioMs >= 100 && pct >= 20;
    }

    private static bool AllocatesResources(PlanNode node)
    {
        // Operators that get memory grants or allocate structures based on row estimates.
        // Hash Match (hash table), Sort (sort buffer), Spool (worktable).
        var op = node.PhysicalOp;
        return op.StartsWith("Hash", StringComparison.OrdinalIgnoreCase)
            || op.StartsWith("Sort", StringComparison.OrdinalIgnoreCase)
            || op.EndsWith("Spool", StringComparison.OrdinalIgnoreCase);
    }

    private static string? AssessEstimateHarm(PlanNode node, double ratio)
    {
        // The node itself has a spill — an underestimate caused a small memory grant.
        if (IsSpillFromUnderestimate(node, ratio))
        {
            return "The underestimate likely caused an insufficient memory grant, leading to a spill to TempDB.";
        }

        // Root node: no parent to harm.
        // The synthetic statement root (SELECT/INSERT/etc.) has NodeId == -1.
        if (node.Parent == null || node.Parent.NodeId == -1)
            return null;

        // Sort/Hash that did NOT spill — estimate was wrong but no observable harm
        if ((node.PhysicalOp.Contains("Sort", StringComparison.OrdinalIgnoreCase) ||
             node.PhysicalOp.Contains("Hash", StringComparison.OrdinalIgnoreCase)) &&
            !HasSpillWarning(node))
        {
            return null;
        }

        // The node is a join — bad estimate means wrong join type or excessive work
        // Adaptive joins (2017+) switch strategy at runtime, so the estimate didn't lock in a bad choice.
        if (node.LogicalOp.Contains("Join", StringComparison.OrdinalIgnoreCase) && !node.IsAdaptive)
        {
            return ratio >= 10.0
                ? "The underestimate may have caused the optimizer to make poor choices."
                : "The overestimate may have caused the optimizer to make poor choices.";
        }

        // Walk up to check if a parent was harmed by this bad estimate
        var ancestor = node.Parent;
        while (ancestor != null)
        {
            // Transparent operators — skip through
            if (ancestor.PhysicalOp == "Parallelism" ||
                ancestor.PhysicalOp == "Compute Scalar" ||
                ancestor.PhysicalOp == "Segment" ||
                ancestor.PhysicalOp == "Sequence Project" ||
                ancestor.PhysicalOp == "Top" ||
                ancestor.PhysicalOp == "Filter")
            {
                ancestor = ancestor.Parent;
                continue;
            }

            // Parent join — bad row count from below caused wrong join choice
            // Adaptive joins handle this at runtime, so skip them.
            if (ancestor.LogicalOp.Contains("Join", StringComparison.OrdinalIgnoreCase))
            {
                if (ancestor.IsAdaptive)
                    return null; // Adaptive join self-corrects — no harm

                return ratio >= 10.0
                    ? $"The underestimate may have caused the optimizer to make poor choices."
                    : $"The overestimate may have caused the optimizer to make poor choices.";
            }

            // Parent Sort/Hash that spilled — downstream bad estimate caused the spill
            if (IsSpillFromUnderestimate(ancestor, ratio))
                return $"The underestimate contributed to {ancestor.PhysicalOp} (Node {ancestor.NodeId}) spilling to TempDB.";

            // Parent Sort/Hash with no spill, or one that an overestimate does not explain — benign
            if (ancestor.PhysicalOp.Contains("Sort", StringComparison.OrdinalIgnoreCase) ||
                ancestor.PhysicalOp.Contains("Hash", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // Any other operator — stop walking
            break;
        }

        // Default: the estimate is off but we can't identify specific harm
        return null;
    }

    /// <summary>
    /// The one test for "this warning says an operator spilled", shared by the analyzer and the
    /// scorer. A Sort, Hash or Exchange detail element carries <see cref="PlanWarning.SpillDetails"/>.
    /// A bare SpillToTempDb and SpillOccurred carry none (#1003).
    /// </summary>
    internal static bool IsSpillWarning(PlanWarning warning) =>
        warning.SpillDetails != null
        || warning.WarningType is "Spill to TempDb" or "Spill Occurred";

    /// <summary>
    /// True when the node has a spill of any kind (see <see cref="IsSpillWarning"/>).
    /// </summary>
    internal static bool HasSpillWarning(PlanNode node) => node.Warnings.Any(IsSpillWarning);

    /// <summary>True when the node spilled because its memory grant was too small, which an exchange never does.</summary>
    internal static bool HasGrantSpill(PlanNode node) =>
        node.Warnings.Any(w => IsSpillWarning(w) && !IsExchangeSpill(w, node));

    /// <summary>
    /// True when <paramref name="spilled"/> spilled because its grant was sized for too few rows.
    /// <paramref name="ratio"/> is actual to estimated rows, of the operator itself or of its input.
    /// A join is left out: its grant holds its build input, which neither its output nor its other input sizes.
    /// </summary>
    internal static bool IsSpillFromUnderestimate(PlanNode spilled, double ratio) =>
        ratio >= 10.0 && HasGrantSpill(spilled)
        && !spilled.LogicalOp.Contains("Join", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a spill warning is an exchange's spill. A bare SpillToTempDb on a Parallelism
    /// operator is one too: it comes beside the ExchangeSpillDetails that describe the same spill.
    /// </summary>
    internal static bool IsExchangeSpill(PlanWarning warning, PlanNode node) =>
        warning.SpillDetails?.SpillType == "Exchange" || node.PhysicalOp == "Parallelism";

    /// <summary>
    /// Formats a node reference for use in warning messages. Includes object name
    /// for data access operators where it helps identify which table is involved.
    /// </summary>
    private static string FormatNodeRef(PlanNode node)
    {
        if (!string.IsNullOrEmpty(node.ObjectName))
        {
            var objRef = !string.IsNullOrEmpty(node.DatabaseName)
                ? $"{node.DatabaseName}.{node.ObjectName}"
                : node.ObjectName;
            return $"{node.PhysicalOp} on {objRef} (Node {node.NodeId})";
        }

        return $"{node.PhysicalOp} (Node {node.NodeId})";
    }

    /* #579: the rules that look for a hint or a keyword in the query text (MAXDOP 1, MAXDOP 2,
       RECOMPILE, OPTIMIZE FOR UNKNOWN, NOT IN, a cursor declaration, a row goal's cause) matched the raw
       StatementText, so the words inside a string literal or a comment counted as code. This
       blanks string-literal contents and whole comments with spaces, keeping every other character
       where it was, so a match in the result is a match in the code. The scan follows
       ParameterSubstitution's: '...' with doubled-quote escapes, -- to the end of the line, and
       block comments, which nest in T-SQL. Delimited identifiers ("..." and [...]) are stepped
       over unchanged, so a quote or a dash inside one does not start a string or a comment. */
    internal static string MaskCommentsAndLiterals(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var chars = text.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            var c = chars[i];
            if (c == '\'' || c == '"' || c == '[')
            {
                var close = c == '[' ? ']' : c;
                var end = i + 1;
                while (end < chars.Length)
                {
                    if (chars[end] == close)
                    {
                        if (end + 1 < chars.Length && chars[end + 1] == close)
                        {
                            end += 2;
                            continue;
                        }
                        break;
                    }
                    end++;
                }
                if (c == '\'')
                {
                    for (var k = i + 1; k < end && k < chars.Length; k++)
                        chars[k] = ' ';
                }
                i = end + 1;
                continue;
            }

            if (c == '-' && i + 1 < chars.Length && chars[i + 1] == '-')
            {
                while (i < chars.Length && chars[i] != '\n' && chars[i] != '\r')
                    chars[i++] = ' ';
                continue;
            }

            if (c == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
            {
                var depth = 0;
                while (i < chars.Length)
                {
                    if (chars[i] == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
                    {
                        depth++;
                        chars[i++] = ' ';
                        chars[i++] = ' ';
                        continue;
                    }
                    if (chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')
                    {
                        depth--;
                        chars[i++] = ' ';
                        chars[i++] = ' ';
                        if (depth == 0)
                            break;
                        continue;
                    }
                    if (chars[i] != '\n' && chars[i] != '\r')
                        chars[i] = ' ';
                    i++;
                }
                continue;
            }

            i++;
        }

        return new string(chars);
    }

    /// <summary>
    /// Identifies the specific cause of a row goal from the statement text.
    /// Returns a specific cause when detectable, or a generic list as fallback.
    /// </summary>
    private static string IdentifyRowGoalCause(string stmtText)
    {
        if (string.IsNullOrEmpty(stmtText))
            return "TOP, EXISTS, IN, or FAST hint";

        var text = MaskCommentsAndLiterals(stmtText).ToUpperInvariant();
        var causes = new List<string>(4);

        if (Regex.IsMatch(text, @"\bTOP\b"))
            causes.Add("TOP");
        if (Regex.IsMatch(text, @"\bEXISTS\b"))
            causes.Add("EXISTS");
        // IN with subquery — bare "IN (" followed by SELECT, not just "IN (1,2,3)"
        if (Regex.IsMatch(text, @"\bIN\s*\(\s*SELECT\b"))
            causes.Add("IN (subquery)");
        if (Regex.IsMatch(text, @"\bFAST\b"))
            causes.Add("FAST hint");

        return causes.Count > 0
            ? string.Join(", ", causes)
            : "TOP, EXISTS, IN, or FAST hint";
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : TextCut.Head(value, maxLength) + "...";
    }
}
