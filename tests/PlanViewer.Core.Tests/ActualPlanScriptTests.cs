using System.Collections;
using System.Data.Common;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #829: what Run Repro and the repro script send has to run wherever the typed script runs.
/// </summary>
public class ActualPlanScriptTests
{
    private static string Plan(params (string Name, string Type, string? Value)[] parameters) =>
        $"""
         <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
           <BatchSequence><Batch><Statements>
             <StmtSimple>
               <StatementSetOptions ANSI_NULLS="true" QUOTED_IDENTIFIER="true" />
               <QueryPlan><ParameterList>
                 {string.Concat(parameters.Select(p => $"""<ColumnReference Column="{p.Name}" ParameterDataType="{p.Type}" {(p.Value == null ? "" : $"ParameterCompiledValue=\"{p.Value}\"")} />"""))}
               </ParameterList></QueryPlan>
             </StmtSimple>
           </Statements></Batch></BatchSequence>
         </ShowPlanXML>
         """;

    private static List<(SqlBatch Batch, string Script)> Scripts(string text, string plan, out string settings) =>
        ActualPlanExecutor.BuildBatchScripts(text, "db", plan, null, false, out settings);

    [Theory]
    [InlineData("DECLARE @id int = 5; SELECT * FROM dbo.T WHERE id = @id;")]
    [InlineData("DECLARE @a int = 1, @id int = CASE WHEN 1 = 1 THEN 2 END\nSELECT @a, @id")]
    [InlineData("DECLARE @t TABLE (a int, b decimal(18, 2)), @id int = 1; SELECT @id FROM @t")]
    [InlineData("DECLARE @id AS int\nSET @id = 1\nSELECT @id")]
    public void ABatchThatDeclaresItsVariablesRunsAsTyped(string text)
    {
        var plan = Plan(("@id", "int", null));

        var script = Assert.Single(Scripts(text, plan, out _)).Script;
        Assert.Equal(text, script);

        var repro = ReproScriptBuilder.BuildReproScript(text, "db", plan, null);
        Assert.DoesNotContain("sp_executesql", repro);
        Assert.DoesNotContain("@id = ?", repro);
        Assert.DoesNotContain("missing values", repro);
        Assert.DoesNotContain("without values", repro);
    }

    [Theory]
    /* Simple parameterization lists a parameter that the typed text does not have. */
    [InlineData("SELECT * INTO #t FROM dbo.T WHERE id = 1")]
    [InlineData("SET ANSI_WARNINGS OFF")]
    /* A name in a string, a comment or brackets is not a use. */
    [InlineData("SELECT '@1', [@1] FROM dbo.T -- @1\n/* @1 /* @1 */ */")]
    /* An argument name of EXEC names the procedure's parameter. */
    [InlineData("EXEC dbo.p @1 = 5")]
    [InlineData("DECLARE @rc int; EXECUTE @rc = dbo.p 2, @1 = 5")]
    [InlineData("dbo.p @1 = 5")]
    /* A module's parameters are its own. */
    [InlineData("CREATE PROCEDURE dbo.p @1 int AS SELECT @1")]
    [InlineData("CREATE OR ALTER FUNCTION dbo.f (@1 int) RETURNS int AS BEGIN RETURN @1 END")]
    public void ATextThatNeedsNoParameterHasNoWrapper(string text)
    {
        var script = Assert.Single(Scripts(text, Plan(("@1", "int", "(5)")), out _)).Script;

        Assert.Equal(text, script);
    }

