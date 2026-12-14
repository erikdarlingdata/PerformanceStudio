using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The scan behind the "unresolved variables" warning (the Parameters card and the repro script
/// header). It reads names the way the "with values" substitution does: system functions such as
/// <c>@@ROWCOUNT</c>, string literals, quoted names and comments hold no variables.
/// </summary>
public class UnresolvedVariableScanTests
{
    [Theory]
    [InlineData("SELECT @@ROWCOUNT")]
    [InlineData("SELECT @@ERROR, @@SPID, @@TRANCOUNT, @@IDENTITY, @@FETCH_STATUS")]
    [InlineData("IF @@ROWCOUNT = 0 RETURN")]
    public void SystemFunctions_AreNotVariables(string text)
    {
        Assert.Empty(ParameterSubstitution.FindVariableNames(text));
    }

    [Fact]
    public void AtSignInStringLiteral_IsNotAVariable()
    {
        var names = ParameterSubstitution.FindVariableNames("SELECT 1 WHERE e LIKE '%@example.com' AND n = N'it''s @x'");

        Assert.Empty(names);
    }

    [Fact]
    public void AtSignInCommentsAndQuotedNames_IsNotAVariable()
    {
        var text = "SELECT [a@b], \"c@d\" -- set @foo later\n/* and @bar /* nested @baz */ */ FROM t";

        Assert.Empty(ParameterSubstitution.FindVariableNames(text));
    }

    [Fact]
    public void RealVariables_AreFoundOnceEach_InOrder()
    {
        var names = ParameterSubstitution.FindVariableNames(
            "SELECT @b, @a FROM t WHERE x = @B AND y LIKE '@no' AND z = @a_1 AND @@ROWCOUNT > 0");

        Assert.Equal(new[] { "@b", "@a", "@a_1" }, names);
    }

    [Fact]
    public void NameWithHashOrDollar_IsOneVariable()
    {
        Assert.Equal(new[] { "@a#1", "@b$" }, ParameterSubstitution.FindVariableNames("SELECT @a#1, @b$"));
    }

    [Fact]
    public void AtSignInsideAnIdentifier_IsNotAVariable()
    {
        Assert.Empty(ParameterSubstitution.FindVariableNames("SELECT a@b FROM t"));
    }

    [Fact]
    public void ReproScript_DoesNotWarnAboutSystemFunctionsOrLiteralText()
    {
        var sql = ReproScriptBuilder.BuildReproScript(
            "SELECT @@ROWCOUNT WHERE e LIKE '%@example.com' -- @foo",
            "db", planXml: null, isolationLevel: null);

        Assert.DoesNotContain("Variables in query without values", sql);
    }

    [Fact]
    public void ReproScript_StillWarnsAboutARealLocalVariable()
    {
        var sql = ReproScriptBuilder.BuildReproScript(
            "SELECT @@ROWCOUNT, @rep FROM t",
            "db", planXml: null, isolationLevel: null);

        Assert.Contains("Variables in query without values: @rep.", sql);
    }
}
