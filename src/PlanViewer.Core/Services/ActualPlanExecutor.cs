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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace PlanViewer.Core.Services;

/// <summary>
/// Executes a query against SQL Server with SET STATISTICS XML ON to capture
/// the actual execution plan with runtime statistics. All data result sets
/// are consumed and discarded — only the plan XML is returned.
/// </summary>
public static class ActualPlanExecutor
{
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
    /// <returns>The actual execution plan XML, or null if no plan was captured.</returns>
    public static async Task<string?> ExecuteForActualPlanAsync(
        string connectionString,
        string? databaseName,
        string queryText,
        string? planXml,
        string? isolationLevel,
        bool isAzureSqlDb,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        /* The text is cut into batches at GO lines, because the server does not know GO. */
        var batches = BuildBatchScripts(queryText, databaseName, planXml, isolationLevel, isAzureSqlDb,
            out var sessionSettings);
        if (batches.Count == 0) return null; /* nothing but blanks and GO lines: nothing to run */

        var capturedPlanXmls = new List<string>();

        /* Override database in connection string */
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!string.IsNullOrEmpty(databaseName) && !isAzureSqlDb)
        {
            builder.InitialCatalog = databaseName;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await SendScriptsAsync(
            sessionSettings,
            batches,
            async text =>
            {
                using var command = new SqlCommand(text, connection);
                command.CommandTimeout = timeoutSeconds;
                await command.ExecuteNonQueryAsync(cancellationToken);
            },
            (script, keepPlan) => RunBatchAsync(connection, script, timeoutSeconds,
                keepPlan ? capturedPlanXmls : null, cancellationToken),
            cancellationToken);

        try
        {
            using var disableCmd = new SqlCommand("SET STATISTICS XML OFF;", connection);
            disableCmd.CommandTimeout = 5;
            await disableCmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch { /* connection cleanup */ }

        if (capturedPlanXmls.Count == 0) return null;
        if (capturedPlanXmls.Count == 1) return capturedPlanXmls[0];
        return EstimatedPlanExecutor.MergeShowPlanXmls(capturedPlanXmls);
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
           state: on for every batch below, and off again at the end so the pooled connection
           does not keep it. */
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
    /// run as written, on the same connection, so SET options, temp tables and USE carry over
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
            var script = batch.Text;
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
