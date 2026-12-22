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
    [InlineData(TimeDisplayMode.Local, "Last Executed (Local)")]
    [InlineData(TimeDisplayMode.Utc, "Last Executed (UTC)")]
    [InlineData(TimeDisplayMode.Server, "Last Executed (Server)")]
    public void TheLastExecutedHeaderIsRewrittenForTheNewMode(TimeDisplayMode mode, string expected)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = mode == TimeDisplayMode.Local ? TimeDisplayMode.Utc : TimeDisplayMode.Local;
                var grid = NewGrid();
                Assert.NotEqual(expected, LastExecutedHeader(grid));

                /* What the Time Display box's handler does after it sets the mode. The handler
                   itself returns early on a control that is not in a window. */
                TimeDisplayHelper.Current = mode;
                typeof(QueryStoreGridControl)
                    .GetMethod("RefreshLastExecutedHeader", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(grid, null);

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

    [Theory]
    [InlineData(true, 1, "Last Executed (UTC) ▼")]
    [InlineData(true, 2, "Last Executed (UTC) ▲")]
    [InlineData(false, 1, "Last Executed (UTC)")]
    public void ANewModeKeepsTheSortArrow(bool sortByLastExecuted, int clicks, string expected)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Local;
                var grid = NewGrid();
                var columns = grid.FindControl<DataGrid>("ResultsGrid")!.Columns;
                var lastExecuted = columns.First(c => c.SortMemberPath == "LastExecutedLocal");
                var sorted = sortByLastExecuted ? lastExecuted : columns[columns.Count - 1];

                for (var i = 0; i < clicks; i++)
                {
                    typeof(QueryStoreGridControl)
                        .GetMethod("ResultsGrid_Sorting", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(grid, new object?[] { grid, new DataGridColumnEventArgs(sorted) });
                }

                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                typeof(QueryStoreGridControl)
                    .GetMethod("RefreshLastExecutedHeader", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(grid, null);

                Assert.Equal(expected, LastExecutedHeader(grid));
                var sortedText = ((StackPanel)sorted.Header!).Children.OfType<TextBlock>().Last().Text;
                Assert.EndsWith(clicks == 1 ? "▼" : "▲", sortedText);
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
