using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// Identity of the object a scan or seek predicate belongs to — enough to tell its own columns
/// apart from a column on another table, or an outer reference a Nested Loops join passed it one
/// row at a time (#564). Built once in <see cref="PlanAnalyzer"/>'s
/// <c>DetectNonSargablePredicate</c> and threaded down through <c>DetectNonSargablePattern</c> in
/// place of the old <c>isTableVariableScan</c> flag (#561). Internal, not private, so string-level
/// tests can build one directly instead of loading a fixture plan.
/// </summary>
/// <param name="Alias">The scan's alias, or null when it has none. The parser strips brackets.</param>
/// <param name="Table">
/// The last part of the scan's object name — a real table's bare name, a temp table cleaned to
/// <c>#t</c>, or a table variable's own <c>@tv</c> (its ObjectName never carries a schema, so this
/// is the whole name).
/// </param>
/// <param name="IsTableVariable">Mirrors <c>PlanAnalyzer.IsTableVariable(node)</c>.</param>
/// <param name="BareOuterReferences">
/// Bare column names — never a real table's or a temp table's, always another unaliased table
/// variable's — that reach this scan as an outer reference rather than one of its own columns. Only
/// populated by ancestor Nested Loops whose INNER input holds this scan; see
/// <c>PlanAnalyzer.CollectBareOuterReferences</c>.
/// </param>
internal readonly record struct ScanIdentity(
    string? Alias,
    string? Table,
    bool IsTableVariable,
    IReadOnlySet<string> BareOuterReferences);

