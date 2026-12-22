using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace PlanViewer.Core.Services;

/// <summary>One statement of a plan that has a query plan of its own, so a repro script can be built for it.</summary>
/// <param name="Text">The statement as the plan records it, parameter names and all.</param>
/// <param name="PlanXml">A plan document holding only this statement's query plans and SET options.</param>
public sealed record ReproStatement(string Text, string PlanXml);

/// <summary>
/// Cuts a plan into the statements a repro script can be built for, each with only its own
/// parameters, SET options and object references (#810).
/// </summary>
public static class ReproStatements
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>
    /// The statements in document order. Statements inside a function body are left out: they run
    /// as part of the statement that calls the function. <c>Total</c> counts every statement,
    /// those without a query plan (DECLARE, SET, EXEC) included.
    /// </summary>
    public static (IReadOnlyList<ReproStatement> Statements, int Total) Read(string? planXml)
    {
        if (string.IsNullOrEmpty(planXml)) return (Array.Empty<ReproStatement>(), 0);

        var all = PlanXml.Parse(planXml).Descendants()
            .Where(e => e.Attribute("StatementText") != null && !e.Ancestors(Ns + "UDF").Any())
            .ToList();

        var statements = new List<ReproStatement>();
        foreach (var statement in all)
        {
            /* A statement's own plans: not the ones of a statement nested inside it. */
            var plans = statement.Descendants(Ns + "QueryPlan")
                .Where(plan => plan.Ancestors().First(a => a.Attribute("StatementText") != null) == statement)
                .ToList();
            if (plans.Count == 0) continue;

            var document = new XElement(Ns + "ShowPlanXML",
                statement.Element(Ns + "StatementSetOptions"),
                plans.Select(WithoutNestedStatements));

            statements.Add(new ReproStatement(
                statement.Attribute("StatementText")!.Value,
                document.ToString(SaveOptions.DisableFormatting)));
        }

        return (statements, all.Count);
    }

    private static XElement WithoutNestedStatements(XElement plan)
    {
        var copy = new XElement(plan);
        copy.Descendants(Ns + "UDF").Remove();
        return copy;
    }
}
