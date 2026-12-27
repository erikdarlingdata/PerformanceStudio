using System;
using System.IO;
using System.Linq;
using System.Security;
using Avalonia.Controls;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The first statement of a cached procedure plan carries the procedure's header. The names the header declares are
/// parameters, not local variables, and running that text makes the procedure instead of running the statement.
/// </summary>
public class ModuleHeaderTests
{
    private const string PlanStatementText = "WHERE CreationDate &gt;= @date\" StatementId";

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS SELECT * FROM dbo.t WHERE a = @a")]
    [InlineData("create proc p (@a int, @b varchar(10) = 'x') as select @a, @b")]
    [InlineData("CREATE OR ALTER PROCEDURE [dbo].[p]\r\n    @a AS int = 5,\r\n    @b AS int OUTPUT\r\nWITH RECOMPILE\r\nAS\r\nSET @b = @a;")]
    [InlineData("ALTER PROCEDURE dbo.p /* why */ -- and\r\n @a dbo.list READONLY AS SELECT * FROM @a")]
    [InlineData("/* about */\r\nCREATE PROCEDURE dbo.p @a int, @b int WITH EXECUTE AS OWNER AS SELECT @a + @b")]
    [InlineData("CREATE FUNCTION dbo.f (@a int) RETURNS TABLE AS RETURN (SELECT @a AS a)")]
    [InlineData("CREATE FUNCTION dbo.f (@a int) RETURNS @r TABLE (a int) BEGIN INSERT @r SELECT @a; RETURN; END")]
    [InlineData("CREATE PROCEDURE dbo.p @a int = 1, @b int = @")]
    [InlineData("CREATE PROCEDURE dbo.p (@a int, @b decimal(18,")]
    public void AHeaderDeclaresEveryNameOfItsList(string text)
    {
        Assert.Empty(ParameterSubstitution.FindVariableNames(text)
            .Except(ExternalVariables.HeaderDeclaredNames(text), StringComparer.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS SELECT * FROM dbo.t WHERE a = @a AND b = @local", "@a")]
    [InlineData("CREATE FUNCTION dbo.f (@a int) RETURNS int BEGIN RETURN @a + @local END", "@a")]
    [InlineData("CREATE TRIGGER dbo.tr ON dbo.t AFTER INSERT AS SELECT @local", "")]
    [InlineData("SELECT * FROM dbo.t WHERE b = @local", "")]
    public void ANameTheBodyReadsIsNotTheHeaders(string text, string expected)
    {
        Assert.Equal(expected, string.Join(",", ExternalVariables.HeaderDeclaredNames(text)));
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @date datetime, @b int AS SELECT @date, @b", null)]
    [InlineData("CREATE PROCEDURE dbo.p @date datetime, @b int AS SELECT @date, @b, @local",
        "Unresolved variables: @local, not in parameter list")]
    [InlineData("SELECT @date, @b", "Unresolved variables: @b, not in parameter list")]
    public void TheCardWithAParameterList_NamesOnlyRealLocalVariables(string text, string? expected) => HeadlessUi.Run(() =>
    {
        var (_, notes) = Card(PlanXml(text));

        Assert.Equal(expected, notes.SingleOrDefault(n => n.StartsWith("Unresolved", StringComparison.Ordinal)));
    });

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS SELECT @a", null)]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS SELECT @a, @local",
        "Local variables detected (@local): the plan has no compiled values for them")]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS SELECT @a OPTION (OPTIMIZE FOR (@a UNKNOWN))",
        "OPTIMIZE FOR UNKNOWN on @a: optimizer used average density estimates instead of a sniffed value")]
    public void TheCardWithNoParameterList_IsHiddenWhenTheHeaderDeclaresEveryName(string text, string? expected) => HeadlessUi.Run(() =>
    {
        var (shown, notes) = Card(WithoutParameterList(PlanXml(text)));

        Assert.Equal(expected != null, shown);
        Assert.Equal(expected, notes.SingleOrDefault());
    });

