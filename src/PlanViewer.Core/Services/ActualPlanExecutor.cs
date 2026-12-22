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
    /// <summary>What the app and the CLI say when a script ends with a transaction still open.</summary>
    public const string OpenTransactionRolledBack = "The script left a transaction open. It was rolled back.";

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
    /// <param name="transactionRolledBack">Called when the script ran to its end with a transaction
    /// still open. The connection closes on return, which rolls it back.</param>
    /// <returns>The actual execution plan XML, or null if no plan was captured.</returns>
    /// <exception cref="CaptureFailedException">A batch failed. It carries the plans captured
    /// before the failure.</exception>
    public static async Task<string?> ExecuteForActualPlanAsync(
        string connectionString,
        string? databaseName,
        string queryText,
        string? planXml,
        string? isolationLevel,
        bool isAzureSqlDb,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        Action? transactionRolledBack = null)
    {
        /* The text is cut into batches at GO lines, because the server does not know GO. */
        var batches = BuildBatchScripts(queryText, databaseName, planXml, isolationLevel, isAzureSqlDb,
            out var sessionSettings);
        if (batches.Count == 0) return null; /* nothing but blanks and GO lines: nothing to run */

        await using var connection = new SqlConnection(
            CaptureConnectionString(connectionString, databaseName, isAzureSqlDb));
        await connection.OpenAsync(cancellationToken);

        return await CaptureAsync(
            sessionSettings,
            batches,
            async text =>
            {
                using var command = new SqlCommand(text, connection);
                command.CommandTimeout = timeoutSeconds;
                await command.ExecuteNonQueryAsync(cancellationToken);
            },
            (script, plans) => RunBatchAsync(connection, script, timeoutSeconds, plans, cancellationToken),
            async () =>
            {
                using var disableCmd = new SqlCommand("SET STATISTICS XML OFF;", connection);
                disableCmd.CommandTimeout = 5;
                await disableCmd.ExecuteNonQueryAsync(cancellationToken);

                using var countCmd = new SqlCommand("SELECT @@TRANCOUNT;", connection);
                countCmd.CommandTimeout = 5;
                return await countCmd.ExecuteScalarAsync(cancellationToken) as int?;
            },
            transactionRolledBack,
            cancellationToken);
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
    /// <see cref="SendScriptsAsync"/>.
    /// </summary>
    internal static async Task<string?> CaptureAsync(
        string sessionSettings,
        IReadOnlyList<(SqlBatch Batch, string Script)> batches,
        Func<string, Task> execute,
        Func<string, List<string>?, Task> run,
        Func<Task<int?>> countOpenTransactions,
        Action? transactionRolledBack,
        CancellationToken cancellationToken)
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
        catch (Exception ex) when (ex is DbException or BatchExecutionException
            && !cancellationToken.IsCancellationRequested)
        {
            var leftOpen = await LeftATransactionOpenAsync();
            throw new CaptureFailedException(FailureMessage(ex, batches, runs, plans.Count > 0, leftOpen), Merged(), ex);
        }

        if (await LeftATransactionOpenAsync())
            transactionRolledBack?.Invoke();

        return Merged();
    }

    /* The server's message, then what ran before the failure and what became of it. */
    private static string FailureMessage(
        Exception error, IReadOnlyList<(SqlBatch Batch, string Script)> batches, int runs, bool hasPlans, bool leftOpen)
    {
        /* A script of one batch fails with the server's own exception. */
        var failed = error is BatchExecutionException batchError ? batchError.BatchNumber - 1 : 0;
        var before = batches.Take(failed).ToList();
        var batchesBefore = before.Count(b => b.Batch.Repeat > 0);
        var timesBefore = runs - before.Sum(b => b.Batch.Repeat);

        var message = new StringBuilder(error.Message.TrimEnd());
        if (message.Length > 0 && message[^1] is not ('.' or '!' or '?'))
            message.Append('.');

        if (batchesBefore > 0)
            message.Append(batchesBefore == 1 ? " 1 batch ran before it." : $" {batchesBefore} batches ran before it.");
        if (timesBefore > 0)
            message.Append($" This batch ran {timesBefore} {(timesBefore == 1 ? "time" : "times")} before it failed.");

        /* "Committed": XACT_ABORT and a deadlock roll back by themselves. Nothing is said when no
           statement is known to have run, as with a misspelled name in a one-statement script. */
        if (leftOpen)
            message.Append($" {OpenTransactionRolledBack} Changes committed outside it stay.");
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
            catch (DbException ex) when (batches.Count > 1 && !cancellationToken.IsCancellationRequested)
            {
                throw new BatchExecutionException(b + 1, batches.Count, batches[b].Batch, ex);
            }
        }
    }

    /// <summary>
    /// Cuts the text into GO-separated batches and builds the script each one runs, and the
    /// <paramref name="sessionSettings"/> (USE, SET options) to send before them. The first batch
    /// is wrapped in <c>sp_executesql</c> only when it needs parameters from the plan. The rest
    /// run as written, less a PLAN PER VALUE hint, on the same connection, so SET options, temp tables and USE carry over
    /// from the batches before. Every capture path, in the app and in the CLI, goes through here.
    /// </summary>
    internal static List<(SqlBatch Batch, string Script)> BuildBatchScripts(
        string queryText, string? databaseName, string? planXml, string? isolationLevel, bool isAzureSqlDb,
        out string sessionSettings)
    {
        sessionSettings = "";
        var result = new List<(SqlBatch, string)>();
        foreach (var batch in SqlBatchSplitter.Split(queryText))
        {
            var script = PlanPerValueHint.Remove(batch.Text, keepLines: true);
            if (result.Count == 0)
            {
                (sessionSettings, script) = ReproScriptBuilder.BuildExecutionScripts(
                    batch.Text, databaseName, planXml, isolationLevel, isAzureSqlDb);
            }
            result.Add((batch, script));
        }
        return result;
    }

    private static async Task RunBatchAsync(
        SqlConnection connection, string script, int timeoutSeconds,
        List<string>? capturedPlanXmls, CancellationToken cancellationToken)
    {
        using var command = new SqlCommand(script, connection);
        command.CommandTimeout = timeoutSeconds;

        /* Wire cancellation token to SqlCommand.Cancel() for clean abort */
        await using var registration = cancellationToken.Register(() =>
        {
            try { command.Cancel(); } catch { /* best effort */ }
        });

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await ReadResultSetsAsync(reader, capturedPlanXmls, cancellationToken);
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
    /// Reads every result set of a batch, keeping the plan XML ones and discarding the data.
    /// </summary>
    internal static async Task ReadResultSetsAsync(
        DbDataReader reader, List<string>? capturedPlanXmls, CancellationToken cancellationToken)
    {
        /* Iterate all result sets. SET STATISTICS XML ON causes SQL Server to
           append a plan XML result set after each statement's data result set.
           The plan result set has a single row with a single XML column. */
        do
        {
            /* Only a text column can hold plan XML. Reading any other value converts it,
               and a CLR type or a decimal beyond .NET's range throws (#829). */
            if (reader.FieldCount == 1 && CanHoldPlanXml(reader.GetDataTypeName(0))
                && await reader.ReadAsync(cancellationToken))
            {
                var value = reader.GetValue(0)?.ToString();
                if (value != null && value.TrimStart().StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    /* This is a plan XML result set — capture it */
                    capturedPlanXmls?.Add(value);
                }
                else
                {
                    /* Data result set — consume and discard remaining rows */
                    while (await reader.ReadAsync(cancellationToken)) { }
                }
            }
            else
            {
                /* Any other data result set — consume and discard all rows */
                while (await reader.ReadAsync(cancellationToken)) { }
            }
        }
        while (await reader.NextResultAsync(cancellationToken));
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
