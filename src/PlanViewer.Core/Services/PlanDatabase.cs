using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace PlanViewer.Core.Services;

/// <summary>
/// The database a plan came from (#810). Showplan XML has no database context attribute: the name
/// is only on the object and column references.
/// </summary>
public static class PlanDatabase
{
    /// <summary>
    /// The one database the plan's object and column references name. With none or several,
    /// <c>Name</c> is null and <c>Note</c> says why, for the top of a repro script.
    /// tempdb and the resource database are never the database a query ran in, so they are left out.
    /// </summary>
    public static (string? Name, string? Note) Find(string? planXml)
    {
        var names = Names(planXml);
        return names.Count switch
        {
            1 => (names[0], null),
            0 => (null, "The plan does not name a database, so there is no USE statement. Add one before executing."),
            _ => (null, $"The plan names several databases ({string.Join(", ", names)}), so there is no USE statement. Add one before executing."),
        };
    }

    internal static List<string> Names(string? planXml)
    {
        if (string.IsNullOrEmpty(planXml)) return new List<string>();

        try
        {
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            return PlanXml.Parse(planXml).Descendants()
                .Where(e => e.Name == ns + "Object" || e.Name == ns + "ColumnReference")
                .Select(e => Unquote(e.Attribute("Database")?.Value))
                .Where(n => n.Length > 0
                    && !n.Equals("tempdb", StringComparison.OrdinalIgnoreCase)
                    && !n.Equals("mssqlsystemresource", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException or ArgumentException)
        {
            return new List<string>();
        }
    }

    private static string Unquote(string? name) =>
        name is ['[', .., ']'] ? name[1..^1].Replace("]]", "]") : name ?? "";
}
