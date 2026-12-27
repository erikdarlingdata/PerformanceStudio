using System;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading; // Dispatcher.UIThread.RunJobs, see HeadlessUi's class doc for why
using AvaloniaEdit;
using PlanViewer.App.Controls;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What Show Indexes answers. "No indexes found" is said only of an object that is there: a temp
/// table and a missing name get the definition script's answer, and a synonym gets the indexes of
/// the object it stands for.
/// </summary>
public class SchemaIndexScriptTests
{
    private static readonly TableName Table = new(null, "dbo", "t");

    [Fact]
    public async Task ANameThatIsNotThereIsNotSaidToHaveNoIndexes()
    {
        var server = new FakeSqlServer("16.00.4000") { NoIndexes = true, ObjectType = null };

        Assert.Equal(
            "-- dbo.t does not exist in database db, or this login cannot see it.",
            await Script(server, Table));
    }

    /// <summary>A table, and two kinds of object that cannot have an index of their own.</summary>
    [Theory]
    [InlineData("U")]
    [InlineData("P")]
    public async Task AnObjectThatIsThereAndHasNoIndexKeepsItsText(string type)
    {
        var server = new FakeSqlServer("16.00.4000") { NoIndexes = true, ObjectType = type };

        Assert.Equal("-- No indexes found on dbo.t", await Script(server, Table));
    }

    [Theory]
    [InlineData("#temp", "-- #temp is a temp table. Temp tables cannot be looked up: only the session that made one can see it.")]
    [InlineData("##temp", "-- ##temp is a global temp table. This script does not read those.")]
    public async Task ATempTableGetsTheTableDefinitionsAnswerAndNothingIsRead(string name, string expected)
    {
        var server = new FakeSqlServer("16.00.4000") { NoIndexes = true, ObjectType = null };

        Assert.Equal(expected, await Script(server, new TableName(null, null, name)));
        Assert.Empty(server.Queries);
    }

