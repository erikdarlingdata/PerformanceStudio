using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>A schema lookup reads the database of the last USE before the name (#1056).</summary>
public class SchemaLookupUseTests
{
    /* The caret is on the last "Orders" of the script. */
    private static ResolvedSqlObject Lookup(string script)
    {
        var found = SqlObjectResolver.Resolve(script, script.LastIndexOf("Orders", StringComparison.Ordinal));
        Assert.NotNull(found);
        return found;
    }

    [Theory]
    [InlineData("USE Reporting;\nGO\nSELECT * FROM dbo.Orders;", "Reporting")]
    [InlineData("use Reporting SELECT * FROM dbo.Orders;", "Reporting")]
    [InlineData("SELECT 1 USE Reporting; SELECT * FROM dbo.Orders;", "Reporting")]
    [InlineData("USE /* x */ [My]] DB];\nGO\nSELECT * FROM dbo.Orders;", "My] DB")]
    [InlineData("USE \"My DB\";\nGO\nSELECT * FROM dbo.Orders;", "My DB")]
    [InlineData("USE A;\nGO\nUSE B;\nGO\nSELECT * FROM dbo.Orders;", "B")]
    [InlineData("IF 1 = 1 USE Reporting;\nSELECT * FROM dbo.Orders;", "Reporting")]
    [InlineData("USE A;\nGO\nEXEC dbo.Orders;", "A")]
    /* These name no database for the lookup. */
    [InlineData("SELECT * FROM dbo.Orders;", "")]
    [InlineData("-- USE A\nSELECT * FROM dbo.Orders;", "")]
    [InlineData("/* USE A; */ SELECT * FROM dbo.Orders;", "")]
    [InlineData("EXEC ('USE A;'); SELECT * FROM dbo.Orders;", "")]
    [InlineData("SELECT 1 AS [USE A]; SELECT * FROM dbo.Orders;", "")]
    [InlineData("SELECT 1 OPTION (USE HINT ('FORCE_LEGACY_CARDINALITY_ESTIMATION')); SELECT * FROM dbo.Orders;", "")]
    [InlineData("SELECT 1 OPTION (RECOMPILE, USE PLAN N'x'); SELECT * FROM dbo.Orders;", "")]
    /* A GO 0 block never runs. */
    [InlineData("USE A;\nGO\nUSE B;\nGO 0\nSELECT 1;\nGO\nSELECT * FROM dbo.Orders;", "A")]
    [InlineData("USE A;\nGO\nUSE B;\nSELECT * FROM dbo.Orders;\nGO 0", "B")]
    public void TheLastUseBeforeTheNameGivesTheDatabase(string script, string database)
    {
        Assert.Equal(database, Lookup(script).DatabaseName);
    }

    [Fact]
    public void AUseAfterTheNameDoesNotCount()
    {
        const string script = "SELECT * FROM dbo.Orders;\nUSE Reporting;";

        Assert.Equal("", Lookup(script).DatabaseName);
    }

    [Fact]
    public void ANameWithItsOwnDatabaseOrServerWins()
    {
        Assert.Equal("Sales", Lookup("USE Reporting;\nGO\nSELECT * FROM Sales.dbo.Orders;").DatabaseName);

        var linked = Lookup("USE Reporting;\nGO\nSELECT * FROM Srv...Orders;");
        Assert.Equal("", linked.DatabaseName);
        Assert.True(linked.IsLinkedServerObject);
    }

    [Fact]
    public void ATempTableDoesNotFollowUse()
    {
        const string script = "USE Reporting;\nGO\nSELECT * FROM #Orders;";

        Assert.Equal("[#Orders]", SqlObjectResolver.Resolve(script, script.IndexOf('#'))!.FullName);
    }

    [Fact]
    public void TheShownNameHasTheDatabase()
    {
        Assert.Equal("[Reporting].[dbo].[Orders]", Lookup("USE Reporting;\nGO\nSELECT * FROM dbo.Orders;").FullName);
        Assert.Equal("[Reporting]..[Orders]", Lookup("USE Reporting;\nGO\nSELECT * FROM Orders;").FullName);
    }
}
