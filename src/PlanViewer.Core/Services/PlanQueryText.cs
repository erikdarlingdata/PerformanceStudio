/*
 * Copyright (c) 2026 Erik Darling, Darling Data LLC
 *
 * This file is part of the SQL Server Performance Monitor.
 *
 * Licensed under the MIT License. See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>The query text of a plan that came with no text of its own, rebuilt from its statements (#1043).</summary>
/// <param name="Text">The statements as the plan records them, with GO between the client's batches.</param>
/// <param name="Problem">Why the text is not whole, so that it must not be run. Null when nothing shows that.</param>
/// <param name="Note">What may be missing before the first statement. Null when nothing is.</param>
/// <param name="Values">The parameters of each GO batch of the text, from that batch's own statements. Null for a
/// text that did not come from the plan's statements.</param>
public sealed record PlanQueryText(string Text, string? Problem, string? Note,
    IReadOnlyList<IReadOnlyList<QueryParameter>>? Values = null)
{
    internal const string Truncated =
        "SQL Server cut off the text of a statement in this plan, so the query text is not complete.";

    internal const string BrokenBlock =
        "The plan does not hold the whole text of an IF, WHILE or BEGIN block, so the query text is not complete.";

    internal const string StatementsBefore =
        "The plan may not hold every statement that came before this query. An IF, WHILE or SET that is not in the plan can change what the query does.";

    /// <summary>What a viewer's script or run uses: the text it was given, else the plan's own statements.</summary>
    public static PlanQueryText For(string? queryText, ParsedPlan? plan) =>
        !string.IsNullOrEmpty(queryText) ? new PlanQueryText(queryText, null, null)
        : plan == null ? new PlanQueryText("", null, null)
        : Read(plan);

    private static PlanQueryText Read(ParsedPlan plan)
    {
        var batches = new List<(StringBuilder Text, List<QueryParameter> Values)>();
        string? problem = null, note = null;
        PlanStatementText? before = null;
        var lastNumber = 0;

        foreach (var recorded in plan.BatchTexts)
        {
            var pieces = recorded.Where(p => p.Text.Length > 0).ToList();
            if (pieces.Count == 0)
                continue;

            /* A condition that stands alone is never cut from what is behind it: the statement would then
               run in a batch of its own, with no condition. */
            var afterCondition = before is { IsCondition: true };
            var only = pieces.Count == 1 ? pieces[0] : null;
            var continues = only != null && Continues(before, only, lastNumber);
            if (!continues)
                lastNumber = 0;

            if (batches.Count > 0 && (afterCondition || continues))
                EndStatement(batches[^1].Text, terminate: !afterCondition);
            else
                batches.Add((new StringBuilder(), new List<QueryParameter>()));

            var (text, values) = batches[^1];
            for (var i = 0; i < pieces.Count; i++)
            {
                if (i > 0)
                    text.Append(Environment.NewLine);
                text.Append(WithOwnLiterals(pieces[i], values));
            }

            if (pieces.Any(p => p.Text.Length >= PlanStatement.TruncationLengthThreshold))
                problem ??= Truncated;
            else if (pieces[^1].IsCondition || pieces.Any(p => p.IsCondition && !p.HoldsBranches))
                problem ??= BrokenBlock;

            if (MissesStatements(pieces[0], lastNumber))
                note ??= StatementsBefore;

            // The number of an auto-parameterized statement can be that of another batch with the same plan.
            if (pieces[0].ParameterizationType != AutoParameterized)
                lastNumber = pieces[0].CompId;
            before = only ?? new PlanStatementText("", 0, pieces[^1].IsCondition, false, 0, false, []);
        }

        var whole = string.Join($"{Environment.NewLine}GO{Environment.NewLine}", batches.Select(b => b.Text));
        if (!batches.TrueForAll(b => ParameterSubstitution.BlocksClose(b.Text.ToString()))
            || SqlBatchSplitter.Split(whole).Count != batches.Count)
            problem ??= BrokenBlock;

        return new PlanQueryText(whole, problem, note, batches.ConvertAll<IReadOnlyList<QueryParameter>>(b => b.Values));
    }

    /* StatementParameterizationType of a statement whose literals became @1, @2 and so on. */
    private const int AutoParameterized = 2;

    /// <summary>
    /// Whether a statement ran in the same client batch as the one before it. An actual plan has a batch
    /// for each statement that ran, and the statement's number goes up until the next client batch starts.
    /// A statement of a loop comes back with a number that is not higher, and starts a batch here too.
    /// </summary>
    private static bool Continues(PlanStatementText? before, PlanStatementText statement, int lastNumber) =>
        before is { Text.Length: > 0 }
        && (statement.ParameterizationType == AutoParameterized || statement.CompId > lastNumber);

    /// <summary>
    /// Whether the plan can miss a statement in front of this one. An actual plan leaves out every statement
    /// that has no plan, a plain IF among them, and only a gap in the numbers shows it. A batch that has
    /// parameters counts its first statement as 2. A module's first statement carries the module's header.
    /// </summary>
    /// <param name="lastNumber">The number of the statement before it in its client batch, or 0 for none.</param>
    internal static bool MissesStatements(PlanStatementText statement, int lastNumber)
    {
        if (statement.ParameterizationType == AutoParameterized && statement.Ran)
            return true;

        var expected = lastNumber > 0 ? lastNumber + 1 : statement.ParameterizationType == 1 ? 2 : 1;
        return statement.CompId > expected && !ExternalVariables.OpensWithModuleHeader(statement.Text);
    }

    /// <summary>
    /// The statement's text, with its values added to its batch's. An auto-parameterized statement gets them
    /// as literals: its names are not the user's, and the next statement uses the same ones for other values.
    /// </summary>
    private static string WithOwnLiterals(PlanStatementText statement, List<QueryParameter> values)
    {
        var text = statement.Text;
        var parameters = statement.Parameters;
        if (statement.ParameterizationType == AutoParameterized)
        {
            var body = ParameterSubstitution.WithoutBlockWords(text);
            text = text[..^body.Length] + ParameterSubstitution.Apply(body, parameters).Text;
            var left = ParameterSubstitution.FindVariableNames(text);
            parameters = parameters.Where(p => left.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        values.AddRange(parameters.Select(ReproScriptBuilder.FromPlan));
        return text;
    }

    private static void EndStatement(StringBuilder text, bool terminate)
    {
        var written = text.ToString().TrimEnd();
        if (terminate && !written.EndsWith(';'))
        {
            // A comment on the last line would take the semicolon with it.
            if (written[(written.LastIndexOfAny(['\r', '\n']) + 1)..].Contains("--", StringComparison.Ordinal))
                text.Append(Environment.NewLine);
            text.Append(';');
        }
        text.Append(Environment.NewLine);
    }
}