    [Theory]
    [InlineData("(@id int)SELECT * FROM dbo.T WHERE id = @id")]
    [InlineData("SELECT * FROM dbo.T WHERE id = @id")]
    [InlineData("EXEC dbo.p @id = @id")]
    [InlineData("EXEC @id = dbo.p")]
    [InlineData("DECLARE @x int\nSELECT @x, @id")]
    [InlineData("SELECT 'DECLARE @id int', @id")]
    public void ATextThatUsesAnUndeclaredParameterIsWrapped(string text)
    {
        var script = Assert.Single(Scripts(text, Plan(("@id", "int", "(5)")), out _)).Script;

        Assert.StartsWith("EXECUTE sys.sp_executesql", script);
        Assert.Contains("N'@id int',", script);
        Assert.Contains("@id = 5;", script);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1;")]
    [InlineData("CREATE VIEW dbo.v AS SELECT 1 AS a;")]
    [InlineData("CREATE SCHEMA s;")]
    public void SessionSettingsAreNotInFrontOfTheFirstStatement(string text)
    {
        var scripts = Scripts(text + "\nGO\nSELECT 2", Plan(), out var settings);

        Assert.Equal(text, scripts[0].Script);
        Assert.Contains("USE [db];", settings);
        Assert.Contains("SET ANSI_NULLS ON;", settings);
        Assert.Contains("SET NOCOUNT ON;", settings);

        /* The copied script says the same with a GO. */
        var repro = ReproScriptBuilder.BuildReproScript(text, "db", Plan(), null);
        var batches = SqlBatchSplitter.Split(repro);
        Assert.Equal(2, batches.Count);
        Assert.Contains("SET NOCOUNT ON;", batches[0].Text);
        Assert.Contains(text, batches[1].Text);

        var fragment = (TSqlScript)new TSql160Parser(initialQuotedIdentifiers: true)
            .Parse(new StringReader(repro), out var errors);
        Assert.Empty(errors);
        Assert.Equal(2, fragment.Batches.Count);
    }

    /// <summary>
    /// A decimal beyond .NET's range or a CLR type throws when its value is read, so only a
    /// column that can hold plan XML may be read.
    /// </summary>
    [Fact]
    public async Task ACaptureReadsNoValueThatCannotBePlanXml()
    {
        const string plan = "<ShowPlanXML><RunTimeInformation /></ShowPlanXML>";
        using var reader = new ResultSets(
            ("decimal", null), ("test.sys.geography", null), ("test.sys.hierarchyid", null),
            ("xml", plan), ("nvarchar", "data"), ("ntext", plan));
        var captured = new List<string>();

        await ActualPlanExecutor.ReadResultSetsAsync(reader, captured, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { plan, plan }, captured);
    }

    [Fact]
    public async Task ACaptureDoesNotTakeAQuerysOwnShowplanColumnForAPlan()
    {
        const string plan = "<ShowPlanXML><RunTimeInformation /></ShowPlanXML>";
        using var reader = new ResultSets(("xml", "<ShowPlanXML own=\"1\" />"), ("xml", plan))
        {
            names = ["query_plan", ActualPlanExecutor.PlanColumnName]
        };
        var captured = new List<string>();

        await ActualPlanExecutor.ReadResultSetsAsync(reader, captured, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { plan }, captured);
    }

    /// <summary>One column and one row per result set. A null value throws when read.</summary>
    private sealed class ResultSets(params (string Type, string? Value)[] sets) : DbDataReader
    {
        /* The column names, when they are not the plan column's. */
        public string[]? names;

        private int _set;
        private bool _read;

        public override int FieldCount => 1;
        public override string GetDataTypeName(int ordinal) => sets[_set].Type;
        public override object GetValue(int ordinal) =>
            sets[_set].Value ?? throw new OverflowException("The value does not convert.");

        public override bool Read()
        {
            var first = !_read;
            _read = true;
            return first;
        }

        public override bool NextResult()
        {
            _read = false;
            return ++_set < sets.Length;
        }

        public override int Depth => 0;
        public override bool HasRows => true;
        public override bool IsClosed => false;
        public override int RecordsAffected => -1;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(0);
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetName(int ordinal) => names?[_set] ?? ActualPlanExecutor.PlanColumnName;
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override string GetString(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override bool IsDBNull(int ordinal) => throw new NotSupportedException();
    }
}
