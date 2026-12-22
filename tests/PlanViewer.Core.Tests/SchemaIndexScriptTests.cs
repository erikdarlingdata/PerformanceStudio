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
/// #957: Show Indexes said "No indexes found" for a name it could not look up, which reads as a
/// table that was found and has no index.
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
    [InlineData("SN")]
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

    /// <summary>Whether the object is there is asked only when no index came back.</summary>
    [Fact]
    public async Task IndexesThatAreFoundCostNoExtraRead()
    {
        var server = new FakeSqlServer("16.00.4000");

        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T_A]", await Script(server, Table));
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
                typeof(QuerySessionControl)
                    .GetField("_contextMenuObject", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(session, SqlObjectResolver.Resolve(sql, sql.IndexOf("#temp", StringComparison.Ordinal) + 1));

                var show = typeof(QuerySessionControl)
                    .GetMethod("ShowSchemaInfoAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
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
        SchemaQueryService.ReadIndexScriptAsync(
            query =>
            {
                DbCommand command = server.CreateCommand();
                command.CommandText = query;
                return command;
            },
            name, TestContext.Current.CancellationToken);
}
