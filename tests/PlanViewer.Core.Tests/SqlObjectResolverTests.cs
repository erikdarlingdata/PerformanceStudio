using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class SqlObjectResolverTests
{
    [Fact]
    public void Resolve_InAStatementOnlySqlServer2025Accepts_FindsTheTable()
    {
        const string sql = "SELECT p.Id FROM dbo.Posts AS p WHERE REGEXP_LIKE(p.Title, 'index') AND p.Score > 1;";

        Assert.Equal("Posts", SqlObjectResolver.Resolve(sql, sql.IndexOf("dbo.Posts"))?.ObjectName);
        Assert.Contains(SqlObjectResolver.ResolveAll(sql), found => found.ObjectName == "Posts");
    }

    [Fact]
    public void Resolve_TableInSelect_ReturnsTable()
    {
        var sql = "SELECT * FROM dbo.Posts";
        //                       ^--- offset 14 = start of "dbo.Posts"
        var offset = sql.IndexOf("dbo.Posts");

        var result = SqlObjectResolver.Resolve(sql, offset);

        Assert.NotNull(result);
        Assert.Equal("dbo", result.SchemaName);
        Assert.Equal("Posts", result.ObjectName);
        Assert.Equal(SqlObjectKind.Table, result.Kind);
    }

    [Fact]
    public void Resolve_TableInJoin_ReturnsTable()
    {
        var sql = "SELECT p.Id FROM dbo.Posts AS p JOIN dbo.Users AS u ON p.OwnerUserId = u.Id";
        var offset = sql.IndexOf("dbo.Users");

        var result = SqlObjectResolver.Resolve(sql, offset);

        Assert.NotNull(result);
        Assert.Equal("Users", result.ObjectName);
        Assert.Equal(SqlObjectKind.Table, result.Kind);
    }

    [Fact]
    public void Resolve_ClickOnObjectName_ReturnsTable()
    {
        var sql = "SELECT * FROM dbo.Posts";
        // Click on "Posts" part specifically
        var offset = sql.IndexOf("Posts");

        var result = SqlObjectResolver.Resolve(sql, offset);

        Assert.NotNull(result);
        Assert.Equal("Posts", result.ObjectName);
        Assert.Equal(SqlObjectKind.Table, result.Kind);
    }

    [Fact]
    public void Resolve_UnqualifiedTable_ReturnsEmptySchema()
    {
        var sql = "SELECT * FROM Posts";
        var offset = sql.IndexOf("Posts");

        var result = SqlObjectResolver.Resolve(sql, offset);

        Assert.NotNull(result);
        Assert.Equal("", result.SchemaName);
        Assert.Equal("Posts", result.ObjectName);
    }

    [Fact]
    public void Resolve_ClickOnKeyword_ReturnsNull()
    {
        var sql = "SELECT * FROM dbo.Posts";
        var offset = sql.IndexOf("SELECT");

        var result = SqlObjectResolver.Resolve(sql, offset);

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_Procedure_ReturnsProcedure()
    {
        var sql = "EXEC dbo.sp_MyProc @param = 1";
        var offset = sql.IndexOf("dbo.sp_MyProc");

        var result = SqlObjectResolver.Resolve(sql, offset);

        Assert.NotNull(result);
        Assert.Equal("sp_MyProc", result.ObjectName);
        Assert.Equal(SqlObjectKind.Procedure, result.Kind);
    }

    [Fact]
    public void Resolve_TableValuedFunction_ReturnsFunction()
    {
        var sql = "SELECT * FROM dbo.MyFunction(1, 2)";
        var offset = sql.IndexOf("dbo.MyFunction");

        var result = SqlObjectResolver.Resolve(sql, offset);

        Assert.NotNull(result);
        Assert.Equal("MyFunction", result.ObjectName);
        Assert.Equal(SqlObjectKind.Function, result.Kind);
    }

    [Fact]
    public void ResolveAll_MultipleObjects_ReturnsAll()
    {
        var sql = @"
SELECT p.Id, u.DisplayName
FROM dbo.Posts AS p
JOIN dbo.Users AS u ON p.OwnerUserId = u.Id
WHERE p.PostTypeId = 1";

        var results = SqlObjectResolver.ResolveAll(sql);

        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r.ObjectName == "Posts");
        Assert.Contains(results, r => r.ObjectName == "Users");
    }

    [Fact]
    public void ResolveAll_DuplicateTable_ReturnsDistinct()
    {
        var sql = @"
SELECT * FROM dbo.Posts
UNION ALL
SELECT * FROM dbo.Posts";

        var results = SqlObjectResolver.ResolveAll(sql);

        Assert.Single(results);
        Assert.Equal("Posts", results[0].ObjectName);
    }

    /* The object at the last place the marker is in the text, as Schema.Object, or null. */
    [Theory]
    [InlineData("UPDATE ^o SET a = 1 FROM dbo.Orders AS o", "dbo.Orders")]
    [InlineData("DELETE ^o FROM dbo.Lines AS l JOIN dbo.Orders AS o ON o.a = l.a", "dbo.Orders")]
    [InlineData("DELETE FROM ^o FROM dbo.Orders o WHERE EXISTS (SELECT 1 FROM dbo.Other AS o)", "dbo.Orders")]
    [InlineData("UPDATE ^d SET a = 1 FROM (SELECT a FROM dbo.T) AS d", null)]
    [InlineData("UPDATE ^Orders SET a = 1", ".Orders")]
    [InlineData("WITH c AS (SELECT a FROM dbo.T) SELECT * FROM ^c", null)]
    [InlineData("WITH c AS (SELECT a FROM ^dbo.T) SELECT * FROM c", "dbo.T")]
    [InlineData("WITH c AS (SELECT 1 a), d AS (SELECT a FROM ^c) SELECT * FROM d", null)]
    [InlineData("WITH c AS (SELECT a FROM ^d), d AS (SELECT 1 a) SELECT * FROM c", ".d")]
    [InlineData("WITH c AS (SELECT 1 a) SELECT (SELECT MAX(a) FROM ^c)", null)]
    [InlineData("WITH c AS (SELECT 1 a) SELECT * FROM c; SELECT * FROM ^c", ".c")]
    [InlineData("WITH c AS (SELECT 1 a) SELECT * FROM ^dbo.c", "dbo.c")]
    [InlineData("WITH c AS (SELECT a FROM dbo.T) DELETE FROM ^c", null)]
    [InlineData("WITH c AS (SELECT a FROM dbo.T) MERGE INTO ^c AS t USING dbo.S AS s ON s.a = t.a WHEN MATCHED THEN DELETE;", null)]
    [InlineData("MERGE ^dbo.T AS t USING dbo.S AS s ON s.a = t.a WHEN MATCHED THEN DELETE;", "dbo.T")]
    [InlineData("WITH c AS (SELECT a FROM dbo.T) UPDATE ^x SET a = 1 FROM c AS x", null)]
    public void Resolve_AliasAndCteNames(string marked, string? expected)
    {
        var offset = marked.IndexOf('^');

        var found = SqlObjectResolver.Resolve(marked.Remove(offset, 1), offset);

        Assert.Equal(expected, found == null ? null : $"{found.SchemaName}.{found.ObjectName}");
    }

    [Fact]
    public void Resolve_EmptyText_ReturnsNull()
    {
        Assert.Null(SqlObjectResolver.Resolve("", 0));
        Assert.Null(SqlObjectResolver.Resolve("   ", 0));
    }

    [Fact]
    public void Resolve_InvalidOffset_ReturnsNull()
    {
        var sql = "SELECT * FROM dbo.Posts";
        Assert.Null(SqlObjectResolver.Resolve(sql, -1));
        Assert.Null(SqlObjectResolver.Resolve(sql, sql.Length));
    }

    // --- Three-part names: the database part is kept, and the lookup name leaves it out ---

    [Fact]
    public void Resolve_ThreePartTable_KeepsTheDatabase()
    {
        var sql = "SELECT * FROM OtherDb.dbo.Posts";
        var result = SqlObjectResolver.Resolve(sql, sql.IndexOf("Posts"));

        Assert.NotNull(result);
        Assert.Equal("", result.ServerName);
        Assert.Equal("OtherDb", result.DatabaseName);
        Assert.Equal("dbo", result.SchemaName);
        Assert.Equal("Posts", result.ObjectName);
        Assert.Equal(SqlObjectKind.Table, result.Kind);
        Assert.Equal("[dbo].[Posts]", result.LookupName);
        Assert.Equal("[OtherDb].[dbo].[Posts]", result.FullName);
        Assert.False(result.IsLinkedServerObject);
    }

    [Fact]
    public void Resolve_ThreePartFunctionCall_KeepsTheDatabase()
    {
        var sql = "SELECT OtherDb.dbo.MyFunction(1)";
        var result = SqlObjectResolver.Resolve(sql, sql.IndexOf("MyFunction"));

        Assert.NotNull(result);
        Assert.Equal("", result.ServerName);
        Assert.Equal("OtherDb", result.DatabaseName);
        Assert.Equal("dbo", result.SchemaName);
        Assert.Equal("MyFunction", result.ObjectName);
        Assert.Equal(SqlObjectKind.Function, result.Kind);
        Assert.False(result.IsLinkedServerObject);
    }

    [Fact]
    public void Resolve_ThreePartProcedureInExec_KeepsTheDatabase()
    {
        var sql = "EXEC OtherDb.dbo.sp_MyProc @param = 1";
        var result = SqlObjectResolver.Resolve(sql, sql.IndexOf("sp_MyProc"));

        Assert.NotNull(result);
        Assert.Equal("", result.ServerName);
        Assert.Equal("OtherDb", result.DatabaseName);
        Assert.Equal("dbo", result.SchemaName);
        Assert.Equal("sp_MyProc", result.ObjectName);
        Assert.Equal(SqlObjectKind.Procedure, result.Kind);
        Assert.Equal("[dbo].[sp_MyProc]", result.LookupName);
        Assert.False(result.IsLinkedServerObject);
    }

    // --- Four-part names are on a linked server: the server part is kept so the lookups can refuse ---

    [Fact]
    public void Resolve_FourPartTable_KeepsTheServerAndIsLinked()
    {
        var sql = "SELECT * FROM RemoteSrv.OtherDb.dbo.Posts";
        var result = SqlObjectResolver.Resolve(sql, sql.IndexOf("Posts"));

        Assert.NotNull(result);
        Assert.Equal("RemoteSrv", result.ServerName);
        Assert.Equal("OtherDb", result.DatabaseName);
        Assert.Equal("dbo", result.SchemaName);
        Assert.Equal("Posts", result.ObjectName);
        Assert.Equal("[RemoteSrv].[OtherDb].[dbo].[Posts]", result.FullName);
        Assert.True(result.IsLinkedServerObject);
    }

    [Fact]
    public void Resolve_FourPartProcedureInExec_KeepsTheServerAndIsLinked()
    {
        var sql = "EXEC RemoteSrv.OtherDb.dbo.sp_MyProc @param = 1";
        var result = SqlObjectResolver.Resolve(sql, sql.IndexOf("sp_MyProc"));

        Assert.NotNull(result);
        Assert.Equal("RemoteSrv", result.ServerName);
        Assert.Equal("OtherDb", result.DatabaseName);
        Assert.Equal(SqlObjectKind.Procedure, result.Kind);
        Assert.True(result.IsLinkedServerObject);
    }

    [Fact]
    public void Resolve_FourPartTableValuedFunction_KeepsTheServerAndIsLinked()
    {
        var sql = "SELECT * FROM RemoteSrv.OtherDb.dbo.MyFunction(1, 2)";
        var result = SqlObjectResolver.Resolve(sql, sql.IndexOf("MyFunction"));

        Assert.NotNull(result);
        Assert.Equal("RemoteSrv", result.ServerName);
        Assert.Equal(SqlObjectKind.Function, result.Kind);
        Assert.True(result.IsLinkedServerObject);
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM dbo.Posts", "COUNT")]
    [InlineData("SELECT p.Id FROM dbo.Posts AS p WHERE REGEXP_LIKE(p.Title, 'index')", "REGEXP_LIKE")]
    public void Resolve_BuiltInFunction_IsNoObject(string sql, string function)
    {
        Assert.Null(SqlObjectResolver.Resolve(sql, sql.IndexOf(function)));
    }

    [Theory]
    [InlineData("SELECT x.value('(/a)[1]', 'int') FROM dbo.Posts", "value")]
    [InlineData("SELECT p.Id FROM dbo.Posts AS p WHERE p.x.exist('/a') = 1", "exist")]
    [InlineData("SELECT p.x.query('/a') FROM dbo.Posts AS p", "query")]
    [InlineData("UPDATE dbo.Posts SET x.modify('delete /a')", "modify")]
    [InlineData("SELECT p.Id FROM dbo.Posts AS p CROSS APPLY p.x.nodes('/a') AS n(c)", "nodes")]
    public void Resolve_XmlMethodOnAColumn_IsNoObject(string sql, string method)
    {
        Assert.Null(SqlObjectResolver.Resolve(sql, sql.IndexOf(method)));
        Assert.Equal("Posts", Assert.Single(SqlObjectResolver.ResolveAll(sql)).ObjectName);
    }

    [Theory]
    [InlineData("SELECT dbo.Value(1)", "Value")]
    [InlineData("SELECT n.c FROM dbo.Nodes(1) AS n", "Nodes")]
    public void Resolve_OwnFunctionWithAnotherCase_IsStillFound(string sql, string function)
    {
        Assert.Equal(function, SqlObjectResolver.Resolve(sql, sql.IndexOf(function))?.ObjectName);
    }

    [Fact]
    public void ResolveAll_SameNameOnTwoServers_ReturnsBoth()
    {
        var sql = "SELECT * FROM OtherDb.dbo.Posts AS a, RemoteSrv.OtherDb.dbo.Posts AS b";

        var all = SqlObjectResolver.ResolveAll(sql);

        Assert.Equal(2, all.Count);
        Assert.Single(all, o => o.IsLinkedServerObject);
    }
}
