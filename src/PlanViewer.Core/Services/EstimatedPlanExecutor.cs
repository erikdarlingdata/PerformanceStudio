using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace PlanViewer.Core.Services;

/// <summary>
/// Captures an estimated execution plan using SET SHOWPLAN_XML ON.
/// The query is NOT actually executed — SQL Server returns the plan only.
///
/// <para>That holds only while showplan is on, and a script can turn it off: a batch holding only
/// SET SHOWPLAN_XML OFF takes effect at once, and every batch after it would really run (#810).
/// So batches that only set showplan are not sent, and showplan is set again and proven on before
/// each batch that is.</para>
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

        /* A dropped connection must fail the run. A silent reconnect between two batches would
           send the next one to a session that does not have showplan on (#810). */
        builder.ConnectRetryCount = 0;

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Execute the query one GO-separated batch at a time, in order, on this connection.
        // With SHOWPLAN XML ON each batch returns one result set per statement, each
        // containing a ShowPlanXML document. Nothing runs, so a GO count (GO 5) has nothing
        // to repeat: each batch is planned once.
        var batches = SqlBatchSplitter.Split(queryText);
        if (batches.Count == 0) return null; /* nothing but blanks and GO lines: nothing to run */

        var planXmls = await PlanBatchesAsync(
            batches,
            text => SendAsync(connection, text, timeoutSeconds, cancellationToken),
            cancellationToken);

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

    /// <summary>
    /// Plans each batch through <paramref name="send"/>, which sends one batch and returns the
    /// first value of each result set. Separate from the connection so that what gets sent, and
    /// when the run stops, can be tested without a server.
    /// </summary>
    internal static async Task<List<string>> PlanBatchesAsync(
        IReadOnlyList<SqlBatch> batches,
        Func<string, Task<IReadOnlyList<string>>> send,
        CancellationToken cancellationToken)
    {
        var planXmls = new List<string>();
        for (int b = 0; b < batches.Count; b++)
        {
            if (IsShowplanOnlyBatch(batches[b].Text)) continue;

            try
            {
                await send("SET SHOWPLAN_XML ON");

                /* Proof, not trust: with showplan on, SELECT 1 comes back as a plan. */
                var probe = await send("SELECT 1;");
                if (probe.Count == 0 || !IsShowPlanXml(probe[0]))
                    throw new InvalidOperationException(
                        $"Stopped before batch {b + 1} of {batches.Count} (line {batches[b].StartLine}: {batches[b].FirstLine}): " +
                        "SQL Server did not confirm that SHOWPLAN_XML is on. " +
                        "That batch and the ones after it were not sent, because they could run.");

                /* A plan variant's text holds PLAN PER VALUE, which the server rejects (#948). */
                var text = PlanPerValueHint.Remove(batches[b].Text, keepLines: true);
                planXmls.AddRange((await send(text)).Where(IsShowPlanXml));
            }
            catch (SqlException ex) when (batches.Count > 1 && !cancellationToken.IsCancellationRequested)
            {
                throw new BatchExecutionException(b + 1, batches.Count, batches[b], ex);
            }
        }

        return planXmls;
    }

    private static bool IsShowPlanXml(string value) =>
        value.TrimStart().StartsWith("<ShowPlanXML", StringComparison.Ordinal);

    /* BEGIN and END are allowed around it: the server takes BEGIN SET SHOWPLAN_XML OFF END. */
    private static readonly Regex ShowplanOnly = new(
        @"^(?:\s|;|\bBEGIN\b|\bEND\b)*(?:\bSET\s+SHOWPLAN_(?:XML|ALL|TEXT)\s+(?:ON|OFF)\b(?:\s|;|\bBEGIN\b|\bEND\b)*)+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// True when the batch does nothing but set SHOWPLAN_XML, SHOWPLAN_ALL or SHOWPLAN_TEXT.
    /// Such a batch is left out of an estimated plan. The server refuses a batch that mixes one
    /// of these with another statement (error 1067), so no other batch can change the setting
    /// and run something in the same round trip.
    /// </summary>
    internal static bool IsShowplanOnlyBatch(string batchText) =>
        ShowplanOnly.IsMatch(WithoutComments(batchText));

    /* Comments become a space. Quotes are not tracked: a batch with a string or a quoted name
       keeps the opening character, so it can never match the pattern above. */
    private static string WithoutComments(string sql)
    {
        var text = new StringBuilder(sql.Length);
        var depth = 0;
        for (var i = 0; i < sql.Length; i++)
        {
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (sql[i] == '/' && next == '*') { depth++; i++; }
            else if (depth > 0)
            {
                if (sql[i] == '*' && next == '/') { depth--; i++; text.Append(' '); }
            }
            else if (sql[i] == '-' && next == '-')
            {
                while (i + 1 < sql.Length && sql[i + 1] != '\n' && sql[i + 1] != '\r') i++;
                text.Append(' ');
            }
            else text.Append(sql[i]);
        }

        return text.ToString();
    }

    private static async Task<IReadOnlyList<string>> SendAsync(
        SqlConnection connection, string batchText, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        using var queryCmd = new SqlCommand(batchText, connection);
        queryCmd.CommandTimeout = timeoutSeconds;

        await using var registration = cancellationToken.Register(() =>
        {
            try { queryCmd.Cancel(); } catch { /* best effort */ }
        });

        var values = new List<string>();
        using var reader = await queryCmd.ExecuteReaderAsync(cancellationToken);
        do
        {
            if (await reader.ReadAsync(cancellationToken))
                values.Add(reader.GetValue(0)?.ToString() ?? "");
        }
        while (await reader.NextResultAsync(cancellationToken));

        return values;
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
