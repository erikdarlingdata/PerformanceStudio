using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What the line for a long status does to the rest of the Query Store grid: the results keep their
/// height in a small window, and the filters and results stay where they are in a wide one.
/// </summary>
public class QueryStoreGridLongStatusTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    private static readonly string Long = string.Join(" ", Enumerable.Repeat(
        "The run was cancelled. Changes from finished batches and committed statements stay.", 12));

    [Fact]
    public void ALongStatusInASmallWindowLeavesTheResultsTheirHeight()
    {
        WithShownGrid(620, 380, (grid, window) =>
        {
            var status = grid.FindControl<TextBlock>("StatusText")!;
            var results = grid.FindControl<DataGrid>("ResultsGrid")!;
            var line = grid.FindControl<StatusLine>("LongStatus")!;
            status.Text = "";
            Settle(window);
            var before = In(results, grid);
            Assert.False(line.IsVisible);

            status.Text = Long;
            Settle(window);

            Assert.True(line.IsVisible);
            var during = In(results, grid);
            Assert.True(during.Height >= 119.5, $"the results are {during.Height} high");
            var lineTop = In(line, grid).Top;
            Assert.True(during.Bottom <= lineTop + 0.5, $"the results end at {during.Bottom}, the line starts at {lineTop}");

            status.Text = "";
            Settle(window);

            Assert.False(line.IsVisible);
            Assert.Equal(before, In(results, grid));
        });
    }

    [Fact]
    public void ALongStatusMovesNeitherTheFiltersNorTheResults()
    {
        WithShownGrid(1280, 700, (grid, window) =>
        {
            var status = grid.FindControl<TextBlock>("StatusText")!;
            var filters = grid.FindControl<Expander>("ServerFilterExpander")!.FindAncestorOfType<Border>()!;
            var moved = new List<string>();

            // At some of these widths the status has a wrap row of the toolbar to itself.
            for (var width = 1200; width <= 1700; width += 20)
            {
                window.Width = width;
                status.Text = "";
                Settle(window);
                var empty = In(filters, grid).Top;

                status.Text = Long + Long;
                Settle(window);
                Assert.False(status.IsVisible, $"the message fits at {width}");
                var hidden = In(filters, grid).Top;

                if (Math.Abs(hidden - empty) > 0.5)
                    moved.Add($"{width}: {empty} to {hidden}");
            }

            Assert.Empty(moved);
        });
    }

    private static void WithShownGrid(double width, double height, Action<QueryStoreGridControl, Window> body) =>
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(),
                new ServerUtcOffset(),
                initialDatabase: "A",
                databases: new List<string> { "A" });
            Set(grid, "_connectionString", "this is not a connection string");
            Set(grid, "_groupByMode", QueryStoreGroupBy.None);
            // The constructor posts the first fetch. Run it now, before the test's own.
            Pump();

            var window = new Window { Content = grid, Width = width, Height = height, FontFamily = new FontFamily(AppFont) };
            window.Show();
            try
            {
                // The panel opens as the settings last left it, which another test may have changed.
                grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = false;
                grid.TopPlansFetcher = (_, _) => Task.FromResult(Enumerable.Range(1, 5).Select(Plan).ToList());
                _ = (Task)typeof(QueryStoreGridControl)
                    .GetMethod("FetchPlansForRangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(grid, null)!;
                Settle(window);
                body(grid, window);
            }
            finally
            {
                grid.CancelFetch();
                window.Close();
            }
        });

    private static QueryStorePlan Plan(int id) => new()
    {
        QueryId = id,
        PlanId = id,
        QueryText = "select 1;",
        LastExecutedUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static void Set(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static Rect In(Visual visual, Visual parent) =>
        new(visual.TranslatePoint(default, parent)!.Value, visual.Bounds.Size);

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Pump();
        }
    }

    private static void Pump()
    {
        for (var i = 0; i < 20; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