public static partial class PlanAnalyzer
{
    private static bool HasBatchModeNode(PlanNode node)
    {
        var mode = node.ActualExecutionMode ?? node.ExecutionMode;
        if (string.Equals(mode, "Batch", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var child in node.Children)
        {
            if (HasBatchModeNode(child))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when a node scans or modifies a table variable rather than a real table. The scan's
    /// Object element renders a table variable's name as "[@tv]", where a real table always has a
    /// schema: "[db].[dbo].[t]". A schema's name can start with @ too, so it takes both.
    /// </summary>
    internal static bool IsTableVariable(PlanNode node) =>
        string.IsNullOrEmpty(node.SchemaName)
        && !string.IsNullOrEmpty(node.ObjectName) && node.ObjectName.StartsWith('@');

    /* #440: collects the operators it found, because this walk already knows exactly which ones
       touched a table variable and used to throw that away. Two lists rather than one, since the
       two warnings this feeds are about different operators: every operator referencing a table
       variable, versus only the ones modifying it (which is what forces the plan serial). */
    private static void CheckForTableVariables(PlanNode node, bool isModification,
        ref bool hasTableVar, ref bool modifiesTableVar,
        List<int>? referencingNodeIds = null, List<int>? modifyingNodeIds = null)
    {
        if (IsTableVariable(node))
        {
            hasTableVar = true;
            referencingNodeIds?.Add(node.NodeId);
            // The modification target is typically an Insert/Update/Delete operator on a table variable
            if (isModification && (node.PhysicalOp.Contains("Insert", StringComparison.OrdinalIgnoreCase)
                || node.PhysicalOp.Contains("Update", StringComparison.OrdinalIgnoreCase)
                || node.PhysicalOp.Contains("Delete", StringComparison.OrdinalIgnoreCase)
                || node.PhysicalOp.Contains("Merge", StringComparison.OrdinalIgnoreCase)))
            {
                modifiesTableVar = true;
                modifyingNodeIds?.Add(node.NodeId);
            }
        }
        foreach (var child in node.Children)
            CheckForTableVariables(child, isModification, ref hasTableVar, ref modifiesTableVar,
                referencingNodeIds, modifyingNodeIds);
    }

    /// <summary>
    /// Detects the NOT IN with nullable column pattern: statement has NOT IN,
    /// and a nearby Nested Loops Anti Semi Join has an IS NULL residual predicate.
    /// Checks ancestors and their children (siblings of ancestors) since the IS NULL
    /// predicate may be on a sibling Anti Semi Join rather than a direct parent.
    /// When the outer key is NOT NULL there is no such join, and the only IS NULL test is on the
    /// subquery's column, below the spool: see <see cref="SpoolChecksNotInColumn"/>.
    /// </summary>
    private static bool HasNotInPattern(PlanNode spoolNode, PlanStatement stmt)
    {
        // Check statement text for NOT IN
        if (string.IsNullOrEmpty(stmt.StatementText) ||
            !Regex.IsMatch(MaskCommentsAndLiterals(stmt.StatementText), @"\bNOT\s+IN\b", RegexOptions.IgnoreCase)) // #579
            return false;

        // Walk up the tree checking ancestors and their children
        var parent = spoolNode.Parent;
        while (parent != null)
        {
            if (IsAntiSemiJoinWithIsNull(parent))
                return true;

            // Check siblings: the IS NULL predicate may be on a sibling Anti Semi Join
            // (e.g. outer NL Anti Semi Join has two children: inner NL Anti Semi Join + Row Count Spool)
            foreach (var sibling in parent.Children)
            {
                if (sibling != spoolNode && IsAntiSemiJoinWithIsNull(sibling))
                    return true;
            }

            parent = parent.Parent;
        }

        return SpoolChecksNotInColumn(spoolNode, stmt);
    }

    /// <summary>
    /// True when the IS NULL test below the spool is the one NOT IN adds. NOT IN compiles to two anti
    /// semi joins that read the subquery's column: one looks for the match, and the spool's looks for a
    /// NULL. NOT EXISTS (... WHERE col IS NULL) has the second alone, so the test counts only when
    /// another anti semi join reads the same column of the same table as its subquery input.
    /// </summary>
    private static bool SpoolChecksNotInColumn(PlanNode spool, PlanStatement stmt)
    {
        if (!NotInSubqueryRegex.IsMatch(MaskCommentsAndLiterals(stmt.StatementText)))
            return false;

        var below = SubtreeNodes(spool).ToList();
        var root = spool;
        while (root.Parent != null)
            root = root.Parent;

        foreach (var join in SubtreeNodes(root))
        {
            if (join.Children.Count < 2 || !join.LogicalOp.Contains("Anti Semi", StringComparison.OrdinalIgnoreCase))
                continue;

            // A right anti semi join returns the rows of its second input, so its first is the subquery.
            var isRight = join.LogicalOp.StartsWith("Right", StringComparison.OrdinalIgnoreCase);
            var subquery = SubtreeNodes(join.Children[isRight ? 0 : 1]).ToList();
            if (subquery.Contains(spool))
                continue; // the spool's own join

            foreach (var access in subquery)
            {
                if (string.IsNullOrEmpty(access.ObjectName) || string.IsNullOrEmpty(access.OutputColumns)
                    || !below.Any(n => IsSameTableReference(n, access)))
                    continue;

                if (access.OutputColumns.Split(", ").Any(column => below.Any(n => TestsColumnForNull(n, access, column))))
                    return true;
            }
        }

        return false;
    }

    private static bool IsSameTableReference(PlanNode a, PlanNode b) =>
        string.Equals(a.DatabaseName, b.DatabaseName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.ObjectName, b.ObjectName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.ObjectAlias, b.ObjectAlias, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="node"/> tests a column for NULL, in its predicate or in a seek to NULL.
    /// <paramref name="column"/> is written as the parser writes it, <c>table.col</c> or <c>col</c>.
    /// </summary>
    private static bool TestsColumnForNull(PlanNode node, PlanNode owner, string column)
    {
        if (node.SeekComparisons.Any(c => c is { Operator: "=", Value: "NULL" }
            && c.Column.Equals(column, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (string.IsNullOrEmpty(node.Predicate))
            return false;

        var name = "[" + column[(column.LastIndexOf('.') + 1)..] + "]";
        if (!string.IsNullOrEmpty(owner.ObjectAlias))
            name = "[" + owner.ObjectAlias + "]." + name;

        var start = 0;
        foreach (Match match in LogicalOperatorRegex.Matches(node.Predicate))
        {
            if (!match.Groups[1].Success)
                continue;
            if (IsNullTestOf(node.Predicate[start..match.Index], name))
                return true;
            start = match.Index + match.Length;
        }

        return IsNullTestOf(node.Predicate[start..], name);
    }

    private static bool IsNullTestOf(string comparison, string name) =>
        comparison.Contains(name, StringComparison.OrdinalIgnoreCase)
        && MaskQuotedText(comparison).Contains(" IS NULL", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<PlanNode> SubtreeNodes(PlanNode root)
    {
        var pending = new Stack<PlanNode>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            yield return node;
            foreach (var child in node.Children)
                pending.Push(child);
        }
    }

    private static bool IsAntiSemiJoinWithIsNull(PlanNode node) =>
        node.PhysicalOp == "Nested Loops" &&
        node.LogicalOp.Contains("Anti Semi", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrEmpty(node.Predicate) &&
        node.Predicate.Contains("IS NULL", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true for rowstore scan operators (Index Scan, Clustered Index Scan,
    /// Table Scan). Excludes columnstore scans, spools, and constant scans. A columnstore scan
    /// can carry a rowstore operator name, so the Storage attribute is read too (#811).
    /// </summary>
    private static bool IsRowstoreScan(PlanNode node)
    {
        return node.PhysicalOp.Contains("Scan", StringComparison.OrdinalIgnoreCase) &&
               !node.PhysicalOp.Contains("Spool", StringComparison.OrdinalIgnoreCase) &&
               !node.PhysicalOp.Contains("Constant", StringComparison.OrdinalIgnoreCase) &&
               !node.PhysicalOp.Contains("Columnstore", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(node.StorageType, "ColumnStore", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when the predicate contains ONLY PROBE() bitmap filter(s)
    /// with no real residual predicate. PROBE alone is a bitmap filter pushed
    /// down from a hash join — not interesting by itself. If a real predicate
    /// exists alongside PROBE (e.g. "[col]=(1) AND PROBE(...)"), returns false.
    /// </summary>
    private static bool IsProbeOnly(string predicate)
    {
        // Strip all PROBE(...) expressions — PROBE args can contain nested parens
        var stripped = Regex.Replace(predicate, @"PROBE\s*\([^()]*(?:\([^()]*\)[^()]*)*\)", "",
            RegexOptions.IgnoreCase).Trim();

        // Remove leftover AND/OR connectors and whitespace
        stripped = Regex.Replace(stripped, @"\b(AND|OR)\b", "", RegexOptions.IgnoreCase).Trim();

        // If nothing meaningful remains, it was PROBE-only
        return stripped.Length == 0;
    }

    /// <summary>
    /// Strips PROBE(...) bitmap filter expressions from a predicate for display,
    /// leaving only the real residual predicate columns.
    /// </summary>
    private static string StripProbeExpressions(string predicate)
    {
        var stripped = Regex.Replace(predicate, @"\s*AND\s+PROBE\s*\([^()]*(?:\([^()]*\)[^()]*)*\)", "",
            RegexOptions.IgnoreCase);
        stripped = Regex.Replace(stripped, @"PROBE\s*\([^()]*(?:\([^()]*\)[^()]*)*\)\s*AND\s+", "",
            RegexOptions.IgnoreCase);
        stripped = Regex.Replace(stripped, @"PROBE\s*\([^()]*(?:\([^()]*\)[^()]*)*\)", "",
            RegexOptions.IgnoreCase);
        return stripped.Trim();
    }

    /// <summary>
    /// Returns true for any scan operator including columnstore.
    /// Excludes spools and constant scans.
    /// </summary>
    private static bool IsScanOperator(PlanNode node)
    {
        return node.PhysicalOp.Contains("Scan", StringComparison.OrdinalIgnoreCase) &&
               !node.PhysicalOp.Contains("Spool", StringComparison.OrdinalIgnoreCase) &&
               !node.PhysicalOp.Contains("Constant", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Detects non-SARGable patterns in scan predicates.
    /// Returns a description of the issue, or null if the predicate is fine.
    /// </summary>
    private static string? DetectNonSargablePredicate(PlanNode node)
    {
        if (string.IsNullOrEmpty(node.Predicate))
            return null;

        // Only check rowstore scan operators — columnstore is designed to be scanned
        if (!IsRowstoreScan(node))
            return null;

        return DetectNonSargablePattern(node.Predicate, BuildScanIdentity(node));
    }

    /// <summary>
    /// The <see cref="ScanIdentity"/> for a scan node, or null when it has no Object element at
    /// all — DetectNonSargablePattern falls back to its old, coarser behavior in that case rather
    /// than trying to match ownership against an identity with nothing in it.
    /// </summary>
    private static ScanIdentity? BuildScanIdentity(PlanNode node)
    {
        if (string.IsNullOrEmpty(node.ObjectName))
            return null;

        // ObjectName is "schema.table" (a table variable's has no schema, so it's just "@tv");
        // the owner a predicate names is always the bare table, never schema-qualified (#564).
        var table = ShowPlanParser.BareTableName(node.SchemaName, node.ObjectName);

        return new ScanIdentity(node.ObjectAlias, table, IsTableVariable(node), CollectBareOuterReferences(node));
    }

    /// <summary>
    /// Bare column names (#564) that reach <paramref name="node"/> as an outer reference from
    /// another unaliased table variable, rather than one of node's own columns — the two look
    /// identical once rendered bare (#561), so a predicate can't tell them apart by text alone.
    ///
    /// <para>Walks up through every Nested Loops ancestor whose INNER input (second child) holds
    /// node, the same as the plan diagram's own outer-vs-inner split, and keeps the outer references
    /// that name no table. A table-qualified one always names a different table than node's own bare
    /// columns, so only a bare one can ever collide with one. A Nested Loops whose OUTER input
    /// holds node contributes nothing: that input is where the reference comes from, not where it is
    /// consumed, so node is not the one reading it.</para>
    /// </summary>
    private static HashSet<string> CollectBareOuterReferences(PlanNode node)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var child = node;
        var ancestor = node.Parent;

        while (ancestor != null)
        {
            if (ancestor.PhysicalOp == "Nested Loops" &&
                ancestor.Children.Count > 1 &&
                ancestor.Children[1] == child)
            {
                names.UnionWith(ancestor.BareOuterReferences);
            }

            child = ancestor;
            ancestor = ancestor.Parent;
        }

        return names;
    }

    /// <summary>
    /// The pattern half of <see cref="DetectNonSargablePredicate"/>: which non-SARGable shape, if
    /// any, a predicate ScalarString has.
    ///
    /// <para>Internal so predicate shapes can be tested as raw strings. The shapes that matter
    /// (compound AND/OR predicates, date ranges, parenthesized groups, AND inside a literal or a
    /// bracketed name) outnumber any sensible set of plan fixtures, and every one of them is
    /// decided entirely in this method and the helpers it calls.</para>
    ///
    /// <para><paramref name="identity"/> is the scanned object the caller has confirmed the predicate
    /// belongs to (#561, #564) — null keeps today's coarser behavior unchanged for every existing
    /// caller: any dotted name counts as a column, and no bare name does. A real table or an aliased
    /// table variable always renders its own column dotted, at minimum [table].[col] or
    /// [alias].[col], but an unaliased table variable's own column has no dotted qualifier at all —
    /// see <see cref="ColumnReferenceRegex"/> and <see cref="IsColumnReference"/>.</para>
    /// </summary>
    internal static string? DetectNonSargablePattern(string predicate, ScanIdentity? identity = null)
    {
        // The predicate with its quoted text blanked, the same length, so that a position in one is
        // the same position in the other. Code is looked for here; names are read from predicate.
        var code = MaskQuotedText(predicate);

        // CASE expression in predicate — check first because CASE bodies
        // often contain CONVERT_IMPLICIT that isn't the root cause
        if (CaseReadsColumn(predicate, code, identity))
            return "CASE expression in predicate";

        // CONVERT_IMPLICIT — most common non-SARGable pattern, but only when it converts the
        // COLUMN. Converting the parameter up to the column's type costs nothing (#436).
        if (ConvertImplicitWrapsColumn(predicate, identity))
            return "Implicit conversion (CONVERT_IMPLICIT)";

        // Both loops below ask which side of its comparison each function call is on. A
        // predicate can hold thousands of calls, so the comparisons are found once and each
        // side is read once.
        var comparisons = new PredicateComparisons(predicate, identity);

        // ISNULL / COALESCE wrapping column — on the column side only. ISNULL(@p, 0) on the
        // parameter side is a runtime constant and seeks fine; flagging it contradicted this
        // warning's own "wrapping a column" message. col = ISNULL(@p, col) is still caught,
        // because the column sits inside the function, on its side of the comparison.
        foreach (Match isnullMatch in IsnullCoalesceRegex.Matches(code))
        {
            if (comparisons.IsFunctionOnColumnSide(isnullMatch.Index))
                return "ISNULL/COALESCE wrapping column";
        }

        // Common function calls on columns — but only if the function wraps a column,
        // not a parameter/variable. Split on comparison operators to check which side
        // the function is on. Predicate format: [db].[schema].[table].[col]>func(...)
        // Every match, not just the first: a parameter-side CONVERT_IMPLICIT now falls through to
        // here, and it is skipped below. Taking only the first match would let a benign conversion
        // sitting to the left of a real function-on-column hide it (#436).
        foreach (Match funcMatch in FunctionInPredicateRegex.Matches(code))
        {
            var funcName = funcMatch.Groups[1].Value.ToUpperInvariant();
            if (funcName != "CONVERT_IMPLICIT" && comparisons.IsFunctionOnColumnSide(funcMatch.Index))
                return $"Function call ({funcName}) on column";
        }

        // Leading wildcard LIKE
        if (LeadingWildcardLikeRegex.IsMatch(predicate))
            return "Leading wildcard LIKE pattern";

        return null;
    }

    /// <summary>
    /// Whether any CASE in a predicate has a column inside it (#811). A CASE built only from
    /// parameters and constants is worked out once, and the column it is compared to still seeks.
    /// </summary>
    private static bool CaseReadsColumn(string predicate, string code, ScanIdentity? identity)
    {
        // Where the last CASE read ends: a CASE nested inside it was checked as part of it.
        var readUpTo = 0;

        foreach (Match match in CaseInPredicateRegex.Matches(code))
        {
            if (match.Index < readUpTo)
                continue;

            var depth = 0;
            var end = -1;
            for (var token = CaseTokenRegex.Match(predicate, match.Index); token.Success; token = token.NextMatch())
            {
                var keyword = token.Groups[1].Value;
                if (keyword.Length == 0)
                    continue; // a string literal or a bracketed name

                depth += keyword.Equals("CASE", StringComparison.OrdinalIgnoreCase) ? 1 : -1;
                if (depth == 0)
                {
                    end = token.Index + token.Length;
                    break;
                }
            }

            // No END means the text was cut off and what it reads is unknown: keep the finding.
            if (end < 0 || IsColumnReference(predicate[match.Index..end], identity))
                return true;

            readUpTo = end;
        }

        return false;
    }

    /// <summary>
    /// Checks whether any CONVERT_IMPLICIT in a predicate converts a COLUMN, which is the only
    /// version of it that costs a seek.
    ///
    /// <para><b>Why this is not just "contains CONVERT_IMPLICIT" (#436).</b> Data type precedence
    /// decides which side SQL Server converts, and it converts the LOWER-precedence side. Comparing a
    /// numeric(18,0) column to an int parameter converts the parameter UP:
    /// <c>[db].[dbo].[t].[col]=CONVERT_IMPLICIT(numeric(18,0),[@0],0)</c>. The column is untouched and
    /// still seekable — SQL Server will seek straight through that predicate given an index, and it
    /// raises no PlanAffectingConvert warning of its own. The damaging shape is the mirror image,
    /// <c>CONVERT_IMPLICIT(nvarchar(40),[db].[dbo].[t].[col],0)=[@d]</c>, where the conversion wraps
    /// the column and every row has to be converted before it can be compared.</para>
    ///
    /// <para>So the question is not whether a conversion is present but what is inside it, which is
    /// why this reads the CONVERT_IMPLICIT argument list rather than splitting on the comparison
    /// operator the way <see cref="PredicateComparisons.IsFunctionOnColumnSide"/> does. The first
    /// argument is the target type and carries no brackets; a column reference in the remainder is
    /// the conversion input.</para>
    ///
    /// <para>Internal so the column-vs-variable line can be tested against raw predicate strings in
    /// showplan shape. <paramref name="identity"/> covers the unaliased table-variable case — a bare
    /// name with no dotted qualifier, e.g. <c>CONVERT_IMPLICIT(nvarchar(20),[S],0)=[@n]</c> — which
    /// this method cannot tell from a parameter or an expression on its own, and tells that scan's
    /// own bare columns apart from a bare outer reference off a different one (#564); see
    /// <see cref="IsColumnReference"/> (#561).</para>
    /// </summary>
    internal static bool ConvertImplicitWrapsColumn(string predicate, ScanIdentity? identity = null) =>
        ColumnConversions(predicate, identity).Any();

    /// <summary>
    /// The argument list of each CONVERT_IMPLICIT around a column, as in <c>int,[t].[a],0</c>, or null for one that
    /// never closes: see <see cref="ConvertImplicitWrapsColumn"/>.
    /// </summary>
    private static IEnumerable<string?> ColumnConversions(string predicate, ScanIdentity? identity)
    {
        // Where the argument list of the last conversion read ends.
        var readUpTo = 0;

        var code = MaskQuotedText(predicate);
        foreach (Match match in ConvertImplicitRegex.Matches(code))
        {
            // A conversion that starts inside the arguments of one already read is skipped. Those
            // arguments were checked for a column as a whole, and a conversion written inside a
            // string literal there is text, not a conversion. Reading each nested list again took
            // time in proportion to the square of the predicate's length when conversions were
            // nested thousands deep.
            if (match.Index < readUpTo)
                continue;

            // The regex ends at the opening paren, so its last character is where the args start.
            var openParenIndex = match.Index + match.Length - 1;
            var closeParenIndex = ClosingParenthesis(code, openParenIndex);
            var arguments = closeParenIndex < 0 ? null : predicate[(openParenIndex + 1)..closeParenIndex];

            // Unparseable means we cannot tell what is being converted. Assume the worst, matching
            // IsFunctionOnColumnSide, rather than silently dropping a real conversion.
            if (arguments == null || IsColumnReference(arguments, identity))
                yield return arguments;

            if (arguments == null)
                yield break;

            readUpTo = openParenIndex + arguments.Length + 1;
        }
    }

    /// <summary>
    /// The scan's own columns that an index could seek on for this predicate, and whether the predicate requires one
    /// value of the column. Each is compared bare, with nothing of the scan on the other side, in a condition that every
    /// row must meet. An OR counts when all its branches compare the same column. The names keep their brackets.
    /// </summary>
    private static List<(string Name, bool OneValue)> SeekableColumns(PlanNode scan)
    {
        var predicate = scan.Predicate ?? "";
        var code = MaskQuotedText(predicate);
        var identity = BuildScanIdentity(scan);
        var columns = new List<(string Name, bool OneValue)>();

        var (conditions, _, isOr) = Split(0, code.Length);
        if (isOr)
            conditions = [(0, code.Length)];
        foreach (var (from, to) in conditions)
        {
            var inside = Unwrap(from, to);
            var (branches, hasAnd, _) = Split(inside.From, inside.To);
            if (hasAnd)
                continue;

            var compared = branches.Select(branch => ComparedColumn(branch.From, branch.To)).ToList();
            if (compared[0] is { } first
                && compared.All(c => string.Equals(c?.Name, first.Name, StringComparison.OrdinalIgnoreCase)))
                columns.Add((first.Name, first.OneValue && compared.Count == 1));
        }

        return columns;

        // The parts between the ANDs and ORs that are outside every parenthesis and CASE.
        (List<(int From, int To)> Parts, bool HasAnd, bool HasOr) Split(int from, int to)
        {
            var parts = new List<(int From, int To)>();
            var depth = 0;
            var start = from;
            var hasAnd = false;
            var hasOr = false;
            foreach (Match token in PredicateStructureRegex.Matches(code[from..to]))
            {
                if (token.Groups["open"].Success)
                    depth++;
                else if (token.Groups["close"].Success)
                    depth--;
                else if (depth == 0)
                {
                    if (token.Groups["or"].Success)
                        hasOr = true;
                    else
                        hasAnd = true;
                    parts.Add((start, from + token.Index));
                    start = from + token.Index + token.Length;
                }
            }

            parts.Add((start, to));
            return (parts, hasAnd, hasOr);
        }

        // Without the parentheses around the whole condition.
        (int From, int To) Unwrap(int from, int to)
        {
            while (from < to && char.IsWhiteSpace(code[from]))
                from++;
            while (to > from && char.IsWhiteSpace(code[to - 1]))
                to--;
            return from < to && code[from] == '(' && ClosingParenthesis(code, from) == to - 1 ? (from + 1, to - 1) : (from, to);
        }

        (string Name, bool OneValue)? ComparedColumn(int from, int to)
        {
            var text = predicate[from..to];
            var nullTest = NullTestRegex.Match(code[from..to]);
            if (nullTest.Success)
            {
                var tested = OwnColumn(text[..nullTest.Index]);
                return tested == null ? null : (tested, !nullTest.Groups["not"].Success);
            }

            var operators = ComparisonOperatorRegex.Matches(code[from..to]);
            if (operators.Count != 1)
                return null;

            var left = text[..operators[0].Index];
            var right = text[(operators[0].Index + operators[0].Length)..];
            if (IsColumnReference(left, identity) == IsColumnReference(right, identity))
                return null;

            if (operators[0].Groups[2].Success)
            {
                var matched = OwnColumn(left);
                return matched == null || LeadingWildcardLikeRegex.IsMatch(text) || WildcardFirstRegex.IsMatch(right)
                    ? null
                    : (matched, false);
            }

            var sign = operators[0].Groups[1].Value;
            var column = OwnColumn(left) ?? OwnColumn(right);
            return column == null || sign is not ("=" or "<" or ">" or "<=" or ">=") ? null : (column, sign == "=");
        }

        // The column when the text is one of the scan's columns and nothing else.
        string? OwnColumn(string text)
        {
            text = text.Trim();
            return BareNameRegex.IsMatch(text) && IsColumnReference(text, identity)
                ? NamePartRegex.Matches(text)[^1].Value
                : null;
        }
    }

    /// <summary>
    /// Whether <paramref name="text"/> names a column belonging to <paramref name="identity"/> —
    /// the scanned object, not a column on some other table, or an outer reference a Nested Loops
    /// join passed it in one row at a time (#564). A wrapped column stops an index seek only when it
    /// is actually the scanned table's own column: an outer reference already varies one row at a
    /// time no matter what wraps it, so it costs nothing extra, and a column on some other table was
    /// never going to seek this one anyway.
    ///
    /// <para>Null <paramref name="identity"/> means the caller has not identified a scan, and keeps
    /// this method's old, coarser behavior: <see cref="ColumnReferenceRegex"/> alone, so any dotted
    /// name counts as a column and no bare name does. That regex is still every non-null identity's
    /// first check too — a real table or an aliased table variable always renders its own column
    /// dotted, at minimum <c>[table].[col]</c> (<see cref="ColumnReferenceRegex"/>'s own comment has
    /// the full shape) — but there it is followed by an ownership check: an outer reference and a
    /// column on another table are dotted too, and the fix is telling them apart, not giving up on
    /// dotted names altogether.</para>
    ///
    /// <para>Un-owned dotted names are read with <see cref="BracketedNameRegex"/>, one at a time:</para>
    /// <list type="bullet">
    /// <item>A run of two or more bracket parts right after literal <c> as </c> is the aliased form —
    /// <c>[..].[I].[X] as [i].[X]</c> or <c>@tv.[col] as [v].[col]</c> — and it owns the scan only when
    /// the scan has an alias and it matches the LAST-BUT-ONE part, the alias right before the column
    /// (case-insensitively). The part before <c> as </c> is not a reference of its own — in a self
    /// join it names the OTHER instance of the same table, under its own alias — so it is skipped
    /// outright rather than read as a second, competing reference.</item>
    /// <item>A run of two or more bracket parts with no <c> as </c> before it is the unaliased dotted
    /// form — <c>[db].[schema].[table].[col]</c>, or <c>[#t].[col]</c> for a temp table — and it owns
    /// the scan only when the scan has NO alias and its table matches the LAST-BUT-ONE part
    /// (case-insensitively). A scan with an alias always renders its own column through that alias,
    /// so an unaliased dotted reference elsewhere in the same predicate names a different object.</item>
    /// <item>A single bracket part is the bare form (#561) — read as a column only on an unaliased
    /// table variable, unless it is a parameter or variable (<c>[@p1]</c>), an optimizer expression
    /// (<c>[Expr1003]</c>), the name of a function call (followed by <c>(</c>) rather than a
    /// reference, or a name <see cref="ScanIdentity.BareOuterReferences"/> lists as another unaliased
    /// table variable's outer reference rather than this one's own column (#564). A string literal
    /// that looks bracketed (<c>'[Y]'</c>) is never read as a name at all — see
    /// <see cref="BracketedNameRegex"/>.</item>
    /// </list>
    /// </summary>
    private static bool IsColumnReference(string text, ScanIdentity? identity)
    {
        if (identity == null)
            return ColumnReferenceRegex.IsMatch(text);

        var scan = identity.Value;

        foreach (Match match in BracketedNameRegex.Matches(text))
        {
            if (!match.Groups["name"].Success || match.Groups["call"].Success)
                continue; // a string literal, or the name of a function

            var name = match.Groups["name"].Value;

            // "<prefix> as [alias].[col]" — the prefix is not a reference of its own; the real
            // reference is the [alias].[col] pair that follows, matched separately on its own turn
            // through this loop (#564).
            if (FollowedByAsBracket(text, match.Index + match.Length))
                continue;

            var parts = NamePartRegex.Matches(name);
            if (parts.Count >= 2)
            {
                var owner = ShowPlanParser.UnbracketName(parts[^2].Value);

                if (PrecededByAs(text, match.Index))
                {
                    // Aliased: [alias].[col]. Owned only through a matching alias.
                    if (!string.IsNullOrEmpty(scan.Alias) &&
                        string.Equals(owner, scan.Alias, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else
                {
                    // Unaliased dotted: [..].[table].[col]. An aliased scan's own column never
                    // renders this way, so this can only own the scan when the scan has none.
                    // The parser cleans a temp table's full tempdb name (#t___...___000000000003)
                    // down to #t in the scan's own name, so the owner here is cleaned the same way.
                    if (string.IsNullOrEmpty(scan.Alias) && !string.IsNullOrEmpty(scan.Table) &&
                        string.Equals(ShowPlanParser.CleanTempTableName(owner), scan.Table,
                            StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                continue;
            }

            // A single bracketed part.
            if (name.StartsWith("[@", StringComparison.Ordinal))
                continue; // a parameter or a variable: [@p1]

            if (ExpressionColumnRegex.IsMatch(name))
                continue; // an optimizer-generated expression, not an actual column: [Expr1003]

            if (scan.IsTableVariable && string.IsNullOrEmpty(scan.Alias) &&
                !scan.BareOuterReferences.Contains(ShowPlanParser.UnbracketName(name)))
                return true; // a bare name — this unaliased table variable's own column (#561)
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="text"/>[<paramref name="index"/>..] starts with the literal
    /// <c> as [</c> — the start of the <c>[alias].[col]</c> half of the aliased column-reference
    /// form, which follows the part that is not a reference of its own (#564).
    /// </summary>
    private static bool FollowedByAsBracket(string text, int index) =>
        index >= 0 && index + 5 <= text.Length &&
        text.AsSpan(index, 5).Equals(" as [", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="text"/>[..<paramref name="index"/>] ends with the literal
    /// <c> as </c> — <paramref name="index"/> is a match's own start, so this reads the four
    /// characters right before it (#564).
    /// </summary>
    private static bool PrecededByAs(string text, int index) =>
        index >= 4 && text.AsSpan(index - 4, 4).Equals(" as ", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="text"/> with every string literal and bracketed name overwritten, the same
    /// length, for finding the code around them.
    /// </summary>
    private static string MaskQuotedText(string text) =>
        QuotedTextRegex.Replace(text, m => new string('_', m.Length));

    /// <summary>
    /// Where the parenthesis at <paramref name="openParenIndex"/> closes, or -1 if the parentheses do
    /// not balance. Needed because the target type of a conversion can carry its own parentheses —
    /// numeric(18,0), varchar(50) — so the first ')' is not the end. Pass masked text, so that a
    /// parenthesis inside a literal is not counted.
    /// </summary>
    private static int ClosingParenthesis(string text, int openParenIndex)
    {
        var depth = 0;
        for (var i = openParenIndex; i < text.Length; i++)
        {
            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The comparisons in one predicate, for <see cref="DetectNonSargablePattern"/> to ask which
    /// side of its comparison each function call is on. The AND/OR operators are found once, and
    /// each side of a comparison is read once, however many calls it holds. Finding and reading
    /// them again for every call took time in proportion to the square of the predicate's length.
    /// </summary>
    private sealed class PredicateComparisons(string predicate, ScanIdentity? identity)
    {
        /// <summary>Where each AND/OR between two comparisons starts and ends, in order.</summary>
        private List<(int Start, int End)>? _logicalOperators;

        /// <summary>Each comparison read so far, by where it starts in the predicate.</summary>
        private readonly Dictionary<int, (string Text, Match Operator)> _comparisons = new();

        /// <summary>Whether a column is on one side of a comparison, by where the comparison
        /// starts and whether the side is the one before its operator.</summary>
        private readonly Dictionary<(int Start, bool BeforeOperator), bool> _sideHasColumn = new();

        /// <summary>
        /// Checks whether the function call at <paramref name="functionIndex"/> is on the column
        /// side of its comparison. Predicate ScalarStrings look like:
        /// [db].[schema].[table].[col]>dateadd(day,(0),[@var])
        /// If the function is only on the parameter/literal side, it's still SARGable.
        ///
        /// <para><b>Only the function's own comparison is read (#556).</b> A compound predicate is
        /// several comparisons joined by AND/OR, and the function belongs to exactly one of them.
        /// Splitting the whole predicate at its FIRST operator instead put every later comparison,
        /// column and all, on the function's side: in <c>[t].[A]=[@1] AND [t].[B]=CONVERT(tinyint,[@2],0)</c>
        /// the CONVERT looked like it shared a side with [t].[B], and so did the dateadd in the
        /// everyday range <c>[t].[d]&gt;=dateadd(day,(-7),getdate()) AND [t].[d]&lt;getdate()</c>.</para>
        ///
        /// <para>The scan identity is passed straight to <see cref="IsColumnReference"/> to cover
        /// the unaliased table-variable case, e.g. <c>abs([X])=(1)</c> (#561), and to tell that
        /// scan's own bare column apart from another unaliased table variable's outer reference in
        /// the same shape, e.g. <c>abs([A])</c> where A is an outer reference and only X is this
        /// scan's own column in <c>[X]=abs([A])</c> (#564).</para>
        /// </summary>
        public bool IsFunctionOnColumnSide(int functionIndex)
        {
            var (start, end) = ComparisonAround(functionIndex);
            if (!_comparisons.TryGetValue(start, out var comparison))
            {
                var text = predicate[start..end];
                comparison = (text, ComparisonOperatorRegex.Match(MaskQuotedText(text)));
                _comparisons.Add(start, comparison);
            }

            var compMatch = comparison.Operator;
            if (!compMatch.Success)
                return true; // No comparison found — can't determine side, assume worst case

            // The side of this comparison the function is on, and whether a column shares it
            var beforeOperator = functionIndex - start < compMatch.Index;
            if (!_sideHasColumn.TryGetValue((start, beforeOperator), out var hasColumn))
            {
                var side = beforeOperator
                    ? comparison.Text[..compMatch.Index]
                    : comparison.Text[(compMatch.Index + compMatch.Length)..];

                // Same column-vs-variable distinction ConvertImplicitWrapsColumn needs, so it
                // shares the one helper rather than keeping a second copy of the logic in sync.
                hasColumn = IsColumnReference(side, identity);
                _sideHasColumn.Add((start, beforeOperator), hasColumn);
            }

            return hasColumn;
        }

        /// <summary>
        /// The single comparison around <paramref name="position"/>: the text between the nearest
        /// AND/OR before it and the nearest after it, as where it starts and ends in the predicate.
        ///
        /// <para>Operators are split on at every depth, not just the top level: a parenthesized
        /// group like <c>[t].[A]=(1) AND ([t].[B]=f([@p]) OR [t].[C]=(3))</c> has to come apart into
        /// its three comparisons, or the group would be read as one. The leftover grouping
        /// parentheses cannot move a comparison operator or add a column, so they are harmless. No
        /// function in a ScalarString takes AND/OR inside its arguments; CASE does, and it is
        /// caught earlier.</para>
        /// </summary>
        private (int Start, int End) ComparisonAround(int position)
        {
            _logicalOperators ??= FindLogicalOperators(predicate);

            // The first operator that ends after position closes the comparison, and the one
            // before it opens it. The operators are in order and never overlap, so their ends
            // are in order too.
            var low = 0;
            var high = _logicalOperators.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (_logicalOperators[middle].End <= position)
                    low = middle + 1;
                else
                    high = middle;
            }

            var start = low > 0 ? _logicalOperators[low - 1].End : 0;
            var end = low < _logicalOperators.Count ? _logicalOperators[low].Start : predicate.Length;
            return (start, end);
        }

        private static List<(int Start, int End)> FindLogicalOperators(string predicate)
        {
            var operators = new List<(int Start, int End)>();
            foreach (Match match in LogicalOperatorRegex.Matches(predicate))
            {
                if (!match.Groups[1].Success)
                    continue; // a string literal or bracketed name, skipped whole

                operators.Add((match.Index, match.Index + match.Length));
            }

            return operators;
        }
    }

    /// <summary>
    /// Verifies the OR expansion chain walking up from a Concatenation node:
    /// Nested Loops → Merge Interval → TopN Sort → [Compute Scalar] → Concatenation
    /// </summary>
    private static bool IsOrExpansionChain(PlanNode concatenationNode)
    {
        // Walk up, skipping Compute Scalar
        var parent = concatenationNode.Parent;
        while (parent != null && parent.PhysicalOp == "Compute Scalar")
            parent = parent.Parent;

        // Expect TopN Sort (XML says "TopN Sort", parser normalizes to "Top N Sort")
        if (parent == null || parent.LogicalOp != "Top N Sort")
            return false;

        // Walk up to Merge Interval
        parent = parent.Parent;
        if (parent == null || parent.PhysicalOp != "Merge Interval")
            return false;

        // Walk up to Nested Loops
        parent = parent.Parent;
        if (parent == null || parent.PhysicalOp != "Nested Loops")
            return false;

        // If this Nested Loops is inside an Anti/Semi Join, this is a NOT IN/IN
        // subquery pattern (Merge Interval optimizing range lookups), not an OR expansion
        var nlParent = parent.Parent;
        if (nlParent != null && nlParent.LogicalOp != null &&
            nlParent.LogicalOp.Contains("Semi"))
            return false;

        return true;
    }

    /// <summary>
    /// True when a lookup branch under an OR expansion's Concatenation builds its seek value from
    /// another input. A join OR does: in ON u.Id = p.OwnerUserId OR u.Id = p.LastEditorUserId the
    /// branches produce [Posts].[OwnerUserId] and [Posts].[LastEditorUserId], once per outer row.
    /// The dynamic seek for an IN list of parameters (#558) has the same operator shape, but its
    /// branches produce only parameters and literals ([@p1], (62)), which no outer row changes.
    /// </summary>
    private static bool LookupReadsAnotherInput(PlanNode branch)
    {
        var values = branch.PhysicalOp == "Constant Scan"
            ? branch.ConstantScanValues
            : branch.DefinedValues;

        // Nothing to read, so nothing proves a parameter list: keep the warning.
        if (string.IsNullOrEmpty(values))
            return true;

        return ReadsAnotherInput(values);
    }

    /// <summary>
    /// True when a ScalarString names anything other than a parameter or a variable: a column
    /// ([db].[dbo].[T].[c], or @tv.[c] as [v].[c] on a table variable) or an expression column
    /// ([Expr1003]). Function names ([dbo].[fn](...)) and string literals are skipped. An
    /// expression column counts too: an OR join on o.X + 1 renders its branches as [Expr1002],
    /// computed on the outer input. The Constant Scan under a lookup branch is normally empty,
    /// so the branch has no expression of its own to name, and a name that cannot be proved to
    /// be a parameter keeps the warning, as the shape check alone did. Internal so the shapes
    /// can be tested as raw strings.
    /// </summary>
    internal static bool ReadsAnotherInput(string scalarString)
    {
        foreach (Match match in BracketedNameRegex.Matches(scalarString))
        {
            if (!match.Groups["name"].Success || match.Groups["call"].Success)
                continue; // a string literal, or the name of a function

            var name = match.Groups["name"].Value;
            if (name.StartsWith("[@", StringComparison.Ordinal) &&
                !name.Contains("].[", StringComparison.Ordinal))
                continue; // a parameter or a variable: [@p1]

            return true;
        }

        return false;
    }

    /// <summary>
    /// Finds Sort and Hash Match operators in the tree that consume memory.
    /// </summary>
    /// <summary>
    /// Returns true if the plan contains an adaptive join that executed as a Nested Loop.
    /// Indicates a memory grant was sized for the hash alternative but never needed.
    /// </summary>
    private static bool HasAdaptiveJoinChoseNestedLoop(PlanNode node)
    {
        if (node.IsAdaptive && node.ActualJoinType != null
            && node.ActualJoinType.Contains("Nested", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var child in node.Children)
            if (HasAdaptiveJoinChoseNestedLoop(child))
                return true;

        return false;
    }
}
