/*
 * Copyright (c) 2026 Erik Darling, Darling Data LLC
 *
 * This file is part of the SQL Server Performance Monitor.
 *
 * Licensed under the MIT License. See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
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
        var batches = BuildBatchScripts(queryText, databaseName, planXml, isolationLevel, isAzureSqlDb);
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

        /* SET STATISTICS XML is session state: on for every batch below, and off again at the
           end so the pooled connection does not keep it. */
        using (var enableCmd = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            enableCmd.CommandTimeout = timeoutSeconds;
            await enableCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        for (int b = 0; b < batches.Count; b++)
        {
            try
            {
                for (int run = 0; run < batches[b].Batch.Repeat; run++)
                {
                    /* A repeated batch (GO 5) runs every time, but only the first run's plan is
                       kept: five copies of the same plan are noise. */
                    await RunBatchAsync(connection, batches[b].Script, timeoutSeconds,
                        run == 0 ? capturedPlanXmls : null, cancellationToken);
                }
            }
            catch (SqlException ex) when (batches.Count > 1 && !cancellationToken.IsCancellationRequested)
            {
                throw new BatchExecutionException(b + 1, batches.Count, batches[b].Batch, ex);
            }
        }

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
    /// Cuts the text into GO-separated batches and builds the script each one runs. The first
    /// gets the repro header (USE, SET options, parameters). The rest run as written, on the same
    /// connection, so SET options, temp tables and USE carry over from the batches before.
    /// Every capture path, in the app and in the CLI, goes through here.
    /// </summary>
    internal static List<(SqlBatch Batch, string Script)> BuildBatchScripts(
        string queryText, string? databaseName, string? planXml, string? isolationLevel, bool isAzureSqlDb)
    {
        var result = new List<(SqlBatch, string)>();
        foreach (var batch in SqlBatchSplitter.Split(queryText))
        {
            var script = result.Count == 0
                ? ReproScriptBuilder.BuildReproScript(
                    batch.Text, databaseName, planXml, isolationLevel,
                    source: "Actual Plan Capture", isAzureSqlDb: isAzureSqlDb)
                : batch.Text;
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

        /* Iterate all result sets. SET STATISTICS XML ON causes SQL Server to
           append a plan XML result set after each statement's data result set.
           The plan result set has a single row with a single XML column. */
        do
        {
            if (reader.FieldCount == 1 && await reader.ReadAsync(cancellationToken))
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
                /* Multi-column data result set — consume and discard all rows */
                while (await reader.ReadAsync(cancellationToken)) { }
            }
        }
        while (await reader.NextResultAsync(cancellationToken));
    }
}