    /// <summary>With the hint a parameter has no value in the plan either, so the card does not call it a local variable (#1058).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCardOfAStatementWithSniffingOff_NamesTheHint(bool withList) => HeadlessUi.Run(() =>
    {
        // The statement of a procedure: the plan does not say what @date is.
        var xml = PlanXml("SELECT @date OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))")
            .Replace("ParentObjectId=\"0\"", "ParentObjectId=\"8\"", StringComparison.Ordinal);

        var (shown, notes) = Card(withList ? xml : WithoutParameterList(xml));

        Assert.True(shown);
        var note = Assert.Single(notes);
        Assert.Contains("DISABLE_PARAMETER_SNIFFING", note, StringComparison.Ordinal);
        Assert.False(note.StartsWith("Local variables detected", StringComparison.Ordinal));
    });

    /// <summary>The card calls a name a local variable where rule 20 does, and nowhere else.</summary>
    [Theory]
    [InlineData("ParentObjectId=\"0\"", "", true, true)]
    [InlineData("ParentObjectId=\"0\"", "", false, true)]
    [InlineData("ParentObjectId=\"8\"", "", true, false)]
    [InlineData("ParentObjectId=\"8\"", "", false, false)]
    [InlineData("", "", true, false)]
    [InlineData("", "", false, false)]
    [InlineData("ParentObjectId=\"0\"", " OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))", true, true)]
    [InlineData("ParentObjectId=\"0\"", " OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))", false, true)]
    public void TheCard_CallsANameALocalVariableOnlyWhenThePlanShowsIt(string parent, string option, bool withList, bool local) => HeadlessUi.Run(() =>
    {
        var xml = PlanXml("SELECT @date" + option).Replace("ParentObjectId=\"0\"", parent, StringComparison.Ordinal);

        var (_, notes) = Card(withList ? xml : WithoutParameterList(xml));

        Assert.Equal(local, Assert.Single(notes).StartsWith("Local variables detected (@date)", StringComparison.Ordinal));
    });

    [Theory]
    [InlineData("OPTION(OPTIMIZE FOR UNKNOWN)", true)]
    [InlineData("OPTION(OPTIMIZE FOR UNKNOWN)", false)]
    [InlineData("OPTION(OPTIMIZE FOR (@date UNKNOWN))", true)]
    public void TheCard_ReadsTheHintOfQueryStore(string hint, bool withList) => HeadlessUi.Run(() =>
    {
        var xml = PlanXml("SELECT @date").Replace("ParentObjectId=\"0\"", $"ParentObjectId=\"8\" QueryStoreStatementHintText=\"{hint}\"", StringComparison.Ordinal);

        var (_, notes) = Card(withList ? xml : WithoutParameterList(xml));

        Assert.StartsWith("OPTIMIZE FOR UNKNOWN", Assert.Single(notes), StringComparison.Ordinal);
    });

    /// <summary>What each note says about each name, from the header, the hint, the plan guide and the kind of
    /// parameterization. None says that a value was sniffed.</summary>
    [Theory]
    // Sniffing off.
    [InlineData("SELECT @date OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))", "ParentObjectId=\"8\"", true, "parameters or local variables: @date", null)]
    [InlineData("SELECT @date OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))", "ParentObjectId=\"8\"", false, "parameters or local variables: @date", null)]
    // Off by the database option, which leaves no mark, or by a plan guide.
    [InlineData("SELECT @date", "ParentObjectId=\"8\"", true, "parameters or local variables: @date", null)]
    [InlineData("SELECT @date", "ParentObjectId=\"8\" PlanGuideName=\"guide_7\"", true, "parameters or local variables: @date", null)]
    [InlineData("SELECT @date", "ParentObjectId=\"8\" PlanGuideName=\"guide_7\"", false, "parameters or local variables: @date", null)]
    // A header that declares only one of the two names.
    [InlineData("CREATE PROCEDURE dbo.p @date datetime AS SELECT @date, @local", "ParentObjectId=\"8\"", true, "these parameters: @date", "(@local)")]
    [InlineData("CREATE PROCEDURE dbo.p @local int AS SELECT @date, @local", "ParentObjectId=\"8\"", true, "these parameters: @local", "(@date)")]
    // Forced parameterization made the name from a literal.
    [InlineData("SELECT @date", "ParentObjectId=\"0\" StatementParameterizationType=\"3\"", true, "these parameters: @date", null)]
    [InlineData("SELECT @date", "ParentObjectId=\"0\" StatementParameterizationType=\"3\"", false, "these parameters: @date", null)]
    public void TheCard_SaysWhatIsKnownOfEachName(string text, string attributes, bool withList, string rest, string? local) => HeadlessUi.Run(() =>
    {
        var xml = PlanXml(text)
            .Replace("StatementParameterizationType=\"0\"", "", StringComparison.Ordinal)
            .Replace("ParentObjectId=\"0\"", attributes, StringComparison.Ordinal);
        if (local != null)
            xml = xml.Replace("<ParameterList>", "<ParameterList><ColumnReference Column=\"@local\" ParameterDataType=\"int\" ParameterRuntimeValue=\"(1)\" />", StringComparison.Ordinal);

        var (_, notes) = Card(withList ? xml : WithoutParameterList(xml));

        Assert.EndsWith(rest, Assert.Single(notes, n => n.Contains("no compiled values for these", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Equal(local != null ? 2 : 1, notes.Length);
        if (local != null)
            Assert.Contains(local, Assert.Single(notes, n => n.StartsWith("Local variables", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain(notes, n => n.Contains("sniffed", StringComparison.Ordinal));
    });

    /// <summary>A default can be a system function, and a parameter's own name can start with @@.</summary>
    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @d int = @@DATEFIRST AS SELECT @d, @local", "@d")]
    [InlineData("CREATE PROCEDURE dbo.p @d int = @@DATEFIRST, @@e int = 3 AS SELECT @d, @local", "@d,@@e")]
    public void ASystemFunctionInADefaultIsNotADeclaredName(string text, string expected)
    {
        var header = ParameterSubstitution.FindModuleHeader(text)!;

        Assert.Equal(expected, string.Join(",", header.Names));
        Assert.StartsWith("SELECT", text[header.End..].TrimStart(), StringComparison.Ordinal);
    }

    private static string WithoutParameterList(string xml)
    {
        var start = xml.IndexOf("<ParameterList>", StringComparison.Ordinal);
        const string End = "</ParameterList>";
        return xml.Remove(start, xml.IndexOf(End, StringComparison.Ordinal) + End.Length - start);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @a int, @b int AS SELECT @a, @b, @local", "remove the header and declare @a, @b with values.")]
    [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1", "remove the header.")]
    public void TheReproScript_SaysThatItMakesTheObject(string text, string advice)
    {
        const string Plan = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><ParameterList>"
            + "<ColumnReference Column=\"@a\" ParameterDataType=\"int\" ParameterCompiledValue=\"(1)\" /></ParameterList></ShowPlanXML>";

        var script = ReproScriptBuilder.BuildReproScript(text, null, Plan, null);

        var warning = Assert.Single(script.Split('\n'), l => l.StartsWith(" - ", StringComparison.Ordinal)).TrimEnd();
        Assert.Contains("This script creates or changes that object", warning, StringComparison.Ordinal);
        Assert.EndsWith(advice, warning, StringComparison.Ordinal);
        Assert.DoesNotContain("needs none of the plan's parameters", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS SELECT @a", true)]
    [InlineData("CREATE TABLE dbo.t (a int)", false)]
    [InlineData("SELECT 1", false)]
    public void TheRunReproQuestion_SaysThatAHeaderMakesTheObject(string text, bool says)
    {
        Assert.Equal(says, RunWarning.For(text).Contains("creates or changes that object", StringComparison.Ordinal));
    }

    /// <summary>local_variable_plan with another statement text. Its parameter list holds @date.</summary>
    private static string PlanXml(string text)
    {
        var xml = File.ReadAllText(Path.Combine("Plans", "local_variable_plan.sqlplan"))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        var end = xml.IndexOf(PlanStatementText, StringComparison.Ordinal) + PlanStatementText.IndexOf('"');
        const string Attribute = "StatementText=\"";
        var start = xml.LastIndexOf(Attribute, end, StringComparison.Ordinal) + Attribute.Length;
        return xml[..start] + SecurityElement.Escape(text) + xml[end..];
    }

    private static (bool Shown, string[] Notes) Card(string planXml)
    {
        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(planXml, "header.sqlplan"), $"Plan failed to load: {viewer.LastLoadError}");
        var window = new Window { Content = viewer, Width = 1600, Height = 1000 };
        window.Show();
        window.UpdateLayout();

        var notes = viewer.FindControl<StackPanel>("ParametersContent")!.Children
            .OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        var shown = viewer.FindControl<Border>("ParametersCard")!.IsVisible;
        window.Close();
        return (shown, notes);
    }
}
