using Microsoft.Data.SqlClient;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The schema lookups (Show Indexes, Show Table Definition, Show Object Definition) read catalog
/// views, which belong to the database the connection is in. So an object in another database has
/// to be looked up on a connection to that database, with a quoted two-part name: a three-part
/// OBJECT_ID would find the object's id and then match nothing in the wrong database's views.
/// </summary>
public class SchemaLookupTargetTests
{
    private const string Toolbar =
        "Server=tcp:127.0.0.1,1;Initial Catalog=CurrentDb;Integrated Security=True;TrustServerCertificate=True";

    [Fact]
    public void ALookupForAnotherDatabaseOpensAConnectionToThatDatabase()
    {
        var target = SchemaQueryService.ConnectionStringFor(Toolbar, "OtherDb");

        var builder = new SqlConnectionStringBuilder(target);
        Assert.Equal("OtherDb", builder.InitialCatalog);
        // Nothing else about the connection moves.
        Assert.Equal("tcp:127.0.0.1,1", builder.DataSource);
        Assert.True(builder.IntegratedSecurity);
        Assert.True(builder.TrustServerCertificate);
    }

    [Fact]
    public void ALookupWithNoDatabaseOrTheConnectionsOwnKeepsTheConnectionString()
    {
        Assert.Equal(Toolbar, SchemaQueryService.ConnectionStringFor(Toolbar, null));
        Assert.Equal(Toolbar, SchemaQueryService.ConnectionStringFor(Toolbar, ""));
        Assert.Equal(Toolbar, SchemaQueryService.ConnectionStringFor(Toolbar, "currentdb"));
    }

    [Fact]
    public void EachNamePartIsQuotedAndABracketInAPartIsDoubled()
    {
        Assert.Equal("[dbo].[Orders]", SchemaQueryService.LookupName("dbo", "Orders"));
        Assert.Equal("[Orders]", SchemaQueryService.LookupName("", "Orders"));
        Assert.Equal("[my schema].[Order.Lines]", SchemaQueryService.LookupName("my schema", "Order.Lines"));
        Assert.Equal("[dbo].[a]]b]", SchemaQueryService.LookupName("dbo", "a]b"));
    }

    /// <summary>
    /// The plan parser keeps the schema and a <c>schema.table</c> string; either can hold a dot, so
    /// the schema is cut off by its length rather than by splitting at a dot.
    /// </summary>
    [Fact]
    public void ThePlansSchemaTableTextBecomesTwoQuotedParts()
    {
        Assert.Equal("[dbo].[Orders]", SchemaQueryService.LookupNameFromPlan("dbo", "dbo.Orders"));
        Assert.Equal("[dbo].[Order.Lines]", SchemaQueryService.LookupNameFromPlan("dbo", "dbo.Order.Lines"));
        Assert.Equal("[a.b].[c]", SchemaQueryService.LookupNameFromPlan("a.b", "a.b.c"));
        Assert.Equal("[Orders]", SchemaQueryService.LookupNameFromPlan(null, "Orders"));
    }

    [Fact]
    public void AThreePartNameInEditorTextLooksUpInItsOwnDatabase()
    {
        const string sql = "SELECT * FROM OtherDb.dbo.Orders AS o;";
        var found = SqlObjectResolver.Resolve(sql, sql.IndexOf("Orders"));

        Assert.NotNull(found);
        Assert.Equal("OtherDb", found!.DatabaseName);
        // What the lookup is given, and where it runs.
        Assert.Equal("[dbo].[Orders]", found.LookupName);
        Assert.Equal("OtherDb",
            new SqlConnectionStringBuilder(SchemaQueryService.ConnectionStringFor(Toolbar, found.DatabaseName)).InitialCatalog);
        // What the menu header shows.
        Assert.Equal("[OtherDb].[dbo].[Orders]", found.FullName);
    }

    [Fact]
    public void ANameWithADotInItStaysOnePart()
    {
        const string sql = "SELECT * FROM dbo.[Order.Lines];";
        var found = SqlObjectResolver.Resolve(sql, sql.IndexOf("Order"));

        Assert.NotNull(found);
        Assert.Equal("", found!.DatabaseName);
        Assert.Equal("Order.Lines", found.ObjectName);
        Assert.Equal("[dbo].[Order.Lines]", found.LookupName);
        Assert.Equal("[dbo].[Order.Lines]", found.FullName);
    }

    [Fact]
    public void AFunctionCallInAnotherDatabaseCarriesItsDatabase()
    {
        const string sql = "SELECT OtherDb.dbo.MyFunction(1);";
        var found = SqlObjectResolver.Resolve(sql, sql.IndexOf("MyFunction"));

        Assert.NotNull(found);
        Assert.Equal("OtherDb", found!.DatabaseName);
        Assert.Equal("dbo", found.SchemaName);
        Assert.Equal("[dbo].[MyFunction]", found.LookupName);
    }
}
