/*
 * Copyright (c) 2026 Erik Darling, Darling Data LLC
 *
 * This file is part of the SQL Server Performance Monitor.
 *
 * Licensed under the MIT License. See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// Builds paste-ready T-SQL reproduction scripts from query text and plan XML.
/// Extracts parameters from plan XML ParameterList (same approach as sp_QueryReproBuilder).
/// </summary>
public static class ReproScriptBuilder
{
    /// <summary>
    /// Valid T-SQL isolation level names (uppercase) that may appear in a SET TRANSACTION
    /// ISOLATION LEVEL statement. Used to gate interpolation so arbitrary upstream strings
    /// can't land in the generated script.
    /// </summary>
    private static readonly HashSet<string> IsolationLevels = new(StringComparer.Ordinal)
    {
        "READ UNCOMMITTED",
        "READ COMMITTED",
        "REPEATABLE READ",
        "SNAPSHOT",
        "SERIALIZABLE",
    };

    /// <summary>
    /// Builds a complete reproduction script from available query data. The header's Generated: line
    /// reads <paramref name="clock"/>, the system clock when null. <paramref name="batchValues"/> are each
    /// batch's own values, for a text built from the plan. Without them a text of one batch gets the plan's values,
    /// and a text of several gets a ? for each name that a batch reads and does not declare.
    /// </summary>
    public static string BuildReproScript(
        string queryText,
        string? databaseName,
        string? planXml,
        string? isolationLevel,
        string source = "Query",
        bool isAzureSqlDb = false,
        TimeProvider? clock = null,
        string? databaseNote = null,
        string? textNote = null,
        IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues = null)
    {
        var sb = new StringBuilder();
        var warnings = new List<string>();

        /* What is wrong with the query text (#1043). */
        if (!string.IsNullOrEmpty(textNote))
            warnings.Add(textNote);

        /* Why there is no USE line (#810), or that its database is a guess (#1044). */
        if (!string.IsNullOrEmpty(databaseNote))
            warnings.Add(databaseNote);

        /* Extract parameters from plan XML if available */
        var parameters = new List<QueryParameter>();
        if (batchValues != null)
        {
            parameters = batchValues.SelectMany(values => values).ToList();
        }
        else if (!string.IsNullOrEmpty(planXml))
        {
            parameters = ExtractParametersFromPlan(planXml);
        }
        else
        {
            warnings.Add("Plan XML not available: parameters could not be extracted");
        }

        var cleanedQuery = CleanQuery(queryText, keepLines: false);
        var batches = SqlBatchSplitter.Split(cleanedQuery);
        var ownValues = batchValues?.Count == batches.Count ? batchValues : null;
        var selections = batches
            .Select((batch, i) => SelectParameters(batch.Text, ownValues?[i] ?? parameters))
            .ToList();
        var shared = SharedNames(selections, HasOwnValues(batches.Count, batchValues));
        if (shared.Count > 0)
        {
            warnings.Add(SharedProblem(shared));
            selections = selections.Select(s => WithoutValues(s, shared)).ToList();
        }
        List<string> Names(Func<ParameterSelection, IEnumerable<string>> of) =>
            selections.SelectMany(of).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var externalNames = Names(s => s.ExternalNames);
        var conflictingNames = Names(s => s.ConflictingNames);
        var differingValueNames = Names(s => s.DifferingValueNames);

        /* A local variable has no parameter in the plan, but the list in front of a Query Store
           statement holds its type, so it is declared like a parameter with no value (#941). Only
           here: the script a capture run sends declares nothing it cannot give a value. */
        var inPlan = new HashSet<string>(parameters.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var prefixed = PrefixDeclarations(queryText).Where(p => !inPlan.Contains(p.Name)).ToList();
        foreach (var selection in selections)
        {
            selection.Declared.AddRange(
                prefixed.Where(p => selection.ExternalNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase)));
        }
        var safeParameters = selections.SelectMany(s => s.Declared).ToList();

        /* Check for temp tables and table variables in query text */
        var tempTableWarnings = DetectTempTablesAndTableVariables(queryText);
        warnings.AddRange(tempTableWarnings);

        /* Check for parameters with missing values */
        var missingValueParams = safeParameters.Where(p => string.IsNullOrEmpty(p.BoundValue)).ToList();
        if (missingValueParams.Count > 0)
        {
            warnings.Add($"Parameters with missing values (set to ?): {string.Join(", ", missingValueParams.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase))}. Fill in values before executing.");
        }

        /* Values that aren't a single self-contained literal also become ?, so say why
           rather than leaving an unexplained placeholder. */
        var unsafeValueParams = safeParameters
            .Where(p => !string.IsNullOrEmpty(p.BoundValue) && !IsSafeLiteral(p.BoundValue))
            .ToList();
        if (unsafeValueParams.Count > 0)
        {
            warnings.Add($"Parameters whose value was not a simple literal (set to ?): {string.Join(", ", unsafeValueParams.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase))}. Fill in values before executing.");
        }

        /* Parameters dropped entirely because the plan's name or data type wasn't a
           plain T-SQL token — the script would be incomplete, so don't stay silent. */
        var droppedCount = parameters.Where(p => !IsValid(p))
            .Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (droppedCount > 0)
        {
            warnings.Add($"{droppedCount} {(droppedCount == 1 ? "parameter" : "parameters")} omitted: the plan's parameter name or data type was not a valid T-SQL identifier. Declare {(droppedCount == 1 ? "it" : "them")} manually before executing.");
        }

        if (conflictingNames.Count > 0)
        {
            warnings.Add($"Parameters with a different data type in different statements (left out): {string.Join(", ", conflictingNames)}. Declare them manually if the query uses them.");
        }

        if (differingValueNames.Count > 0)
        {
            warnings.Add($"Parameters with a different value in different statements (set to the first usable one): {string.Join(", ", differingValueNames)}. Check the values before executing.");
        }

        var unrecordedNames = Names(s => s.UnrecordedNames);
        if (unrecordedNames.Count > 0)
            warnings.Add(NoRecordedValue(unrecordedNames));

        /* Check for local variables: query has parameter prefix but plan has no/few parameters */
        var trimmedQuery = queryText.Trim();
        if (trimmedQuery.StartsWith("(@", StringComparison.Ordinal) && parameters.Count == 0 && !string.IsNullOrEmpty(planXml))
        {
            warnings.Add("Query has parameter declarations but no parameters found in plan. This typically indicates local variables without sniffed values.");
        }

        /* Check for @variables in query text that aren't in the extracted parameters */
        var extractedNames = new HashSet<string>(parameters.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        extractedNames.UnionWith(safeParameters.Select(p => p.Name));
        var unresolvedVars = externalNames.Where(n => !extractedNames.Contains(n)).ToList();
        if (unresolvedVars.Count > 0)
        {
            warnings.Add($"Variables in query without values: {string.Join(", ", unresolvedVars)}. These may be local variables: fill in values before executing.");
        }

        /* The first statement of a cached module plan carries the module's header, and SQL Server runs that as the
           definition it is. Its parameters are not in the script, so they are named here. */
        var opensWithHeader = ExternalVariables.OpensWithModuleHeader(cleanedQuery);
        if (opensWithHeader)
        {
            var headerNames = ExternalVariables.HeaderDeclaredNames(cleanedQuery);
            var declare = headerNames.Count > 0 ? $" and declare {string.Join(", ", headerNames)} with values" : "";
            warnings.Add($"The query text starts with a procedure, function or trigger header. This script creates or changes that object and does not run the statement. To run the statement, remove the header{declare}.");
        }

        /* Header comment. Every value in it goes through CommentSafe: the database name
           comes off plan XML, and a crafted one must not be able to end the comment early. */
        sb.AppendLine("/*");
        sb.AppendLine("Reproduction script generated by Performance Studio");
        sb.AppendLine($"Source: {CommentSafe(source)}");
        if (!string.IsNullOrEmpty(databaseName))
        {
            sb.AppendLine($"Database: [{CommentSafe(databaseName)}]");
        }
        sb.AppendLine($"Generated: {(clock ?? TimeProvider.System).GetLocalNow().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");

        if (warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Warnings:");
            foreach (var warning in warnings)
            {
                sb.AppendLine($" - {CommentSafe(warning)}");
            }
        }

        sb.AppendLine("*/");
        sb.AppendLine();

        /* The session settings are a batch of their own: CREATE PROCEDURE, VIEW and the like
           must be the first statement in theirs. */
        sb.Append(BuildSessionSettings(databaseName, planXml, isolationLevel, isAzureSqlDb));
        sb.AppendLine("GO");
        sb.AppendLine();

        if (safeParameters.Count > 0)
        {
            /* GO cannot be inside the wrapper's string, so each batch gets its own, with the
               parameters it uses. */
            for (var i = 0; i < batches.Count; i++)
            {
                if (i > 0)
                    sb.AppendLine(GoAfter(batches[i - 1])).AppendLine();

                sb.AppendLine(selections[i].Declared.Count > 0
                    ? BuildWrapper(selections[i].Query, selections[i].Declared)
                    : selections[i].Query);
            }

            if (batches.Count > 0 && batches[^1].Repeat > 1)
                sb.AppendLine(GoAfter(batches[^1]));
        }
        else
        {
            if (string.IsNullOrEmpty(planXml) && batchValues == null)
            {
                sb.AppendLine("/* Parameters unknown — plan XML not available */");
            }
            else if (parameters.Count == 0 && batchValues != null && !string.IsNullOrEmpty(planXml)
                && ExtractParametersFromPlan(planXml).Exists(p => ShowPlanParser.HasServerMadeName(p.Name)))
            {
                sb.AppendLine("/* No parameters declared: the plan's values are in the query text as literals */");
            }
            else if (parameters.Count == 0)
            {
                sb.AppendLine("/* No parameter values found in the plan */");
            }
            else if (droppedCount > 0 || conflictingNames.Count > 0 || opensWithHeader)
            {
                sb.AppendLine("/* No parameters declared: see the warnings above */");
            }
            else
            {
                sb.AppendLine("/* No parameters declared: the query text needs none of the plan's parameters */");
            }

            sb.AppendLine(cleanedQuery);
            if (!cleanedQuery.EndsWith(';'))
            {
                sb.AppendLine(";");
            }
        }

        return sb.ToString();
    }

    private static string GoAfter(SqlBatch batch) =>
        batch.Repeat == 1 ? "GO" : $"GO {batch.Repeat.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// What a capture run sends for a batch: the session settings, to go as a batch of their
    /// own on the same connection, and the query, wrapped in <c>sp_executesql</c> only when it
    /// needs a parameter from the plan and as typed otherwise (#829). The query keeps the line
    /// breaks of what is taken out of it, so the server's line numbers match the text. It must not be
    /// sent when <see cref="WhyNotToRun"/> gives a reason.
    /// </summary>
    internal static ExecutionScripts BuildExecutionScripts(
        string queryText,
        string? databaseName,
        string? planXml,
        string? isolationLevel,
        bool isAzureSqlDb,
        IReadOnlyList<QueryParameter>? values = null)
    {
        var parameters = values
            ?? (string.IsNullOrEmpty(planXml) ? new List<QueryParameter>() : ExtractParametersFromPlan(planXml));
        var selection = SelectParameters(queryText, parameters, keepLines: true);

        return new ExecutionScripts(
            BuildSessionSettings(databaseName, planXml, isolationLevel, isAzureSqlDb),
            selection.Declared.Count > 0
                ? BuildWrapper(selection.Query, selection.Declared)
                : selection.Query,
            selection);
    }

    /// <summary>What <see cref="BuildExecutionScripts"/> gives a capture run.</summary>
    internal sealed record ExecutionScripts(string SessionSettings, string Query, ParameterSelection Parameters);

    /// <summary>Why a run of batches with these parameters would be wrong or could not compile, or null.</summary>
    /// <param name="ownValues">Whether each batch has only its own values, so that no value can be another batch's.</param>
    internal static string? WhyNotToRun(IReadOnlyList<ParameterSelection> selections, bool ownValues)
    {
        var shared = SharedNames(selections, ownValues);
        if (shared.Count > 0)
            return SharedProblem(shared);

        /* Compiled values of a user's own parameter differ after a recompile, or because the batch called
           sp_executesql more than once. Neither is a run's value, so RunNote names them and the run goes on. */
        var differing = selections
            .SelectMany(s => s.DifferingValueNames.Where(n => ShowPlanParser.HasServerMadeName(n)
                || s.Declared.Exists(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.RuntimeValue))))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (differing.Count > 0)
        {
            return $"The statements in this plan have different values for {Listed(differing)}. One batch gives each name one value, so it would run a statement with the wrong one. "
                + Instead(differing, "set the values there");
        }

        var types = selections.SelectMany(s => s.ConflictingNames).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (types.Count > 0)
        {
            return $"The statements in this plan have different data types for {Listed(types)}, and one batch can declare each name only once. "
                + Instead(types, "declare them there");
        }

        var missing = selections.SelectMany(s => s.Declared)
            .Where(p => string.IsNullOrEmpty(p.BoundValue) || !IsSafeLiteral(p.BoundValue))
            .Select(p => p.Name)
            .Concat(selections.SelectMany(s => s.ExternalNames
                .Where(n => !s.Declared.Exists(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return missing.Count == 0 ? null
            : $"The plan has no value that can be used for {Listed(missing)}. Copy the repro script and set the values there.";

        static string Instead(List<string> names, string change) =>
            names.Exists(ShowPlanParser.HasServerMadeName)
                ? "SQL Server made these names from the values in the query, so run each statement on its own."
                : $"Copy the repro script and {change}.";
    }

    /// <summary>Whether no batch can get another batch's value: there is one batch, or each has its own values.</summary>
    internal static bool HasOwnValues(int batchCount, IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues) =>
        batchCount < 2 || batchValues?.Count == batchCount;

    /// <summary>
    /// The names whose value can be another batch's. The whole plan's values cannot be told apart by batch, and a
    /// batch that did not compile, because it reads a variable of the batch before, must not get that variable's value.
    /// </summary>
    private static List<string> SharedNames(IReadOnlyList<ParameterSelection> selections, bool ownValues) =>
        ownValues ? []
            : selections.SelectMany(s => s.Declared).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string SharedProblem(List<string> names) =>
        $"A batch reads a name that it does not declare: {Listed(names)}. The plan does not show which batch its value belongs to. "
        + "Declare the name in that batch, or run each batch on its own.";

    /// <summary>The selection with a type and no value for each of the names, so the script has a ? there.</summary>
    private static ParameterSelection WithoutValues(ParameterSelection selection, List<string> names)
    {
        bool Keeps(string name) => !names.Contains(name, StringComparer.OrdinalIgnoreCase);
        return selection with
        {
            Declared = selection.Declared
                .Select(p => Keeps(p.Name) ? p : new QueryParameter { Name = p.Name, DataType = p.DataType }).ToList(),
            DifferingValueNames = selection.DifferingValueNames.Where(Keeps).ToList(),
            UnrecordedNames = selection.UnrecordedNames.Where(Keeps).ToList(),
        };
    }

    private static string Listed(List<string> names) =>
        string.Join(", ", names.Take(10)) + (names.Count > 10 ? $" and {names.Count - 10} more" : "");

    /// <summary>What a user should know about the values before the batches run, or null.</summary>
    internal static string? RunNote(IReadOnlyList<ParameterSelection> selections)
    {
        var lines = new List<string>();
        foreach (var selection in selections)
        {
            foreach (var parameter in selection.Declared)
            {
                if (selection.UnrecordedNames.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase))
                    lines.Add($"{NoRecordedValue([parameter.Name])} It runs with {Short(parameter.BoundValue!)}.");
                if (selection.DifferingValueNames.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase))
                    lines.Add($"{parameter.Name} runs with {Short(parameter.BoundValue!)}. Another statement in the plan was compiled with a different value.");
            }
        }
        if (ValuesThatDifferFromCompiled(selections.SelectMany(s => s.Declared)) is { } compiled)
            lines.Add(compiled);
        return lines.Count == 0 ? null : string.Join("\n", lines.Distinct());
    }

    private static string NoRecordedValue(List<string> names) =>
        $"The plan has no value for {string.Join(", ", names)} in a statement that reads {(names.Count == 1 ? "it" : "them")}. The value comes from another statement and can be wrong.";

    internal static string Short(string value)
    {
        var line = CommentSafe(value);
        return line.Length <= 60 ? line : line[..60] + "...";
    }

    /// <summary>Which value each parameter runs with when it was compiled with another one, or null when none was.</summary>
    private static string? ValuesThatDifferFromCompiled(IEnumerable<QueryParameter> declared)
    {
        const int shown = 5;
        var lines = declared
            .Where(p => !string.IsNullOrEmpty(p.CompiledValue) && p.CompiledValue != p.BoundValue && IsSafeLiteral(p.BoundValue!))
            .Select(p => $"{p.Name} runs with {Short(p.BoundValue!)}, the value of the recorded run. The plan was compiled with {Short(p.CompiledValue!)}.")
            .Distinct()
            .ToList();
        if (lines.Count > shown)
            lines = [.. lines.Take(shown), $"{lines.Count - shown} more parameters also run with the value of the recorded run."];
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>Which of the plan's parameters the wrapper declares for a query text.</summary>
    /// <param name="ConflictingNames">Left out, because the statements give them different types.</param>
    /// <param name="DifferingValueNames">Declared, but the statements have different values for them.</param>
    /// <param name="UnrecordedNames">Declared with another statement's value, because one that reads them has none.</param>
    internal sealed record ParameterSelection(
        string Query,
        List<string> ExternalNames,
        List<QueryParameter> Declared,
        List<string> ConflictingNames,
        List<string> DifferingValueNames,
        List<string> UnrecordedNames);

    /// <summary>The text without the declaration list in front of it and without a PLAN PER VALUE hint.</summary>
    private static string CleanQuery(string queryText, bool keepLines)
    {
        var text = queryText.Trim();
        var body = StripParameterPrefix(text);
        if (keepLines)
            body = string.Concat(text[..^body.Length].Where(c => c is '\r' or '\n')) + body;
        return PlanPerValueHint.Remove(body, keepLines);
    }

    private static bool IsValid(QueryParameter parameter) =>
        IsValidParameterName(parameter.Name) && IsValidDataType(parameter.DataType);

    /// <summary>For one batch: a name that it declares is not declared in the next.</summary>
    private static ParameterSelection SelectParameters(
        string queryText, IReadOnlyList<QueryParameter> parameters, bool keepLines = false)
    {
        /* Plan XML is untrusted input: names, types, and compiled values come straight
           off ParameterList attributes. Drop parameters whose name or type isn't a
           plausible T-SQL token before anything is interpolated — the name lands in
           the warning comment and the sp_executesql assignment list. */
        var validParameters = parameters
            .Where(IsValid)
            .ToList();

        /* A parameter is declared by the wrapper only when the text uses its name and does not
           declare it (#829). The plan also lists a batch's own local variables, and the @0 and
           @1 that simple parameterization made up for literal text. */
        var cleanedQuery = CleanQuery(queryText, keepLines);
        var externalNames = ExternalVariables.Find(cleanedQuery);
        var wanted = new HashSet<string>(externalNames, StringComparer.OrdinalIgnoreCase);

        /* A batch's plan lists each statement's parameters: a parameter once for every
           statement that uses it, and each auto-parameterized statement's own @0 or @1,
           typed by that statement's literal. Declare each name once; a second declaration
           fails the script. A name that the statements give different types can't be
           declared once, so it is left out. */
        var parameterGroups = validParameters
            .Where(p => wanted.Contains(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var conflictingNames = parameterGroups
            .Where(g => g.Select(p => p.DataType).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(g => g.Key)
            .ToList();
        var declarableGroups = parameterGroups
            .Where(g => !conflictingNames.Contains(g.Key, StringComparer.OrdinalIgnoreCase))
            .ToList();

        /* Statements recompiled at different times can carry different compiled values for
           the same parameter, and some carry none. A statement that did not run has no runtime
           value, so one that ran goes first. Use the first value that can go into the script as
           it is, and say so when the statements disagree. */
        var candidateGroups = declarableGroups
            .Select(g => g.Any(p => !string.IsNullOrEmpty(p.RuntimeValue))
                ? g.Where(p => !string.IsNullOrEmpty(p.RuntimeValue)).ToList()
                : g.ToList())
            .ToList();
        var safeParameters = candidateGroups
            .Select(g => g.Find(p => !string.IsNullOrEmpty(p.BoundValue) && IsSafeLiteral(p.BoundValue)) ?? g[0])
            .ToList();
        var differingValueNames = candidateGroups
            .Where(g => g.Select(p => p.BoundValue).Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(g => g[0].Name)
            .ToList();

        return new ParameterSelection(
            cleanedQuery, externalNames, safeParameters, conflictingNames, differingValueNames,
            safeParameters.Where(p => p.StandsInForUnrecorded && !string.IsNullOrEmpty(p.BoundValue)).Select(p => p.Name).ToList());
    }

    /// <summary>
    /// The names and types of the list in front of a statement, such as
    /// "(@a int,@b decimal(10,2))SELECT ...". The text comes off a server, so a name or type is taken
    /// only when it passes the same checks as one from plan XML. A list that never closes gives nothing.
    /// </summary>
    private static List<QueryParameter> PrefixDeclarations(string queryText)
    {
        var result = new List<QueryParameter>();
        var text = queryText.Trim();
        if (!text.StartsWith("(@", StringComparison.Ordinal))
            return result;

        /* The tokenizer keeps the commas and parentheses inside a bracketed or quoted name, a string
           or a comment from being read as the list's own. */
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true)
            .GetTokenStream(new StringReader(text), out _);
        var depth = 0;
        string? name = null;
        var typeStart = -1;
        var typeEnd = -1;
        foreach (var token in tokens)
        {
            if (token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile)
                continue;

            if (token.TokenType == TSqlTokenType.LeftParenthesis && depth++ == 0)
                continue;

            var closes = token.TokenType == TSqlTokenType.RightParenthesis && --depth == 0;
            if (closes || (depth == 1 && token.TokenType == TSqlTokenType.Comma))
            {
                if (name != null && typeStart >= 0)
                {
                    var type = text[typeStart..typeEnd];
                    if (IsValidParameterName(name) && IsValidDataType(type)
                        && !result.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        result.Add(new QueryParameter { Name = name, DataType = type });
                }

                if (closes)
                    return result;
                name = null;
                typeStart = -1;
            }
            else if (name == null)
            {
                name = token.Text;
            }
            else
            {
                if (typeStart < 0)
                    typeStart = token.Offset;
                typeEnd = token.Offset + token.Text.Length;
            }
        }

        return new List<QueryParameter>();
    }

    /// <summary>USE, the plan's SET options, the isolation level and NOCOUNT, one per line.</summary>
    private static string BuildSessionSettings(
        string? databaseName, string? planXml, string? isolationLevel, bool isAzureSqlDb)
    {
        var sb = new StringBuilder();

        /* USE database (skip for Azure SQL DB — USE is invalid there).
           Double any ']' in the identifier so names like 'cool]stuff' still parse. Line breaks
           in the name stay: a client that splits batches correctly never splits inside brackets. */
        if (!string.IsNullOrEmpty(databaseName) && !isAzureSqlDb)
        {
            sb.AppendLine($"USE [{databaseName.Replace("]", "]]")}];");
            sb.AppendLine();
        }

        /* SET options from plan XML (match the query's original execution context) */
        if (!string.IsNullOrEmpty(planXml))
        {
            foreach (var setOption in ExtractSetOptionsFromPlan(planXml))
            {
                sb.AppendLine(setOption);
            }
        }

        if (!string.IsNullOrEmpty(isolationLevel))
        {
            var upper = isolationLevel.ToUpperInvariant();
            if (IsolationLevels.Contains(upper))
                sb.AppendLine($"SET TRANSACTION ISOLATION LEVEL {upper};");
        }
        sb.AppendLine("SET NOCOUNT ON;");

        return sb.ToString();
    }

    /// <summary>
    /// The <c>sp_executesql</c> call for a query and its parameters. Values that aren't a single
    /// self-contained literal are emitted as ? so a crafted plan can't splice statements into the
    /// generated batch. A comment names the compiled value where the recorded execution had another one.
    /// </summary>
    private static string BuildWrapper(string query, List<QueryParameter> parameters)
    {
        /* Build parameter declaration and value assignment */
        var paramDecl = string.Join(", ", parameters.Select(p => $"{p.Name} {p.DataType}"));
        var paramValues = parameters.Select((p, i) =>
        {
            /* Use ? for missing or unsafe values so query can't accidentally run
               with wrong data */
            var value = string.IsNullOrEmpty(p.BoundValue) || !IsSafeLiteral(p.BoundValue)
                ? "?"
                : ParameterSubstitution.KeepBackslashBreaks(ParameterSubstitution.LanguageSafe(p.BoundValue, p.DataType));
            var compiled = string.IsNullOrEmpty(p.CompiledValue) || p.CompiledValue == p.BoundValue
                ? ""
                : $" /* compiled value: {CommentSafe(ParameterSubstitution.LanguageSafe(p.CompiledValue, p.DataType))} */";
            return $"    {p.Name} = {value}{(i < parameters.Count - 1 ? "," : ";")}{compiled}";
        });

        var sb = new StringBuilder();
        sb.AppendLine("EXECUTE sys.sp_executesql");
        sb.AppendLine($"    N'{EscapeSqlString(query)}',");
        sb.AppendLine($"    N'{EscapeSqlString(paramDecl)}',");
        sb.Append(string.Join(Environment.NewLine, paramValues));
        return sb.ToString();
    }

    /// <summary>
    /// Detects temp tables (#table) and table variables (@table) in query text.
    /// Returns warning messages for any detected objects.
    /// </summary>
    private static List<string> DetectTempTablesAndTableVariables(string queryText)
    {
        var warnings = new List<string>();

        /* Detect temp tables that ALREADY EXIST (not SELECT INTO which creates them):
           FROM #, JOIN #, INSERT #, UPDATE #, DELETE #, MERGE #
           Note: INTO # is excluded because SELECT INTO creates the temp table */
        var tempTablePatterns = new[]
        {
            @"\bFROM\s+#",
            @"\bJOIN\s+#",
            @"\bINSERT\s+(INTO\s+)?#",   /* INSERT # or INSERT INTO # */
            @"\bUPDATE\s+#",
            @"\bDELETE\s+(FROM\s+)?#",   /* DELETE # or DELETE FROM # */
            @"\bMERGE\s+(INTO\s+)?#"     /* MERGE # or MERGE INTO # */
        };

        foreach (var pattern in tempTablePatterns)
        {
            if (Regex.IsMatch(queryText, pattern, RegexOptions.IgnoreCase))
            {
                warnings.Add("Query references temp table(s): reproduction may require creating the temp table first");
                break;
            }
        }

        /* Detect table variables: FROM @, JOIN @, INSERT @, UPDATE @, DELETE @, MERGE @
           But exclude regular @parameters by checking for table-like usage patterns
           Note: INTO @ is excluded because SELECT INTO @tablevar creates it */
        var tableVarPatterns = new[]
        {
            @"\bFROM\s+@\w+\b(?!\s*=)",      /* FROM @var but not FROM @var = */
            @"\bJOIN\s+@\w+\b",
            @"\bINSERT\s+(INTO\s+)?@\w+\b",  /* INSERT @var or INSERT INTO @var */
            @"\bUPDATE\s+@\w+\b(?!\s*=)",    /* UPDATE @var but not SET @var = */
            @"\bDELETE\s+(FROM\s+)?@\w+\b",  /* DELETE @var or DELETE FROM @var */
            @"\bMERGE\s+(INTO\s+)?@\w+\b"    /* MERGE @var or MERGE INTO @var */
        };

        foreach (var pattern in tableVarPatterns)
        {
            if (Regex.IsMatch(queryText, pattern, RegexOptions.IgnoreCase))
            {
                warnings.Add("Query may reference table variable(s): reproduction may require declaring and populating the table variable first");
                break;
            }
        }

        return warnings;
    }

    /// <summary>
    /// Extracts parameter names, data types, and compiled and runtime values from plan XML.
    /// Parses the ParameterList/ColumnReference elements in the showplan XML namespace.
    /// </summary>
    public static List<QueryParameter> ExtractParametersFromPlan(string planXml)
    {
        var parameters = new List<QueryParameter>();

        try
        {
            var doc = PlanXml.Parse(planXml);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

            /* Find all ColumnReference elements under ParameterList */
            var paramElements = doc.Descendants(ns + "ParameterList")
                .SelectMany(pl => pl.Elements(ns + "ColumnReference"));

            foreach (var elem in paramElements)
            {
                var name = elem.Attribute("Column")?.Value;
                var dataType = elem.Attribute("ParameterDataType")?.Value;

                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(dataType))
                {
                    continue;
                }

                parameters.Add(new QueryParameter
                {
                    Name = name,
                    DataType = dataType,
                    CompiledValue = Unwrap(elem.Attribute("ParameterCompiledValue")?.Value),
                    RuntimeValue = Unwrap(elem.Attribute("ParameterRuntimeValue")?.Value)
                });
            }
        }
        catch
        {
            /* Plan XML parse failure — return empty list */
        }

        return parameters;
    }

    /// <summary>
    /// Extracts StatementSetOptions from plan XML and returns ordered SET statements.
    /// These match the execution context the query was originally compiled under.
    /// </summary>
    private static List<string> ExtractSetOptionsFromPlan(string planXml)
    {
        var setStatements = new List<string>();

        try
        {
            var doc = PlanXml.Parse(planXml);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

            var setOptsEl = doc.Descendants(ns + "StatementSetOptions").FirstOrDefault();
            if (setOptsEl == null) return setStatements;

            /* Emit in conventional order matching SSMS/plan explorer output */
            var options = new (string Attribute, string SetName)[]
            {
                ("ANSI_NULLS", "ANSI_NULLS"),
                ("ANSI_PADDING", "ANSI_PADDING"),
                ("ANSI_WARNINGS", "ANSI_WARNINGS"),
                ("ARITHABORT", "ARITHABORT"),
                ("CONCAT_NULL_YIELDS_NULL", "CONCAT_NULL_YIELDS_NULL"),
                ("QUOTED_IDENTIFIER", "QUOTED_IDENTIFIER"),
                ("NUMERIC_ROUNDABORT", "NUMERIC_ROUNDABORT"),
            };

            foreach (var (attr, setName) in options)
            {
                var value = setOptsEl.Attribute(attr)?.Value;
                if (value != null)
                {
                    var onOff = value is "true" or "1" ? "ON" : "OFF";
                    setStatements.Add($"SET {setName} {onOff};");
                }
            }
        }
        catch
        {
            /* Plan XML parse failure — return empty list, SET options are best-effort */
        }

        return setStatements;
    }

    /// <summary>
    /// Strips the parameter declaration prefix from query text captured via sp_executesql.
    /// Query text like "(@p1 int, @p2 nvarchar(50))SELECT ..." becomes "SELECT ...".
    /// The list is found by the same parser that keeps parameter substitution out of it.
    /// </summary>
    internal static string StripParameterPrefix(string queryText)
    {
        /* No list (0), or a list that never closes (-1): the text stays as it is, as before. */
        var bodyStart = ParameterSubstitution.DeclarationListEnd(queryText);
        return bodyStart <= 0 ? queryText : queryText[bodyStart..].TrimStart();
    }

    /// <summary>A parsed plan's parameter as a script uses it.</summary>
    internal static QueryParameter FromPlan(PlanParameter parameter) => new()
    {
        Name = parameter.Name,
        DataType = parameter.DataType,
        CompiledValue = Unwrap(parameter.CompiledValue),
        RuntimeValue = Unwrap(parameter.RuntimeValue)
    };

    /// <summary>A plan's value without the parentheses and GUID notation around it: (42) is 42.</summary>
    private static string? Unwrap(string? value) =>
        string.IsNullOrEmpty(value) ? value : StripGuidWrapper(StripParentheses(value));

    /// <summary>
    /// Strips surrounding parentheses from a value.
    /// Example: "(42)" → "42", "((1))" → "(1)"
    /// </summary>
    private static string StripParentheses(string value)
    {
        if (value.Length >= 2 && value[0] == '(' && value[^1] == ')')
        {
            return value[1..^1];
        }
        return value;
    }

    /// <summary>
    /// Strips GUID wrapper notation from compiled values.
    /// Example: "{guid'AB12CD34-...'}" → "'AB12CD34-...'"
    /// </summary>
    private static string StripGuidWrapper(string value)
    {
        if (value.StartsWith("{guid'", StringComparison.OrdinalIgnoreCase) && value.EndsWith("'}", StringComparison.Ordinal))
        {
            return "'" + value[6..^2] + "'";
        }
        return value;
    }

    /// <summary>
    /// Escapes text for use inside an N'...' literal: quotes, and a backslash before a line break,
    /// which would otherwise join a comment's next line, such as a WHERE, to the comment.
    /// </summary>
    private static string EscapeSqlString(string value)
    {
        return ParameterSubstitution.KeepBackslashBreaks(value.Replace("'", "''"));
    }

    /// <summary>
    /// Makes text safe inside the header's block comment. "*/" would close the comment and
    /// "/*" would open a nested one (T-SQL block comments nest), so both are split with a
    /// space. Line breaks become spaces too, so each value stays on one line of the header
    /// and cannot put GO on a line of its own there.
    /// </summary>
    private static string CommentSafe(string? text)
    {
        /* \p{Cc} covers CR, LF, tab and NEL; U+2028 and U+2029 are the Unicode line and
           paragraph separators, which some editors also treat as line breaks. */
        return Regex.Replace(text ?? "", @"[\p{Cc}\u2028\u2029]", " ")
            .Replace("*/", "* /")
            .Replace("/*", "/ *");
    }

    /// <summary>
    /// Validates a parameter name from plan XML as a plain @identifier. Simple and
    /// forced parameterization name their parameters @0, @1, ..., so a digit may
    /// come right after the @. Anything else is dropped from the generated script.
    /// </summary>
    private static bool IsValidParameterName(string name)
    {
        /* \A and \z, not ^ and $: $ also matches before a final line break. */
        return Regex.IsMatch(name, @"\A@[\p{L}\p{Nd}_@#$]+\z");
    }

    /// <summary>
    /// Validates a parameter data type from plan XML by its shape: one to three
    /// dot-separated names, each plain or in brackets, then an optional (n), (max),
    /// (p,s) or (n,name) suffix, as in decimal(18,2), sys.geography or
    /// vector(3,float16). A type with anything else, such as text after the closing
    /// paren, is dropped with a warning rather than producing a script that fails.
    /// Spaces are allowed only inside brackets and around the suffix's parts, and the
    /// suffix's numbers use only the digits 0 to 9. No quotes, comment characters or
    /// line breaks get through, so it can't disturb the sp_executesql declaration list.
    /// </summary>
    private static bool IsValidDataType(string dataType)
    {
        const string name = @"(?:\[[\p{L}\p{Nd}_ ]+\]|[\p{L}_][\p{L}\p{Nd}_]*)";
        return Regex.IsMatch(
            dataType,
            $@"\A{name}(?:\.{name}){{0,2}}(?: *\( *(?:max|[0-9]+(?: *, *(?:[0-9]+|{name}))?) *\))?\z",
            RegexOptions.IgnoreCase);
    }

    private static bool IsSafeLiteral(string value) => ParameterSubstitution.IsSafeLiteral(value);
}

/// <summary>
/// Represents a parameter extracted from a query plan's ParameterList.
/// </summary>
public class QueryParameter
{
    public string Name { get; set; } = "";
    public string DataType { get; set; } = "";
    public string? CompiledValue { get; set; }

    /// <summary>The value the recorded execution passed. Only an actual plan has one.</summary>
    public string? RuntimeValue { get; set; }

    /// <summary>Whether another statement of the batch reads the name and the plan has no value for it there.</summary>
    internal bool StandsInForUnrecorded { get; set; }

    /// <summary>The value a repro runs with: the recorded execution's, or the compiled one without it.</summary>
    internal string? BoundValue => string.IsNullOrEmpty(RuntimeValue) ? CompiledValue : RuntimeValue;
}
