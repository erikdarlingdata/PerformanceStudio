using System;

namespace PlanViewer.Core.Services;

/// <summary>
/// What kind of Azure server this is, if it is one. The server's own answer,
/// <c>SERVERPROPERTY('EngineEdition')</c>, decides once it is known. The host name the client
/// connected to is read only while it is not. Two questions, which Managed Instance answers
/// differently: <see cref="IsAzureService"/> and <see cref="IsAzureSqlDatabase"/>.
/// </summary>
/// <remarks>
/// Engine editions: 5 Azure SQL Database, 6 Azure Synapse dedicated pool, 8 Azure SQL Managed
/// Instance, 11 Synapse serverless pool or Fabric warehouse, 12 SQL database in Fabric. 9, Azure
/// SQL Edge, runs on the user's own machine and is not a service.
/// </remarks>
public static class AzureSql
{
    /* The public cloud's two, then the US Government and China clouds. */
    private static readonly string[] HostSuffixes =
    {
        ".database.windows.net",
        ".database.azure.com",
        ".database.usgovcloudapi.net",
        ".database.chinacloudapi.cn"
    };

    /// <summary>Whether this is an Azure or Fabric service, Managed Instance included.</summary>
    public static bool IsAzureService(int? engineEdition, string? serverName) =>
        engineEdition is { } edition
            ? edition is 5 or 6 or 8 or 11 or 12
            : LabelsBeforeSuffix(serverName) != null;

    /// <summary>
    /// Whether this is Azure SQL Database, or a service like it in that <c>USE</c> cannot move a
    /// session to another database: a Synapse dedicated pool, or SQL database in Fabric. False
    /// for Managed Instance, which can.
    /// </summary>
    public static bool IsAzureSqlDatabase(int? engineEdition, string? serverName) =>
        engineEdition is { } edition
            ? edition is 5 or 6 or 12
            : LabelsBeforeSuffix(serverName) is < 2;

    /// <summary>
    /// How many labels the host has in front of an Azure SQL suffix, or null when it has none of
    /// the suffixes. A database server has one, its name. A Managed Instance has its DNS zone
    /// too, and "public" on its public endpoint. "privatelink" and "secondary" are in the names
    /// of both, so they are not counted.
    /// </summary>
    private static int? LabelsBeforeSuffix(string? serverName)
    {
        if (serverName == null)
            return null;

        var host = serverName.Trim();
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            host = host[4..];

        // The port, or an instance name.
        var end = host.IndexOfAny(new[] { ',', '\\' });
        if (end >= 0)
            host = host[..end];
        host = host.Trim().TrimEnd('.');

        foreach (var suffix in HostSuffixes)
        {
            if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                continue;

            var labels = 0;
            foreach (var label in host[..^suffix.Length].Split('.'))
            {
                if (!label.Equals("privatelink", StringComparison.OrdinalIgnoreCase)
                    && !label.Equals("secondary", StringComparison.OrdinalIgnoreCase))
                    labels++;
            }

            return labels;
        }

        return null;
    }
}
