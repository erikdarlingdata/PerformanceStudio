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

    internal const string TriggerUnknown =
        "The plan holds statements of a trigger and does not show which ones they are. A run could do their work twice or fail.";

    /// <summary>What a script says about its text: the problem and the note, or null when there is neither.</summary>
    public string? Warnings => Problem == null || Note == null ? Problem ?? Note : $"{Problem} {Note}";

    /// <summary>What a viewer's script or run uses: the text it was given, else the plan's own statements.</summary>
    public static PlanQueryText For(string? queryText, ParsedPlan? plan) =>
        !string.IsNullOrEmpty(queryText) ? new PlanQueryText(queryText, null, null)
        : plan == null ? new PlanQueryText("", null, null)
        : Read(plan);

    private static PlanQueryText Read(ParsedPlan plan)
    {
        var batches = new List<(StringBuilder Text, List<QueryParameter> Values, HashSet<string> Unrecorded)>();
        string? problem = null, note = null;
        var places = TriggerStatements.Find(plan.BatchTexts.SelectMany(b => b).ToList());
        var unsure = new List<string>();
        var (place, leftOut) = (0, 0);
        PlanStatementText? before = null;
        var lastNumber = 0;

        foreach (var recorded in plan.BatchTexts)
        {
            var pieces = new List<PlanStatementText>();
            foreach (var piece in recorded)
            {
                var ranIn = places[place++];
                if (ranIn == TriggerStatements.Place.InAnother)
                    leftOut++;
                else if (piece.Text.Length > 0)
                    pieces.Add(piece);

                if (ranIn == TriggerStatements.Place.ReadsTriggerTable)
                    problem ??= TriggerUnknown;
                else if (ranIn == TriggerStatements.Place.Unsure)
                    unsure.Add(ReproScriptBuilder.Short(piece.Text.Trim()));
            }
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
                batches.Add((new StringBuilder(), new List<QueryParameter>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

            var (text, values, unrecorded) = batches[^1];
            for (var i = 0; i < pieces.Count; i++)
            {
                if (i > 0)
                    text.Append(Environment.NewLine);
                text.Append(WithOwnLiterals(pieces[i], values));
                unrecorded.UnionWith(ReadWithoutValue(pieces[i]));
            }

            if (pieces.Any(p => p.Text.Length >= PlanStatement.TruncationLengthThreshold))
                problem ??= Truncated;
            else if (pieces[^1].IsCondition || pieces.Any(p => p.IsCondition && !p.HoldsBranches))
                problem ??= BrokenBlock;

            if (MissesStatements(pieces[0], continues))
                note ??= StatementsBefore;

            // The number of an auto-parameterized statement can be that of another batch with the same plan.
            if (!pieces[0].HasServerMadeParameters)
                lastNumber = pieces[0].CompId;
            before = only ?? new PlanStatementText("", 0, pieces[^1].IsCondition, false, 0, false, [], 0, null);
        }

        foreach (var (_, values, unrecorded) in batches)
        {
            foreach (var value in values)
                value.StandsInForUnrecorded = unrecorded.Contains(value.Name);
        }

        var whole = string.Join($"{Environment.NewLine}GO{Environment.NewLine}", batches.Select(b => b.Text));
        if (!batches.TrueForAll(b => ParameterSubstitution.BlocksClose(b.Text.ToString()))
            || SqlBatchSplitter.Split(whole).Count != batches.Count)
            problem ??= BrokenBlock;

        note = string.Join(" ", new[] { note, LeftOut(leftOut), Unsure(unsure) }.Where(n => n != null));
        return new PlanQueryText(whole, problem, note.Length == 0 ? null : note, batches.ConvertAll<IReadOnlyList<QueryParameter>>(b => b.Values));
    }

    private static string? LeftOut(int count) => count == 0 ? null
        : $"{(count == 1 ? "1 statement is" : $"{count} statements are")} left out. Each belongs to a trigger that an INSERT, UPDATE, DELETE or MERGE fires, or to the procedure of an INSERT ... EXECUTE, and a run does it again. "
            + "A procedure that was called right after or before such a statement looks the same in the plan, so check that none is missing.";

    private static string? Unsure(List<string> statements)
    {
        const int shown = 3;
        var names = statements.Distinct().ToList();
        return names.Count == 0 ? null
            : "The plan does not show whether a trigger or an INSERT ... EXECUTE ran the following. If one did, the script does it twice: "
                + string.Join(" | ", names.Take(shown)) + (names.Count > shown ? $" | and {names.Count - shown} more" : "");
    }

    /// <summary>
    /// Whether a statement ran in the same client batch as the one before it. An actual plan has a batch
    /// for each statement that ran, and its StatementId goes up until the next client batch starts.
    /// A statement of a loop comes back with a number that is not higher, and starts a batch here too. So
    /// does one of another procedure, because its variables can have the same names. A plan with no StatementId has
    /// only the numbers.
    /// </summary>
    private static bool Continues(PlanStatementText? before, PlanStatementText statement, int lastNumber) =>
        before is { Text.Length: > 0 }
        && (statement.StatementId > before.StatementId
            || (statement.StatementId == 0 && before.StatementId == 0 && statement.CompId > before.CompId))
        && (before.Module == statement.Module || before.Module == null || statement.Module == null)
        && (statement.HasServerMadeParameters || statement.CompId > lastNumber);

    /// <summary>
    /// Whether the plan can miss a statement in front of this one. An actual plan leaves out every statement
    /// that has no plan, a plain IF among them. Every later statement of a client batch can miss one: with the next
    /// number it can also be from a procedure or an sp_executesql that the batch calls, which counts on its own.
    /// The first statement misses none when its number is the first. An IF around an sp_executesql call that comes
    /// first is not seen: the call's own statement has the first number, and nothing in the plan shows the IF. A batch
    /// that has parameters counts its first statement as 2. A module's first statement carries the module's header.
    /// </summary>
    /// <param name="continues">Whether the statement follows another one of its client batch.</param>
    internal static bool MissesStatements(PlanStatementText statement, bool continues = false)
    {
        if (continues || statement.StatementId > 1 || (statement.HasServerMadeParameters && statement.Ran))
            return true;

        var expected = statement.ParameterizationType == 1 ? 2 : 1;
        return statement.CompId > expected && !ExternalVariables.OpensWithModuleHeader(statement.Text);
    }

    /// <summary>
    /// The variables that a statement reads and that its plan has no value for, as with OPTION (RECOMPILE).
    /// Only for one that ran: another plan holds every statement, so the text sets the variable itself.
    /// </summary>
    private static IEnumerable<string> ReadWithoutValue(PlanStatementText statement)
    {
        if (!statement.Ran)
            return [];

        var recorded = statement.Parameters
            .Where(p => !string.IsNullOrEmpty(p.RuntimeValue) || !string.IsNullOrEmpty(p.CompiledValue))
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ParameterSubstitution.FindVariableNames(statement.Text).TrueForAll(recorded.Contains)
            ? []
            : ParameterSubstitution.FindVariableNames(ExternalVariables.BlankAssignmentTargets(statement.Text))
                .Where(name => !recorded.Contains(name));
    }

    /// <summary>
    /// The statement's text, with its values added to its batch's. An auto-parameterized statement gets them
    /// as literals: its names are not the user's, and the next statement uses the same ones for other values.
    /// </summary>
    private static string WithOwnLiterals(PlanStatementText statement, List<QueryParameter> values)
    {
        var text = statement.Text;
        var parameters = statement.Parameters;
        if (statement.HasServerMadeParameters)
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
