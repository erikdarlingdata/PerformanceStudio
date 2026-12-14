using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Query Store grid's "Last Executed" header names the zone its cells are shown in. It said
/// "(Local)" whatever the Time Display box was set to, so UTC and server times sat under a header
/// that called them local.
/// </summary>
public class QueryStoreGridTimeHeaderTests
{
    [Theory]
    [InlineData("Local", "Last Executed (Local)")]
    [InlineData("Utc", "Last Executed (UTC)")]
    [InlineData("Server", "Last Executed (Server)")]
    public void TheLastExecutedHeaderFollowsTheTimeDisplayBox(string tag, string expected)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Local;
                var grid = NewGrid();
                Assert.Equal("Last Executed (Local)", LastExecutedHeader(grid));

                /* Away from the wanted item first, so choosing it is always a change the box reports. */
                var box = grid.FindControl<ComboBox>("TimeDisplayBox")!;
                var items = box.Items.OfType<ComboBoxItem>().ToList();
                box.SelectedItem = items.First(i => (string?)i.Tag != tag);
                box.SelectedItem = items.First(i => (string?)i.Tag == tag);

                Assert.Equal(expected, LastExecutedHeader(grid));

                var labels = (Dictionary<string, string>)typeof(QueryStoreGridControl)
                    .GetField("_columnLabels", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(grid)!;
                Assert.Equal(expected, labels["LastExecuted"]);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    [Fact]
    public void AGridOpenedWhileTheModeIsUtcSaysUtcFromTheStart()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                Assert.Equal("Last Executed (UTC)", LastExecutedHeader(NewGrid()));
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    private static string? LastExecutedHeader(QueryStoreGridControl grid)
    {
        var column = grid.FindControl<DataGrid>("ResultsGrid")!.Columns
            .First(c => c.SortMemberPath == "LastExecutedLocal");
        return (column.Header as StackPanel)?.Children.OfType<TextBlock>().LastOrDefault()?.Text;
    }

    private static QueryStoreGridControl NewGrid() =>
        new(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "master",
            databases: new List<string> { "master" });

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
