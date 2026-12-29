/*
 * Copyright (c) 2026 Erik Darling, Darling Data LLC
 *
 * This file is part of the SQL Server Performance Monitor.
 *
 * Licensed under the MIT License. See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace PlanViewer.Core.Services;

/// <summary>
/// Executes a query against SQL Server with SET STATISTICS XML ON to capture
/// the actual execution plan with runtime statistics. All data result sets
/// are consumed and discarded. It returns the plan XML, and says when the script left a
/// transaction open. When a batch fails, the plans captured before it come with the
/// <see cref="CaptureFailedException"/>.
/// </summary>
public static class ActualPlanExecutor
{
    /// <summary>
    /// What the app and the CLI say when a script ends with a transaction still open. It does not
    /// say that the rollback is done: after a large change the server may still be rolling back,
    /// and holding locks, for a while after the connection closes.
    /// </summary>
    public const string OpenTransactionRollsBack = "The script left a transaction open. Closing the connection rolls it back.";

    /// <summary>What the app says when an actual plan run is cancelled.</summary>
    public const string CancelledRun =
        "The run was cancelled. Changes from finished batches and committed statements stay. An open transaction is rolled back.";

    /// <summary>
    /// Executes the given query text and captures the actual execution plan XML.
    /// </summary>
    /// <param name="connectionString">Connection string to the target server.</param>
    /// <param name="databaseName">Database context for execution.</param>
    /// <param name="queryText">The query text to execute.</param>
    /// <param name="planXml">Optional estimated plan XML (used to extract SET options and parameters).</param>
    /// <param name="isolationLevel">Optional transaction isolation level.</param>
    /// <param name="isAzureSqlDb">If true, skips USE [database] in the repro script.</param>
    /// <param name="timeoutSeconds">Command timeout in seconds.</param>
    /// <param name="cancellationToken">Cancellation token for user abort.</param>
    /// <param name="transactionLeftOpen">Called when the script ran to its end with a transaction
    /// still open. The connection closes on return, which rolls it back.</param>
    /// <param name="connected">Called when the connection is open, before anything is sent on it. A
    /// run cancelled before that has changed nothing.</param>
    /// <returns>The actual execution plan XML, or null if no plan was captured.</returns>
    /// <exception cref="InvalidOperationException">No plan was captured, and a result shaped like
    /// one was skipped because of its column name. The message gives the name.</exception>
    /// <exception cref="CaptureFailedException">A batch failed, or the server answered a batch with
    /// an estimated plan. It carries the actual plans captured.</exception>
    public static Task<string?> ExecuteForActualPlanAsync(
        string connectionString,
        string? databaseName,
        string queryText,
        string? planXml,
        string? isolationLevel,
        bool isAzureSqlDb,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        Action? transactionLeftOpen = null,
        Action? connected = null,
        IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues = null) =>
        ExecuteOnAsync(text => new SqlConnection(text), connectionString, databaseName, queryText, planXml,
            isolationLevel, isAzureSqlDb, timeoutSeconds, cancellationToken, transactionLeftOpen, connected,
            batchValues);

    /// <summary>
    /// <see cref="ExecuteForActualPlanAsync"/> on the connection that <paramref name="connect"/>
    /// makes. A test passes one that records what it is sent.
    /// </summary>
    internal static async Task<string?> ExecuteOnAsync(
        Func<string, DbConnection> connect,
        string connectionString,
        string? databaseName,
        string queryText,
        string? planXml,
        string? isolationLevel,
        bool isAzureSqlDb,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        Action? transactionLeftOpen,
        Action? connected = null,
        IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues = null)
    {
        /* The text is cut into batches at GO lines, because the server does not know GO. */
        var batches = BuildBatchScripts(queryText, databaseName, planXml, isolationLevel, isAzureSqlDb,
            out var sessionSettings, batchValues);
        if (batches.Count == 0) return null; /* nothing but blanks and GO lines: nothing to run */

        await using var connection = connect(
            CaptureConnectionString(connectionString, databaseName, isAzureSqlDb));
        await connection.OpenAsync(cancellationToken);
        connected?.Invoke();

        /* Column names of results that held showplan XML and were not taken for plans. */
        var otherNames = new List<string>();
        var estimatedPlans = 0;
        var leftOpen = false;
        var captured = await CaptureAsync(
            sessionSettings,
            batches,
            async text =>
            {
                using var command = Command(connection, text, timeoutSeconds);
                await command.ExecuteNonQueryAsync(cancellationToken);
            },
            (script, plans) => RunBatchAsync(connection, script, timeoutSeconds, plans, otherNames,
                () => estimatedPlans++, cancellationToken),
            () => CountOpenTransactionsAsync(connection, cancellationToken),
            () =>
            {
                leftOpen = true;
                transactionLeftOpen?.Invoke();
            },
            cancellationToken,
            () => estimatedPlans);

        if (estimatedPlans > 0)
        {
            var message = StatementsDidNotRun(estimatedPlans, leftOpen);
            throw new CaptureFailedException(message, captured, new InvalidOperationException(message));
        }

        if (captured == null && otherNames.Count > 0)
            throw new InvalidOperationException(NotTakenForAPlan(otherNames[0], leftOpen));

        return captured;
    }

    /* SHOWPLAN is on for some or all of the script, so the server answered without running it. */
    private static string StatementsDidNotRun(int estimatedPlans, bool leftOpen) =>
        $"The server returned {estimatedPlans} estimated {(estimatedPlans == 1 ? "plan" : "plans")}, so not every "
            + "statement ran. A SHOWPLAN setting in the script, such as SET SHOWPLAN_XML ON, does this. "
            + "Take it out to get the actual plan."
            + (leftOpen ? " " + OpenTransactionRollsBack : "");

    /* Why there is no plan, when a result looked like one. A server that names the column of its
       plans differently would otherwise give "no plan" with no reason. */
    internal static string NotTakenForAPlan(string columnName, bool leftOpen)
    {
        var named = columnName.Length == 0 ? "has no name" : $"is named \"{columnName}\"";
        return $"No plan captured. A result holding showplan XML was not taken for one: its column {named}, "
            + $"and a plan's column is named \"{PlanColumnName}\"."
            + (leftOpen ? " " + OpenTransactionRollsBack : "");
    }

    private static DbCommand Command(DbConnection connection, string text, int timeoutSeconds)
    {
        var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = timeoutSeconds;
        return command;
    }

    /* A script can leave the session showing plans instead of running (SHOWPLAN), or parsing,
       compiling or describing only (PARSEONLY, NOEXEC, FMTONLY). A SELECT then answers with no
       number, and an open transaction would go unsaid. Each SHOWPLAN setting has to be a batch
       of its own. STATISTICS XML goes off with the last of them. */
    private static readonly string[] BeforeTheCount =
    [
        "SET SHOWPLAN_XML OFF;",
        "SET SHOWPLAN_TEXT OFF;",
        "SET SHOWPLAN_ALL OFF;",
        "SET PARSEONLY OFF; SET NOEXEC OFF; SET FMTONLY OFF; SET STATISTICS XML OFF;",
    ];

    /* How many transactions the script left open. */
    private static async Task<int?> CountOpenTransactionsAsync(
        DbConnection connection, CancellationToken cancellationToken)
    {
        foreach (var setting in BeforeTheCount)
        {
            /* A setting that fails must not cost the count, which has a try of its own. */
            try
            {
                using var command = Command(connection, setting, 5);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (DbException) { }
        }

        using var count = Command(connection, "SELECT @@TRANCOUNT;", 5);
        return await count.ExecuteScalarAsync(cancellationToken) as int?;
    }

    /// <summary>
    /// The connection a capture runs on. It is one session of its own: not MARS, which rolls back
    /// a transaction that a batch leaves open for the next one (BEGIN TRAN, GO, ... GO, ROLLBACK),
    /// and not pooled, so that closing it rolls back whatever the script left open and drops its
    /// SET options and temp tables.
    /// </summary>
    internal static string CaptureConnectionString(string connectionString, string? databaseName, bool isAzureSqlDb)
    {
        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            MultipleActiveResultSets = false,
            Pooling = false,
        };

        /* Override database in connection string */
        if (!string.IsNullOrEmpty(databaseName) && !isAzureSqlDb)
        {
            builder.InitialCatalog = databaseName;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// A capture run on an open session: sends the scripts, then asks how many transactions are
    /// still open. <paramref name="run"/> sends a batch and adds its plans to the list it is given,
    /// if it is given one. Separate from the connection for the same reason as
    /// <see cref="SendScriptsAsync"/>. <paramref name="countEstimatedPlans"/> says how many estimated
    /// plans the server has answered with so far.
    /// </summary>
    internal static async Task<string?> CaptureAsync(
        string sessionSettings,
        IReadOnlyList<(SqlBatch Batch, string Script)> batches,
        Func<string, Task> execute,
        Func<string, List<string>?, Task> run,
        Func<Task<int?>> countOpenTransactions,
        Action? transactionLeftOpen,
        CancellationToken cancellationToken,
        Func<int>? countEstimatedPlans = null)
    {
        var plans = new List<string>();
        var runs = 0;

        /* False when the session cannot say: it is dead, or the run was cancelled. */
        async Task<bool> LeftATransactionOpenAsync()
        {
            try { return await countOpenTransactions() > 0; }
            catch { return false; }
        }

        string? Merged() => plans.Count switch
        {
            0 => null,
            1 => plans[0],
            _ => EstimatedPlanExecutor.MergeShowPlanXmls(plans),
        };

        try
        {
            await SendScriptsAsync(
                sessionSettings,
                batches,
                execute,
                async (script, keepPlan) =>
                {
                    await run(script, keepPlan ? plans : null);
                    runs++;
                },
                cancellationToken);
        }
        /* Whatever ended the run, a connection that closed under the reader included, the plans
           captured before it go with the failure. */
        catch (Exception ex) when (ex is not (SessionSetupException or OperationCanceledException)
            && !cancellationToken.IsCancellationRequested)
        {
            var leftOpen = await LeftATransactionOpenAsync();
            throw new CaptureFailedException(
                FailureMessage(ex, batches, runs, plans.Count > 0, leftOpen, countEstimatedPlans?.Invoke() ?? 0),
                Merged(), ex);
        }

        if (await LeftATransactionOpenAsync())
            transactionLeftOpen?.Invoke();

        return Merged();
    }

    /* The server's message, then what ran before the failure and what became of it. With an
       estimated plan among the answers, a batch that was sent did not always run, so none is counted. */
    private static string FailureMessage(
        Exception error, IReadOnlyList<(SqlBatch Batch, string Script)> batches, int runs, bool hasPlans, bool leftOpen,
        int estimatedPlans)
    {
        /* A script of one batch fails with the server's own exception. */
        var failed = error is BatchExecutionException batchError ? batchError.BatchNumber - 1 : 0;
        var before = batches.Take(failed).ToList();
        var batchesBefore = before.Count(b => b.Batch.Repeat > 0);
        var timesBefore = runs - before.Sum(b => b.Batch.Repeat);

        var message = new StringBuilder(error.Message.TrimEnd());
        if (message.Length > 0 && message[^1] is not ('.' or '!' or '?'))
            message.Append('.');

        if (estimatedPlans > 0)
        {
            message.Append(' ').Append(StatementsDidNotRun(estimatedPlans, leftOpen: false));
        }
        else
        {
            if (batchesBefore > 0)
                message.Append(batchesBefore == 1 ? " 1 batch ran before it." : $" {batchesBefore} batches ran before it.");
            if (timesBefore > 0)
                message.Append($" This batch ran {timesBefore} {(timesBefore == 1 ? "time" : "times")} before it failed.");
        }

        /* "Committed": XACT_ABORT and a deadlock roll back by themselves. Nothing is said when no
           statement is known to have run, as with a misspelled name in a one-statement script. */
        if (leftOpen)
            message.Append($" {OpenTransactionRollsBack} Changes committed outside it stay.");
        else if (runs > 0 || hasPlans)
            message.Append(" Only changes that were already committed stay.");

        return message.ToString();
    }

    /// <summary>
    /// Sends a capture run in order: the session settings, SET STATISTICS XML ON, then each batch
    /// as often as its GO line says. <paramref name="execute"/> sends a statement that returns
    /// nothing, <paramref name="run"/> sends a batch and says whether to keep its plan. Separate
    /// from the connection so that the order, and what a failure says, can be tested without a
    /// server.
    /// </summary>
    internal static async Task SendScriptsAsync(
        string sessionSettings,
        IReadOnlyList<(SqlBatch Batch, string Script)> batches,
        Func<string, Task> execute,
        Func<string, bool, Task> run,
        CancellationToken cancellationToken)
    {
        /* USE and the SET options go in a batch of their own, so a first batch that must start
           one (CREATE PROCEDURE, VIEW and the like) still does. SET STATISTICS XML is session
           state: on for every batch below. CaptureAsync turns it off again after them. */
        foreach (var setup in new[] { sessionSettings, "SET STATISTICS XML ON;" })
        {
            try
            {
                await execute(setup);
            }
            catch (DbException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SessionSetupException(setup, (ex as SqlException)?.LineNumber ?? 0, ex);
            }
        }

        for (int b = 0; b < batches.Count; b++)
        {
            try
            {
                for (int i = 0; i < batches[b].Batch.Repeat; i++)
                {
                    /* A repeated batch (GO 5) runs every time, but only the first run's plan is
                       kept: five copies of the same plan are noise. */
                    await run(batches[b].Script, i == 0);
                }
            }
            catch (Exception ex) when (batches.Count > 1 && ex is not OperationCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                throw new BatchExecutionException(b + 1, batches.Count, batches[b].Batch, ex);
            }
        }
    }

    /// <summary>
    /// Cuts the text into GO-separated batches and builds the script each one runs, and the
    /// <paramref name="sessionSettings"/> (USE, SET options) to send before them. A batch
    /// is wrapped in <c>sp_executesql</c> only when it needs parameters from the plan, and is sent
    /// as written otherwise, apart from a PLAN PER VALUE hint, which is taken out. They run
    /// on the same connection, so SET options, temp tables and USE carry over from the batches
    /// before. Every batch keeps its line breaks, so that a line number from the server counts
    /// from the batch's first line in the text. Every capture path, in the app and in the CLI,
    /// goes through here. <paramref name="batchValues"/> are each batch's own values, for a text built from
    /// the plan. Without them every batch is given the values of the whole plan.
    /// </summary>
    internal static List<(SqlBatch Batch, string Script)> BuildBatchScripts(
        string queryText, string? databaseName, string? planXml, string? isolationLevel, bool isAzureSqlDb,
        out string sessionSettings, IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues = null)
    {
        var batches = WithValues(queryText, planXml, batchValues);
        if (RunValues(batches, planXml, batchValues).Problem is { } problem)
            throw new InvalidOperationException(problem);

        sessionSettings = "";
        var result = new List<(SqlBatch, string)>();
        foreach (var (batch, values) in batches)
        {
            // Only the first batch's settings are used, and reading them parses the plan.
            var scripts = ReproScriptBuilder.BuildExecutionScripts(
                batch.Text, databaseName, result.Count == 0 ? planXml : null, isolationLevel, isAzureSqlDb, values);
            if (result.Count == 0)
                sessionSettings = scripts.SessionSettings;
            result.Add((batch, scripts.Query));
        }
        return result;
    }

    private static List<(SqlBatch Batch, IReadOnlyList<QueryParameter> Values)> WithValues(
        string queryText, string? planXml, IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues)
    {
        var batches = SqlBatchSplitter.Split(queryText);
        if (batchValues?.Count == batches.Count)
            return batches.Select((batch, i) => (batch, batchValues[i])).ToList();

        IReadOnlyList<QueryParameter> all = string.IsNullOrEmpty(planXml)
            ? [] : ReproScriptBuilder.ExtractParametersFromPlan(planXml);
        return batches.Select(batch => (batch, all)).ToList();
    }

    /// <summary>
    /// Why a run of the text with the plan's values would be wrong or could not compile, and what to say about
    /// the values it uses. Both null when there is nothing to say.
    /// </summary>
    internal static (string? Problem, string? Note) RunValues(
        string queryText, string? planXml, IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues = null) =>
        RunValues(WithValues(queryText, planXml, batchValues), planXml, batchValues);

    private static (string? Problem, string? Note) RunValues(
        List<(SqlBatch Batch, IReadOnlyList<QueryParameter> Values)> batches, string? planXml,
        IReadOnlyList<IReadOnlyList<QueryParameter>>? batchValues)
    {
        // A script with no plan is the user's own, and is sent as it is.
        if (string.IsNullOrEmpty(planXml) && batchValues == null)
            return (null, null);

        var ownValues = ReproScriptBuilder.HasOwnValues(batches.Count, batchValues);
        var scripts = batches
            .Select(b => ReproScriptBuilder.BuildExecutionScripts(b.Batch.Text, null, null, null, false, b.Values).Parameters)
            .ToList();
        return ReproScriptBuilder.WhyNotToRun(scripts, ownValues) is { } problem
            ? (problem, null)
            : (null, ReproScriptBuilder.RunNote(scripts));
    }

    private static async Task RunBatchAsync(
        DbConnection connection, string script, int timeoutSeconds,
        List<string>? capturedPlanXmls, List<string> otherNames, Action estimatedPlan,
        CancellationToken cancellationToken)
    {
        using var command = Command(connection, script, timeoutSeconds);

        /* Wire cancellation token to SqlCommand.Cancel() for clean abort */
        await using var registration = cancellationToken.Register(() =>
        {
            try { command.Cancel(); } catch { /* best effort */ }
        });

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        /* A repeat has no plan list, and its estimated plan is the first run's again. */
        await ReadResultSetsAsync(reader, capturedPlanXmls, cancellationToken, otherNames,
            capturedPlanXmls == null ? null : estimatedPlan);
    }

    /* The names SqlClient gives the columns whose values are not text. Reading one of these can
       throw: a decimal or a sql_variant beyond .NET's range, or a CLR type, whose name has three
       parts (database.schema.type). The text names are xml, ntext, nvarchar, nchar, text,
       varchar, char and json. A name in neither list is read, so that a new one cannot drop a
       plan without a word (#853). */
    private static bool CanHoldPlanXml(string typeName) =>
        !typeName.Contains('.') && typeName is not
            ("bigint" or "binary" or "bit" or "date" or "datetime" or "datetime2" or "datetimeoffset"
            or "decimal" or "float" or "image" or "int" or "money" or "numeric" or "real"
            or "smalldatetime" or "smallint" or "smallmoney" or "sql_variant" or "table" or "time"
            or "timestamp" or "tinyint" or "udt" or "uniqueidentifier" or "varbinary" or "vector");

    /// <summary>
    /// The name the server gives the column of a plan result set, with SET STATISTICS XML as with
    /// SET SHOWPLAN_XML. A query can return showplan XML of its own, such as one that reads
    /// sys.dm_exec_query_plan, so the text alone does not say that a result is a plan of this run.
    /// </summary>
    internal const string PlanColumnName = "Microsoft SQL Server 2005 XML Showplan";

    /* STATISTICS XML sends one plan for each statement that ran and had a plan, and its operators
       always have runtime counters, at zero rows too. A DECLARE, a constant SELECT or a branch that
       did not run sends no plan. So a plan without counters came from SHOWPLAN_XML. Either of the
       two elements that PlanStatements.HasActualStats reads will do. An attribute value holds no
       bare "<", so query text cannot match. */
    private static bool HasRuntimeData(string planXml) =>
        planXml.Contains("<RunTimeInformation", StringComparison.Ordinal)
        || planXml.Contains("<QueryTimeStats", StringComparison.Ordinal);

    /* SHOWPLAN_TEXT answers with one column named StmtText, SHOWPLAN_ALL with that and 17 more. */
    private static bool IsTextPlan(DbDataReader reader) =>
        reader.FieldCount > 0 && reader.GetName(0) == "StmtText"
        && (reader.FieldCount == 1 || reader.GetName(1) == "StmtId");

    /// <summary>
    /// Reads every result set of a batch, keeping the plan XML ones and discarding the data.
    /// <paramref name="otherNames"/> gets the column name of each result that is shaped like a plan,
    /// one row of showplan XML in one column, and has another name. <paramref name="estimatedPlan"/>
    /// is called for each plan without runtime data, which is not kept, and once for a batch that
    /// SHOWPLAN_ALL or SHOWPLAN_TEXT answered.
    /// </summary>
    internal static async Task ReadResultSetsAsync(
        DbDataReader reader, List<string>? capturedPlanXmls, CancellationToken cancellationToken,
        List<string>? otherNames = null, Action? estimatedPlan = null)
    {
        /* A query of the user's own can have a column of that name, but its plan comes after it. */
        var textPlan = false;
        var xmlPlan = false;

        /* Iterate all result sets. SET STATISTICS XML ON causes SQL Server to
           append a plan XML result set after each statement's data result set.
           The plan result set has a single row with a single XML column. */
        do
        {
            textPlan |= IsTextPlan(reader);

            /* Only a text column can hold plan XML. Reading any other value converts it,
               and a CLR type or a decimal beyond .NET's range throws (#829). */
            if (reader.FieldCount == 1 && CanHoldPlanXml(reader.GetDataTypeName(0))
                && await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetName(0);
                var value = reader.GetValue(0)?.ToString();
                var isShowPlan = value != null && value.TrimStart().StartsWith("<ShowPlanXML", StringComparison.Ordinal);
                if (isShowPlan && name == PlanColumnName)
                {
                    /* This is a plan XML result set: capture it */
                    xmlPlan = true;
                    if (HasRuntimeData(value!))
                        capturedPlanXmls?.Add(value!);
                    else
                        estimatedPlan?.Invoke();
                }
                else
                {
                    /* Data result set — consume and discard remaining rows */
                    var rows = 1;
                    while (await reader.ReadAsync(cancellationToken)) rows++;
                    if (isShowPlan && rows == 1)
                        otherNames?.Add(name);
                }
            }
            else
            {
                /* Any other data result set — consume and discard all rows */
                while (await reader.ReadAsync(cancellationToken)) { }
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        if (textPlan && !xmlPlan)
            estimatedPlan?.Invoke();
    }
}

/// <summary>
/// An actual plan run failed. The message carries the server's own, then says what ran before the
/// failure. <see cref="PlanXml"/> holds the plans captured up to then, and is null when there are
/// none.
/// </summary>
public sealed class CaptureFailedException : Exception
{
    public string? PlanXml { get; }

    public CaptureFailedException(string message, string? planXml, Exception inner)
        : base(message, inner)
    {
        PlanXml = planXml;
    }
}
