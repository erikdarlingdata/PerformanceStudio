using System.Collections.Generic;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #467: the statement text in a plan is what SQL Server compiled, which under
/// <c>PARAMETERIZATION FORCED</c> means every literal has already been replaced by <c>@0</c>,
/// <c>@1</c> … The values are in the plan's ParameterList, and these cover putting them back.
///
/// <para>The token boundary is the part worth being paranoid about. <c>@1</c> is a prefix of
/// <c>@11</c>, so a naive replace corrupts the statement instead of fixing it, and an <c>@0</c>
/// inside a string literal is data that must survive untouched.</para>
/// </summary>
public class ParameterSubstitutionTests
{
    /// <summary>An int for an integer or NULL. Any other value has no type here, so it is written as it is.</summary>
    private static PlanParameter Param(string name, string? compiled, string? runtime = null) =>
        new() { Name = name, DataType = int.TryParse((runtime ?? compiled)?.Trim('(', ')'), out _) || compiled == "NULL" ? "int" : "", CompiledValue = compiled, RuntimeValue = runtime };

    [Fact]
    public void NumericValue_LosesItsParentheses()
    {
        var result = ParameterSubstitution.Apply(
            "WHERE [t].[StatusId] = @1",
            new List<PlanParameter> { Param("@1", "(5)") });

        Assert.Equal("WHERE [t].[StatusId] = 5", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void StringValue_KeepsItsQuotes()
    {
        var result = ParameterSubstitution.Apply(
            "WHERE [t0].[AuthUserId] = @0",
            new List<PlanParameter> { Param("@0", "'123456'") });

        Assert.Equal("WHERE [t0].[AuthUserId] = '123456'", result.Text);
    }

    [Fact]
    public void ShorterNameIsNotSubstitutedInsideALongerOne()
    {
        /* The corruption a naive Replace("@1", "5") produces: "@11" becomes "51". */
        var result = ParameterSubstitution.Apply(
            "WHERE a = @1 AND b = @11",
            new List<PlanParameter> { Param("@1", "(5)"), Param("@11", "(99)") });

        Assert.Equal("WHERE a = 5 AND b = 99", result.Text);
        Assert.Equal(2, result.SubstitutionCount);
    }

    [Fact]
    public void ShorterNameWithNoLongerCounterpartStillLeavesTheLongerNameAlone()
    {
        var result = ParameterSubstitution.Apply(
            "WHERE a = @1 AND b = @11",
            new List<PlanParameter> { Param("@1", "(5)") });

        Assert.Equal("WHERE a = 5 AND b = @11", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void AssignedVariable_IsNotOverwrittenWithItsOwnValue()
    {
        /* #482: the shape that made this worth handling is a real committed plan —
           "SELECT @job_name = name, @owner_sid = owner_sid" with both compiled values NULL. Writing
           the value over the target gives "SELECT NULL = name", which is not merely unrunnable but
           reads as a comparison. Both list positions, because the second one arrives after a comma
           rather than after SELECT. */
        var result = ParameterSubstitution.Apply(
            "SELECT @a = name, @b = owner FROM t WHERE id = @c",
            new List<PlanParameter> { Param("@a", "NULL"), Param("@b", "NULL"), Param("@c", "(9)") });

        Assert.Equal("SELECT @a = name, @b = owner FROM t WHERE id = 9", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void SetAssignment_IsNotOverwrittenEither()
    {
        var result = ParameterSubstitution.Apply(
            "SET @a = @b",
            new List<PlanParameter> { Param("@a", "(1)"), Param("@b", "(2)") });

        Assert.Equal("SET @a = 2", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void TopClauseAssignment_IsNotOverwritten()
    {
        /* SELECT TOP (1) @a = col: the back-scan from @a used to meet TOP's ")" and extract an
           empty word, so the #482 guard never engaged and the copied SQL read "TOP (1) NULL =
           SomeCol". The guard now steps over exactly one balanced group; @n inside TOP's own
           group is still a read and still gets its value, which is what makes the copy runnable. */
        var result = ParameterSubstitution.Apply(
            "SELECT TOP (1) @a = SomeCol FROM t ORDER BY SomeCol",
            new List<PlanParameter> { Param("@a", "NULL") });

        Assert.Equal("SELECT TOP (1) @a = SomeCol FROM t ORDER BY SomeCol", result.Text);
        Assert.Equal(0, result.SubstitutionCount);
    }

    [Fact]
    public void TopClauseParameter_IsStillSubstituted()
    {
        /* The mirror image: @n is TOP's row count, a read, and the assignment target next to it
           must not drag it under the guard. */
        var result = ParameterSubstitution.Apply(
            "SELECT TOP (@n) @a = SomeCol FROM t",
            new List<PlanParameter> { Param("@n", "(5)"), Param("@a", "NULL") });

        Assert.Equal("SELECT TOP (5) @a = SomeCol FROM t", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void ExecReturnStatusAndFirstNamedArgument_AreNotOverwritten()
    {
        /* Two shapes the back-scan cannot see, because what precedes each is a procedure name
           rather than SELECT or SET. Inside an EXEC statement "=" has no other meaning, so both
           the return-status variable and the FIRST named argument are targets — the second and
           later named arguments were already protected by the list-comma rule, and must stay so. */
        var result = ParameterSubstitution.Apply(
            "EXEC @rc = dbo.proc @debug = @debug, @limit = @limit",
            new List<PlanParameter>
            {
                Param("@rc", "(0)"), Param("@debug", "(1)"), Param("@limit", "(50)")
            });

        /* The names survive on the left; the values land on the right, which is the whole point
           of substituting an EXEC — a runnable call with this execution's arguments. */
        Assert.Equal("EXEC @rc = dbo.proc @debug = 1, @limit = 50", result.Text);
        Assert.Equal(2, result.SubstitutionCount);
    }

    [Fact]
    public void FetchIntoTargets_AreNotOverwritten()
    {
        /* FETCH assigns with no "=" anywhere, so the forward scan finds nothing and the answer
           has to come from the INTO leading the list — for every member of it, not just the
           first. */
        var result = ParameterSubstitution.Apply(
            "FETCH NEXT FROM cur INTO @a, @b",
            new List<PlanParameter> { Param("@a", "(1)"), Param("@b", "(2)") });

        Assert.Equal("FETCH NEXT FROM cur INTO @a, @b", result.Text);
        Assert.Equal(0, result.SubstitutionCount);
    }

    [Fact]
    public void UpdateSetAgainstAColumn_IsStillSubstituted()
    {
        /* SET here is UPDATE's, assigning INTO the column FROM the parameter — a read of @p.
           The keyword rule only guards a parameter directly in front of the "=", and @p is on
           the other side of it. */
        var result = ParameterSubstitution.Apply(
            "UPDATE t SET col = @p WHERE id = @id",
            new List<PlanParameter> { Param("@p", "(7)"), Param("@id", "(3)") });

        Assert.Equal("UPDATE t SET col = 7 WHERE id = 3", result.Text);
        Assert.Equal(2, result.SubstitutionCount);
    }

    [Fact]
    public void PositionalExecArgumentsAndInLists_AreStillSubstituted()
    {
        /* Comma-separated reads, either side of the INTO hop's reasoning: positional EXEC
           arguments have a procedure name at the head of their list, an IN list has "(" — and
           neither is INTO, so both keep their values. */
        var exec = ParameterSubstitution.Apply(
            "EXEC dbo.p @a, @b",
            new List<PlanParameter> { Param("@a", "(1)"), Param("@b", "(2)") });

        Assert.Equal("EXEC dbo.p 1, 2", exec.Text);

        var inList = ParameterSubstitution.Apply(
            "WHERE x IN (@a, @b)",
            new List<PlanParameter> { Param("@a", "(1)"), Param("@b", "(2)") });

        Assert.Equal("WHERE x IN (1, 2)", inList.Text);
    }

    [Fact]
    public void ComparisonOperatorsThatEndInEquals_AreStillSubstituted()
    {
        /* The parameter on the LEFT, which is the only side where the assignment check has anything
           to decide. It looks forward for a lone "=", and ">=" / "<=" / "<>" / "!=" all put their own
           character in front of it — so a comparison written with the parameter first must not be
           mistaken for an assignment. The last one is a bare "=" that is still a comparison, because
           what precedes it is AND rather than SELECT, SET or a list comma. */
        var result = ParameterSubstitution.Apply(
            "WHERE @0 >= a AND @0 <= b AND @0 <> c AND @0 != d AND @0 = e",
            new List<PlanParameter> { Param("@0", "(3)") });

        Assert.Equal("WHERE 3 >= a AND 3 <= b AND 3 <> c AND 3 != d AND 3 = e", result.Text);
        Assert.Equal(5, result.SubstitutionCount);
    }

    [Fact]
    public void SelectListAliasAssignment_IsStillSubstituted()
    {
        /* "VoteTypeId = @VoteTypeId" is an alias on the left and the parameter on the right — a read,
           and the exact shape param-sniffing-posttypeid2 carries. */
        var result = ParameterSubstitution.Apply(
            "SELECT VoteTypeId = @p FROM v WHERE v.VoteTypeId = @p",
            new List<PlanParameter> { Param("@p", "(2)") });

        Assert.Equal("SELECT VoteTypeId = 2 FROM v WHERE v.VoteTypeId = 2", result.Text);
        Assert.Equal(2, result.SubstitutionCount);
    }

    [Fact]
    public void NameInsideAStringLiteral_IsLeftAlone()
    {
        var result = ParameterSubstitution.Apply(
            "WHERE a = @0 AND note = 'sent to @0 by hand'",
            new List<PlanParameter> { Param("@0", "'x'") });

        Assert.Equal("WHERE a = 'x' AND note = 'sent to @0 by hand'", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void NameInsideAStringLiteralWithDoubledQuotes_IsStillLeftAlone()
    {
        /* The doubled quote does not end the literal, so @0 after it is still inside one. */
        var result = ParameterSubstitution.Apply(
            "WHERE note = 'it''s @0 already' AND a = @0",
            new List<PlanParameter> { Param("@0", "(7)") });

        Assert.Equal("WHERE note = 'it''s @0 already' AND a = 7", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void NameInsideADelimitedIdentifierOrComment_IsLeftAlone(string newline)
    {
        /* A lone CR ends a -- comment too, as seen on SQL Server 2022. */
        var text = "SELECT [@0] /* not @0 either */ FROM t -- and not @1" + newline + "WHERE a = @0";

        var result = ParameterSubstitution.Apply(text, new List<PlanParameter> { Param("@0", "(1)") });

        Assert.Equal(text.Replace("a = @0", "a = 1"), result.Text);
        Assert.Equal(1, result.SubstitutionCount);
        Assert.Equal(new[] { "@0" }, ParameterSubstitution.FindVariableNames(text));
    }

    [Fact]
    public void NameAtTheTailOfAnIdentifier_IsNotAParameterReference()
    {
        /* "t@0" is one identifier. Substituting the tail of it produces nonsense. */
        var result = ParameterSubstitution.Apply(
            "SELECT t@0 FROM x WHERE a = @0",
            new List<PlanParameter> { Param("@0", "(1)") });

        Assert.Equal("SELECT t@0 FROM x WHERE a = 1", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void GlobalVariable_IsNotMistakenForAParameter()
    {
        /* @@ROWCOUNT reads as one token, so a parameter named @ROWCOUNT cannot land inside it. */
        var result = ParameterSubstitution.Apply(
            "SELECT @@ROWCOUNT, @ROWCOUNT",
            new List<PlanParameter> { Param("@ROWCOUNT", "(3)") });

        Assert.Equal("SELECT @@ROWCOUNT, 3", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void NullValue_IsSubstituted()
    {
        var result = ParameterSubstitution.Apply(
            "WHERE a = @p",
            new List<PlanParameter> { Param("@p", "NULL") });

        Assert.Equal("WHERE a = CAST(NULL AS int)", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void RuntimeValueWins_WhenBothArePresent()
    {
        /* Compiled is what the plan was built for; runtime is what this execution passed, and the
           point of copying the statement out is to run the case in front of you. */
        var result = ParameterSubstitution.Apply(
            "WHERE a = @p",
            new List<PlanParameter> { Param("@p", "(1)", "(2)") });

        Assert.Equal("WHERE a = 2", result.Text);
    }

    [Fact]
    public void CompiledValueIsUsed_WhenRuntimeIsMissing()
    {
        /* @6 in the #466 repro has a compiled value and no runtime value. */
        var result = ParameterSubstitution.Apply(
            "WHERE a >= @6",
            new List<PlanParameter> { Param("@6", "'2026-05-28 10:28:07.3132561'") });

        Assert.Equal("WHERE a >= '2026-05-28 10:28:07.3132561'", result.Text);
    }

    [Fact]
    public void ParameterWithNoValueAtAll_IsLeftAlone()
    {
        /* OPTION(RECOMPILE) and local variables produce names without values. Inventing one would
           be worse than leaving the name where the user can see it. */
        var result = ParameterSubstitution.Apply(
            "WHERE a = @known AND b = @unknown",
            new List<PlanParameter> { Param("@known", "(1)"), Param("@unknown", null) });

        Assert.Equal("WHERE a = 1 AND b = @unknown", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void ParameterInTheListButNotInTheText_ChangesNothing()
    {
        var result = ParameterSubstitution.Apply(
            "SELECT 1",
            new List<PlanParameter> { Param("@unused", "(1)") });

        Assert.Equal("SELECT 1", result.Text);
        Assert.Equal(0, result.SubstitutionCount);
    }

    [Fact]
    public void MissingInputs_AreHandledRatherThanThrown()
    {
        /* Both nulls are reachable: a plan can carry a statement with no text at all, and callers
           hand over whatever the parser produced. */
        Assert.Equal("", ParameterSubstitution.Apply(null, new List<PlanParameter>()).Text);
        Assert.Equal("SELECT 1", ParameterSubstitution.Apply("SELECT 1", null).Text);
        Assert.Equal("SELECT 1", ParameterSubstitution.Apply("SELECT 1", new List<PlanParameter>()).Text);
    }

    [Fact]
    public void GuidValue_LosesShowplansBraces()
    {
        /* {guid'...'} is showplan notation, not T-SQL, and is a syntax error if pasted. */
        var result = ParameterSubstitution.Apply(
            "WHERE id = @g",
            new List<PlanParameter>
            {
                Param("@g", "{guid'6F9619FF-8B86-D011-B42D-00C04FC964FF'}")
            });

        Assert.Equal("WHERE id = '6F9619FF-8B86-D011-B42D-00C04FC964FF'", result.Text);
    }

    [Fact]
    public void ValueWhoseParenthesesAreNotAWrapper_IsNotOneLiteral_NameStays()
    {
        /* "(5)+(6)" starts and ends with a parenthesis but is not wrapped in one pair, so the
           wrapper is not stripped, and what is left is not one literal. The text keeps the name
           instead of carrying the value. (This test used to expect "(a)+(b)" to be substituted;
           values are now checked as literals first.) */
        var result = ParameterSubstitution.Apply(
            "WHERE a = @p",
            new List<PlanParameter> { Param("@p", "(5)+(6)") });

        Assert.Equal("WHERE a = @p", result.Text);
        Assert.Equal(0, result.SubstitutionCount);
    }

    [Theory]
    [InlineData("5, 6")]
    [InlineData("1 + 2")]
    [InlineData("'a' + 'b'")]
    [InlineData("'it's'")]
    [InlineData("'abc' -- tail")]
    [InlineData("(SELECT 1)")]
    public void ValueThatIsNotOneLiteral_LeavesTheParameterName(string value)
    {
        var result = ParameterSubstitution.Apply(
            "WHERE a = @p AND b = @q",
            new List<PlanParameter> { Param("@p", value), Param("@q", "(7)") });

        Assert.Equal("WHERE a = @p AND b = 7", result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Fact]
    public void RuntimeValueThatIsNotOneLiteral_DoesNotFallBackToCompiledValue()
    {
        /* The runtime value wins, and when it cannot be used the name stays: quietly substituting
           the compiled value would show a different execution than the one being looked at. */
        var result = ParameterSubstitution.Apply(
            "WHERE a = @p",
            new List<PlanParameter> { Param("@p", "(1)", "1 + 2") });

        Assert.Equal("WHERE a = @p", result.Text);
    }

    [Theory]
    [InlineData("(5)", "5")]
    [InlineData("NULL", "CAST(NULL AS int)")]
    [InlineData("'it''s'", "'it''s'")]
    [InlineData("N'abc'", "N'abc'")]
    [InlineData("0x1F", "0x1F")]
    [InlineData("(1.5000000000000000e+000)", "1.5000000000000000e+000")]
    [InlineData("{guid'6F9619FF-8B86-D011-B42D-00C04FC964FF'}", "'6F9619FF-8B86-D011-B42D-00C04FC964FF'")]
    public void ValueThatIsOneLiteral_IsStillSubstituted(string value, string expected)
    {
        var result = ParameterSubstitution.Apply(
            "WHERE a = @p",
            new List<PlanParameter> { Param("@p", value) });

        Assert.Equal("WHERE a = " + expected, result.Text);
    }

    [Theory]
    [InlineData("WHERE b-@p1 > 0", "WHERE b-(-5) > 0")]
    [InlineData("SELECT DATEADD(DAY, -@p1, @d)", "SELECT DATEADD(DAY, -(-5), @d)")]
    public void NegativeValue_DirectlyAfterMinus_KeepsParenthesesSoItIsNotAComment(string text, string expected)
    {
        var result = ParameterSubstitution.Apply(
            text,
            new List<PlanParameter> { Param("@p1", "(-5)") });

        Assert.Equal(expected, result.Text);
        Assert.DoesNotContain("--", result.Text);
    }

    [Theory]
    [InlineData("WHERE b - @p1 > 0", "WHERE b - -5 > 0")]
    [InlineData("WHERE b = @p1", "WHERE b = -5")]
    [InlineData("WHERE b IN (@p1, 3)", "WHERE b IN (-5, 3)")]
    [InlineData("EXEC dbo.p @a = @p1", "EXEC dbo.p @a = -5")]
    [InlineData("EXEC dbo.p @p1", "EXEC dbo.p -5")]
    public void NegativeValue_Elsewhere_IsWrittenBare(string text, string expected)
    {
        /* "EXEC dbo.p @a = (-5)" is a syntax error: an EXEC argument must be a constant. */
        var result = ParameterSubstitution.Apply(
            text,
            new List<PlanParameter> { Param("@p1", "(-5)") });

        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void ForcedParameterizationPlan_GetsItsLiteralsBack()
    {
        /* The #466 reproduction, end to end from the plan file: seven parameters the engine
           manufactured, none of them declared anywhere, so the copied statement does not run. */
        var plan = PlanTestHelper.LoadAndAnalyze("forced_parameterization_plan.sqlplan");
        var statement = PlanTestHelper.FirstStatement(plan);

        Assert.Equal(7, statement.Parameters.Count);
        Assert.Contains("@0", statement.StatementText);

        var result = ParameterSubstitution.Apply(statement.StatementText, statement.Parameters);

        Assert.Equal(7, result.SubstitutionCount);
        Assert.Contains("[t0].[AuthUserId]='123456'", result.Text);
        Assert.Contains("[t].[StatusId] in (5,6,7,8,9)", result.Text);
        Assert.Contains("[t].[FromDateTime]>='2026-05-28 10:28:07.3132561'", result.Text);

        /* The literal that was never parameterized is still a literal, and no manufactured
           parameter name survives anywhere in the text. */
        Assert.Contains("like 'kexin%'", result.Text);
        Assert.DoesNotContain("@", result.Text);
    }

    [Fact]
    public void DeclarationList_IsLeftOutAndNotSubstituted()
    {
        /* A plan from the plan cache or Query Store keeps an sp_executesql statement's declaration
           list in front of it. Substituted like the rest, "(@p1 int, @p2 int)" became
           "(10 int, 20 int)", which is neither the plan's text nor runnable. */
        var result = ParameterSubstitution.Apply(
            "(@p1 int, @p2 int)SELECT t.Id FROM dbo.T AS t WHERE t.A IN (@p1, @p2)",
            new List<PlanParameter> { Param("@p1", "(10)"), Param("@p2", "(20)") });

        Assert.Equal("SELECT t.Id FROM dbo.T AS t WHERE t.A IN (10, 20)", result.Text);
        Assert.Equal(2, result.SubstitutionCount);
    }

    [Fact]
    public void DeclarationListWithParenthesizedTypes_EndsAtItsOwnClosingParenthesis()
    {
        /* The comma inside decimal(18,2) and the parentheses of both types are part of the list.
           Stopping at the first closing parenthesis would leave ",@b nvarchar(50))" in the text. */
        var result = ParameterSubstitution.Apply(
            "(@a decimal(18,2),@b nvarchar(50))SELECT * FROM t WHERE x = @a AND y = @b",
            new List<PlanParameter> { Param("@a", "(1.50)"), Param("@b", "N'abc'") });

        Assert.Equal("SELECT * FROM t WHERE x = 1.50 AND y = N'abc'", result.Text);
    }

    [Fact]
    public void DeclarationList_StaysWhenNothingIsSubstituted()
    {
        /* With no value to put back, the text is shown as the plan recorded it, list included. */
        const string text = "(@p1 int)SELECT 1";
        var result = ParameterSubstitution.Apply(text, new List<PlanParameter> { Param("@p1", "(10)") });

        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.SubstitutionCount);
    }

    [Fact]
    public void DeclarationListCutOffByTruncation_IsLeftAsItIs()
    {
        /* A plan cuts statement text off at 4,000 characters, and the declarations for a long IN
           list can fill all of them. Then the text is only declarations, with no statement after
           them, and putting values into it would make "(1 int,2 int,…" again. */
        const string text = "(@p0 int,@p1 int,@p2 in";
        var result = ParameterSubstitution.Apply(
            text, new List<PlanParameter> { Param("@p0", "(1)"), Param("@p1", "(2)") });

        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.SubstitutionCount);
    }

    [Fact]
    public void AutoParameterizedPlan_LosesItsDeclarationList()
    {
        /* The #556 reproduction, an auto-parameterized plan: its text starts with
           "(@1 tinyint,@2 int)", and the comparison report printed "(52 tinyint,2 int)SELECT". */
        var plan = PlanTestHelper.LoadAndAnalyze("non_sargable_compound_predicate_plan.sqlplan");
        var statement = PlanTestHelper.FirstStatement(plan);
        Assert.StartsWith("(@1 tinyint,@2 int)", statement.StatementText);

        var result = ParameterSubstitution.Apply(statement.StatementText, statement.Parameters);

        Assert.StartsWith("SELECT COUNT(*) FROM [dbo].[T] [t] WHERE [t].[A]=CAST(52 AS tinyint)", result.Text);
        Assert.DoesNotContain("@", result.Text);
    }

    [Theory]
    [InlineData("SELECT TOP 1 @x = c FROM t WHERE d = @x", "SELECT TOP 1 @x = c FROM t WHERE d = 5")]
    [InlineData("SELECT TOP (@x) @x = c FROM t", "SELECT TOP (5) @x = c FROM t")]
    [InlineData("SELECT TOP (1) PERCENT @x = c FROM t WHERE d = @x", "SELECT TOP (1) PERCENT @x = c FROM t WHERE d = 5")]
    [InlineData("SELECT TOP (1) WITH TIES @x = c FROM t WHERE d = @x ORDER BY c", "SELECT TOP (1) WITH TIES @x = c FROM t WHERE d = 5 ORDER BY c")]
    [InlineData("SELECT DISTINCT TOP 1 @x = c FROM t WHERE d = @x", "SELECT DISTINCT TOP 1 @x = c FROM t WHERE d = 5")]
    [InlineData("SELECT @x += c FROM t WHERE d = @x", "SELECT @x += c FROM t WHERE d = 5")]
    [InlineData("SET @x -= @x", "SET @x -= 5")]
    [InlineData("SET @x *= 2 + @x", "SET @x *= 2 + 5")]
    [InlineData("SET @x /= @x", "SET @x /= 5")]
    [InlineData("SET @x %= @x", "SET @x %= 5")]
    [InlineData("SET @x &= @x", "SET @x &= 5")]
    [InlineData("SET @x |= @x", "SET @x |= 5")]
    [InlineData("UPDATE t SET c = 1, @x ^= @x", "UPDATE t SET c = 1, @x ^= 5")]
    [InlineData("SELECT c FROM t WHERE @x = c AND @x - 1 > 0", "SELECT c FROM t WHERE 5 = c AND 5 - 1 > 0")]
    public void AssignmentTargetsKeepTheirName(string text, string expected)
    {
        var result = ParameterSubstitution.Apply(text, new List<PlanParameter> { Param("@x", "(5)") });

        Assert.Equal(expected, result.Text);
    }

    [Theory]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (OPTIMIZE FOR (@p = 10))",
        "SELECT c FROM t WHERE a = 5 /* OPTION (OPTIMIZE FOR (@p = 10)) */")]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (OPTIMIZE FOR (@p = 10), RECOMPILE)",
        "SELECT c FROM t WHERE a = 5 OPTION (/* OPTIMIZE FOR (@p = 10), */ RECOMPILE)")]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (RECOMPILE, OPTIMIZE FOR (@p = 10))",
        "SELECT c FROM t WHERE a = 5 OPTION (RECOMPILE/* , OPTIMIZE FOR (@p = 10) */)")]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (MAXDOP 1, OPTIMIZE FOR (@p = 10), RECOMPILE)",
        "SELECT c FROM t WHERE a = 5 OPTION (MAXDOP 1, /* OPTIMIZE FOR (@p = 10), */ RECOMPILE)")]
    [InlineData(
        "SELECT c FROM t WHERE a = @p option (optimize /* x */ for (@q UNKNOWN, @p = N'*/'));",
        "SELECT c FROM t WHERE a = 5 option (optimize /* x */ for (@q UNKNOWN/* , @p = N'* /' */));")]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (OPTIMIZE FOR (@p = 10), OPTIMIZE FOR (@p = 1))",
        "SELECT c FROM t WHERE a = 5 /* OPTION (OPTIMIZE FOR (@p = 10)/ * , OPTIMIZE FOR (@p = 1) * /) */")]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (OPTIMIZE FOR (@p = 10), OPTIMIZE FOR (@p = 1), RECOMPILE)",
        "SELECT c FROM t WHERE a = 5 OPTION (/* OPTIMIZE FOR (@p = 10), */ /* OPTIMIZE FOR (@p = 1), */ RECOMPILE)")]
    public void OptimizeForNamingAReplacedVariable_IsCommentedOut(string text, string expected)
    {
        var result = ParameterSubstitution.Apply(
            text, new List<PlanParameter> { Param("@p", "(5)"), Param("@q", "(7)") });

        Assert.Equal(expected, result.Text);
        Assert.Equal(1, result.SubstitutionCount);
    }

    [Theory]
    [InlineData("@q UNKNOWN, @p = 1", "@q UNKNOWN/* , @p = 1 */")]
    [InlineData("@p = 1, @q UNKNOWN", "/* @p = 1, */ @q UNKNOWN")]
    [InlineData("@q = 2, @p = 1, @r = N'a,b'", "@q = 2, /* @p = 1, */ @r = N'a,b'")]
    [InlineData("@p = 1, @q = 2, @P UNKNOWN", "/* @p = 1, */ @q = 2/* , @P UNKNOWN */")]
    [InlineData("@q = -2, @p = 1, @p UNKNOWN", "@q = -2/* , @p = 1, @p UNKNOWN */")]
    public void OptimizeFor_OnlyTheReplacedItemsAreCommentedOut(string items, string expected)
    {
        var result = ParameterSubstitution.Apply(
            $"SELECT c FROM t WHERE a = @p OPTION (OPTIMIZE FOR ({items}), RECOMPILE)",
            new List<PlanParameter> { Param("@p", "(5)") });

        Assert.Equal($"SELECT c FROM t WHERE a = 5 OPTION (OPTIMIZE FOR ({expected}), RECOMPILE)", result.Text);
    }

    [Theory]
    // @h is declared in the list and only the hint names it: the list goes, so the item goes.
    [InlineData("OPTIMIZE FOR (@h = 1)", "/* OPTION (OPTIMIZE FOR (@h = 1)) */")]
    [InlineData("OPTIMIZE FOR (@h UNKNOWN, @local = 1)", "OPTION (OPTIMIZE FOR (/* @h UNKNOWN, */ @local = 1))")]
    public void OptimizeForNamingADroppedParameter_IsCommentedOut(string hint, string expected)
    {
        var result = ParameterSubstitution.Apply(
            $"(@p int, @h decimal(18,2))SELECT c FROM t WHERE a = @p OPTION ({hint})",
            new List<PlanParameter> { Param("@p", "(5)") });

        Assert.Equal($"SELECT c FROM t WHERE a = 5 {expected}", result.Text);
    }

    [Theory]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (OPTIMIZE FOR (@q = 10))",
        "SELECT c FROM t WHERE a = 5 OPTION (OPTIMIZE FOR (@q = 10))")]
    [InlineData(
        "SELECT c FROM t WHERE a = @p OPTION (OPTIMIZE FOR UNKNOWN, MAXDOP (1))",
        "SELECT c FROM t WHERE a = 5 OPTION (OPTIMIZE FOR UNKNOWN, MAXDOP (1))")]
    public void OptimizeForNamingNoReplacedVariable_IsLeftAlone(string text, string expected)
    {
        var result = ParameterSubstitution.Apply(
            text, new List<PlanParameter> { Param("@p", "(5)"), Param("@q", "(7)") });

        Assert.Equal(expected, result.Text);
    }
}
