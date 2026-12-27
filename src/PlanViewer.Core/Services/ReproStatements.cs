using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>One statement of a plan that has a query plan of its own, so a repro script can be built for it.</summary>
/// <param name="Text">The statement as the plan records it, parameter names and all.</param>
/// <param name="PlanXml">A plan document holding only this statement's query plans and SET options.</param>
/// <param name="Note">What the text on its own leaves out: the IF or WHILE around it, or its end. Null when nothing.</param>
/// <param name="InModule">Whether it is a statement of a procedure, which runs in the procedure's database.</param>
public sealed record ReproStatement(string Text, string PlanXml, string? Note = null, bool InModule = false);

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
        var texts = all.ConvertAll(ShowPlanParser.ToText);
        var places = TriggerStatements.Find(texts);
        for (var i = 0; i < all.Count; i++)
        {
            var statement = all[i];
            /* A statement's own plans: not the ones of a statement nested inside it. */
            var plans = statement.Descendants(Ns + "QueryPlan")
                .Where(plan => plan.Ancestors().First(a => a.Attribute("StatementText") != null) == statement)
                .ToList();
            if (plans.Count == 0) continue;

            var document = new XElement(Ns + "ShowPlanXML",
                statement.Element(Ns + "StatementSetOptions"),
                plans.Select(WithoutNestedStatements));

            var text = statement.Attribute("StatementText")!.Value;
            var note = text.Length >= PlanStatement.TruncationLengthThreshold ? PlanQueryText.Truncated
                : statement.Name == Ns + "StmtCond" || texts[i].IsCondition ? OnlyCondition
                : IsConditional(statement) ? RunsOnCondition
                : MissesStatements(statement) ? PlanQueryText.StatementsBefore
                : null;
            if (places[i] != TriggerStatements.Place.OnItsOwn)
                note = note == null ? RanInAnother : $"{note} {RanInAnother}";
            statements.Add(new ReproStatement(
                ParameterSubstitution.WithoutBlockWords(text), document.ToString(SaveOptions.DisableFormatting), note,
                InModule: statement.Ancestors(Ns + "StoredProc").Any()
                    || statement.Attribute("ParentObjectId")?.Value is { } id && id != "0"));
        }

        return (statements, all.Count);
    }

    internal const string RunsOnCondition =
        "In its batch this statement runs only when an IF or WHILE allows it, and this script does not hold that condition.";

    internal const string RanInAnother =
        "A trigger or an INSERT ... EXECUTE can have run this statement as part of another one in this plan. Run only one of the two, or its work can be done twice.";

    internal const string OnlyCondition =
        "This is the condition of an IF or WHILE. The script does not hold the statements it controls, and it does not run without one.";

    /* Only a batch's first statement can show it. */
    private static bool MissesStatements(XElement statement)
    {
        if (statement.Parent?.Parent is not { } batch || batch.Name != Ns + "Batch" || statement.ElementsBeforeSelf().Any())
            return false;

        return PlanQueryText.MissesStatements(ShowPlanParser.ToText(statement));
    }

    /* Under a branch of an IF or WHILE. A statement of a procedure that the branch calls is too. */
    private static bool IsConditional(XElement statement) =>
        statement.Ancestors().Any(a => a.Name == Ns + "Then" || a.Name == Ns + "Else");

    private static XElement WithoutNestedStatements(XElement plan)
    {
        var copy = new XElement(plan);
        copy.Descendants(Ns + "UDF").Remove();
        return copy;
    }
}
