using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace PlanViewer.Core.Services;

/// <summary>
/// Captures an estimated execution plan using SET SHOWPLAN_XML ON.
/// The query is NOT actually executed — SQL Server returns the plan only.
/// Safe for production use.
/// </summary>
public static class EstimatedPlanExecutor
{
    /// <summary>
    /// Gets the estimated execution plan XML for a query without executing it.
    /// </summary>
    public static async Task<string?> GetEstimatedPlanAsync(
        string connectionString,
        string databaseName,
        string queryText,
        int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!string.IsNullOrEmpty(databaseName))
            builder.InitialCatalog = databaseName;

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Enable SHOWPLAN XML — subsequent executes return plan, not results
        using (var enableCmd = new SqlCommand("SET SHOWPLAN_XML ON", connection))
        {
            enableCmd.CommandTimeout = timeoutSeconds;
            await enableCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        // Execute the query one GO-separated batch at a time, in order, on this connection.
        // With SHOWPLAN XML ON each batch returns one result set per statement, each
        // containing a ShowPlanXML document. Nothing runs, so a GO count (GO 5) has nothing
        // to repeat: each batch is planned once.
        var planXmls = new List<string>();
        var batches = SqlBatchSplitter.Split(queryText);
        if (batches.Count == 0) return null; /* nothing but blanks and GO lines: nothing to run */

        for (int b = 0; b < batches.Count; b++)
        {
            try
            {
                await ReadBatchPlansAsync(connection, batches[b].Text, timeoutSeconds, planXmls, cancellationToken);
            }
            catch (SqlException ex) when (batches.Count > 1 && !cancellationToken.IsCancellationRequested)
            {
                throw new BatchExecutionException(b + 1, batches.Count, batches[b], ex);
            }
        }

        // Disable SHOWPLAN XML (best effort — connection is about to close)
        try
        {
            using var disableCmd = new SqlCommand("SET SHOWPLAN_XML OFF", connection);
            disableCmd.CommandTimeout = 5;
            await disableCmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch { /* connection cleanup */ }

        if (planXmls.Count == 0) return null;
        if (planXmls.Count == 1) return planXmls[0];
        return MergeShowPlanXmls(planXmls);
    }

    private static async Task ReadBatchPlansAsync(
        SqlConnection connection, string batchText, int timeoutSeconds,
        List<string> planXmls, CancellationToken cancellationToken)
    {
        using var queryCmd = new SqlCommand(batchText, connection);
        queryCmd.CommandTimeout = timeoutSeconds;

        await using var registration = cancellationToken.Register(() =>
        {
            try { queryCmd.Cancel(); } catch { /* best effort */ }
        });

        using var reader = await queryCmd.ExecuteReaderAsync(cancellationToken);
        do
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                var value = reader.GetValue(0)?.ToString();
                if (value != null && value.TrimStart().StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    planXmls.Add(value);
            }
        }
        while (await reader.NextResultAsync(cancellationToken));
    }

    /// <summary>
    /// Merges multiple ShowPlanXML documents into one by combining all Batch elements.
    /// </summary>
    internal static string MergeShowPlanXmls(List<string> planXmls)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var baseDoc = PlanXml.Parse(planXmls[0]);
        var batchSequence = baseDoc.Root!.Element(ns + "BatchSequence");
        if (batchSequence == null)
            return planXmls[0];

        for (int i = 1; i < planXmls.Count; i++)
        {
            var doc = PlanXml.Parse(planXmls[i]);
            var batches = doc.Root!.Element(ns + "BatchSequence")?.Elements(ns + "Batch");
            if (batches != null)
            {
                foreach (var batch in batches)
                    batchSequence.Add(batch);
            }
        }

        return baseDoc.ToString(SaveOptions.DisableFormatting);
    }
}