    /// <summary>A synonym has no index of its own, so its base object's are the answer (#963).</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public async Task ASynonymGetsItsBaseObjectsIndexes(string? database)
    {
        var synonym = new FakeSqlServer("16.00.4000")
        {
            NoIndexes = true,
            ObjectType = "SN",
            SynonymBase = (database, "dbo", "u"),
        };
        var baseServer = new FakeSqlServer("16.00.4000");
        (string? Database, string Name)? opened = null;

        var script = await SchemaQueryService.ReadIndexScriptAsync(
            Commands(synonym), Table, TestContext.Current.CancellationToken,
            (baseDatabase, lookupName) =>
            {
                opened = (baseDatabase, lookupName);
                return Task.FromResult(Commands(baseServer));
            });

        Assert.Equal((database, "[dbo].[u]"), opened);
        Assert.StartsWith("-- dbo.t is a synonym for [base].", script);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T_A]", script);
    }

    [Fact]
    public async Task ASynonymDroppedBetweenTheReadsSaysSo()
    {
        var synonym = new FakeSqlServer("16.00.4000") { NoIndexes = true, ObjectType = "SN", SynonymDropped = true };

        var script = await SchemaQueryService.ReadIndexScriptAsync(
            Commands(synonym), Table, TestContext.Current.CancellationToken,
            (_, _) => throw new InvalidOperationException("there is no base to open"));

        Assert.Contains("was dropped while it was being read", script);
    }

    [Fact]
    public async Task ABaseDatabaseThatCannotBeOpenedKeepsTheSynonymLine()
    {
        var synonym = new FakeSqlServer("16.00.4000")
        {
            NoIndexes = true,
            ObjectType = "SN",
            SynonymBase = ("other", "dbo", "u"),
        };

        var script = await SchemaQueryService.ReadIndexScriptAsync(
            Commands(synonym), Table, TestContext.Current.CancellationToken,
            (_, _) => Task.FromException<Func<string, DbCommand>>(new Refused("Cannot open database.\r\nLogin failed.")));

        Assert.StartsWith("-- dbo.t is a synonym for [base].", script);
        Assert.Contains("could not be opened: Cannot open database. Login failed.", script);
    }

    [Fact]
    public async Task ABaseWhoseIndexesFailToReadKeepsTheSynonymLine()
    {
        var synonym = new FakeSqlServer("16.00.4000")
        {
            NoIndexes = true,
            ObjectType = "SN",
            SynonymBase = ("other", "dbo", "u"),
        };

        var script = await SchemaQueryService.ReadIndexScriptAsync(
            Commands(synonym), Table, TestContext.Current.CancellationToken,
            (_, _) => Task.FromResult<Func<string, DbCommand>>(_ => throw new Refused("Timeout expired.")));

        Assert.StartsWith("-- dbo.t is a synonym for [base].", script);
        Assert.EndsWith("-- Its indexes are not shown, because the read failed: Timeout expired.", script);
    }

    private sealed class Refused(string message) : DbException(message);

    /// <summary>PARSENAME gives NULL for a name it cannot split, which names no server.</summary>
    [Fact]
    public async Task ABaseNameThatCannotBeReadIsNotSaidToBeOnAnotherServer()
    {
        var synonym = new FakeSqlServer("16.00.4000")
        {
            NoIndexes = true,
            ObjectType = "SN",
            SynonymBase = (null, null, null),
        };

        var script = await SchemaQueryService.ReadIndexScriptAsync(
            Commands(synonym), Table, TestContext.Current.CancellationToken,
            (_, _) => Task.FromException<Func<string, DbCommand>>(new Refused("No base is opened for this name.")));

        Assert.EndsWith("-- Its base object's name could not be read, so no indexes are shown.", script);
        Assert.DoesNotContain("another server", script);
    }

    /// <summary>With no schema, the script would go to the default schema of whoever runs it.</summary>
    [Fact]
    public async Task ANameWithNoSchemaGetsTheSchemaItsIndexesWereReadFrom()
    {
        var script = await Script(new FakeSqlServer("16.00.4000"), new TableName(null, null, "t"));

        Assert.Contains("ON [dbo].[t]", script);
        Assert.DoesNotContain("ON [t]", script);
    }

    /// <summary>Whether the object is there is asked only when no index came back.</summary>
    [Theory]
    [InlineData("dbo")]
    [InlineData(null)]
    public async Task IndexesThatAreFoundCostNoExtraRead(string? schema)
    {
        var server = new FakeSqlServer("16.00.4000");

        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T_A]", await Script(server, Table with { Schema = schema }));
        // The one that says which columns there are, and the indexes.
        Assert.Equal(2, server.Queries.Count);
    }

    /// <summary>
    /// The editor's menu item itself. No server is there, so an answer means none was asked.
    /// </summary>
    [Fact]
    public void TheEditorsShowIndexesAnswersForATempTableWithoutAServer()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                SessionHarness.PretendConnected(session);
                const string sql = "SELECT * FROM #temp;";
                // Each lookup says what was not found, so that a rename does not read as a null reference.
                var field = typeof(QuerySessionControl)
                    .GetField("_contextMenuObject", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(field != null, "QuerySessionControl has no field _contextMenuObject");
                field.SetValue(session, SqlObjectResolver.Resolve(sql, sql.IndexOf("#temp", StringComparison.Ordinal) + 1));

                var show = typeof(QuerySessionControl)
                    .GetMethod("ShowSchemaInfoAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(show != null, "QuerySessionControl has no method ShowSchemaInfoAsync");
                var kind = Enum.Parse(show.GetParameters()[0].ParameterType, "Indexes");
                var task = (Task)show.Invoke(session, [kind])!;
                Dispatcher.UIThread.RunJobs();

                Assert.True(task.IsCompleted, "the lookup went to a server");
                var editor = Assert.IsType<TextEditor>(SessionHarness.Documents(session).Last().Content);
                Assert.StartsWith("-- #temp is a temp table.", editor.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static Task<string> Script(FakeSqlServer server, TableName name) =>
        SchemaQueryService.ReadIndexScriptAsync(Commands(server), name, TestContext.Current.CancellationToken);

    private static Func<string, DbCommand> Commands(FakeSqlServer server) => query =>
    {
        DbCommand command = server.CreateCommand();
        command.CommandText = query;
        return command;
    };
}
