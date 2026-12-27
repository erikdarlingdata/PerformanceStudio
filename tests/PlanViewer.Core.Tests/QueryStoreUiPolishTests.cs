using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using ScottPlot.Avalonia;

namespace PlanViewer.Core.Tests;

/// <summary>What the Query Store screens show: header colours, icons and axis dates.</summary>
public class QueryStoreUiPolishTests
{
    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void NoHeaderIsGoldWhileTheGridIsGrouped(QueryStoreGroupBy mode) => WithGrid((grid, window) =>
    {
        Set(grid, "_groupByMode", mode);
        Invoke(grid, "ReorderColumnsForGroupBy");
        Settle(window);

        var labels = grid.FindControl<DataGrid>("ResultsGrid")!.Columns
            .Select(c => (c.Header as StackPanel)?.Children.OfType<TextBlock>().LastOrDefault())
            .OfType<TextBlock>()
            .ToList();
        Assert.NotEmpty(labels);
        Assert.DoesNotContain(labels, l => (l.Foreground as ISolidColorBrush)?.Color == Color.Parse("#FFD700"));
    });

    [Fact]
    public void TheGlyphOfAnActiveFilterTakesTheAccent() => WithGrid((grid, window) =>
    {
        var column = grid.FindControl<DataGrid>("ResultsGrid")!.Columns[4];
        var glyph = (TextBlock)((StackPanel)column.Header).Children.OfType<Button>().First().Content!;
        var filters = (Dictionary<string, ColumnFilterState>)Field("_activeFilters").GetValue(grid)!;
        Assert.True(grid.TryFindResource("AccentBrush", out var accent));

        filters["QueryHash"] = new ColumnFilterState { ColumnName = "QueryHash", Value = "0xAA" };
        Invoke(grid, "UpdateFilterButtonStyles");
        Settle(window);
        Assert.Same(accent, glyph.Foreground);

        filters.Clear();
        Invoke(grid, "UpdateFilterButtonStyles");
        Settle(window);
        Assert.NotSame(accent, glyph.Foreground);
    });

    [Fact]
    public void TheTimeRangeHeaderStartsWithAOneColourIcon()
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            var header = slicer.FindControl<SlicerHeaderPanel>("HeaderPanel")!;

            var icon = Assert.IsType<PathIcon>(Assert.IsType<Decorator>(header.Children[0]).Child);
            Assert.Same(AppIcons.Calendar, icon.Data);
        });
    }

    [Fact]
    public void TheErrorOfAFilterValueIsInTheErrorColour()
    {
        HeadlessUi.Run(() =>
        {
            var popup = new ColumnFilterPopup();
            var window = new Window { Content = popup, Width = 400, Height = 400 };
            window.Show();
            try
            {
                Settle(window);
                Assert.True(popup.TryFindResource("ErrorBrush", out var error));
                Assert.Same(error, popup.FindControl<TextBlock>("ValueError")!.Foreground);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(30)]
    [InlineData(100)]
    [InlineData(300)]
    public void TheHistoryAxisShowsEachDateOnce(int hours)
    {
        HeadlessUi.Run(() =>
        {
            var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                queryText: "select 1;", database: "master", serverOffset: new ServerUtcOffset());
            var rows = Enumerable.Range(0, hours + 1).Select(i => new QueryStoreHistoryRow
            {
                QueryPlanHash = "0x01",
                IntervalStartUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(i),
                CountExecutions = 10,
            }).ToList();
            Set(history, "_historyData", rows);
            Invoke(history, "UpdateChart");

            var plot = history.FindControl<AvaPlot>("HistoryChart")!.Plot;
            plot.RenderInMemory(1200, 500);
            var ticks = plot.Axes.Bottom.TickGenerator.Ticks.Where(t => t.IsMajor).ToList();
            Assert.True(ticks.Count > 1, $"{ticks.Count} ticks");

            DateTime? day = null;
            foreach (var tick in ticks)
            {
                var at = DateTime.FromOADate(tick.Position);
                var lines = tick.Label.Split('\n');
                Assert.Equal(at.Date == day ? 1 : 2, lines.Length);
                Assert.Equal(at.ToString("HH:mm", TimeDisplayHelper.Culture), lines[0]);
                day = at.Date;
            }
        });
    }

    /// <summary>Ticks closer than a minute must not print one time twice in a row.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(13)]
    public void TheHistoryAxisRepeatsNoTimeInARangeOfMinutes(int minutes)
    {
        HeadlessUi.Run(() =>
        {
            var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                queryText: "select 1;", database: "master", serverOffset: new ServerUtcOffset());
            var rows = Enumerable.Range(0, minutes + 1).Select(i => new QueryStoreHistoryRow
            {
                QueryPlanHash = "0x01",
                IntervalStartUtc = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(i),
                CountExecutions = 10,
            }).ToList();
            Set(history, "_historyData", rows);
            Invoke(history, "UpdateChart");

            var plot = history.FindControl<AvaPlot>("HistoryChart")!.Plot;
            plot.RenderInMemory(1200, 500);
            var ticks = plot.Axes.Bottom.TickGenerator.Ticks.Where(t => t.IsMajor).ToList();
            Assert.True(ticks.Count > 1, $"{ticks.Count} ticks");

            var seen = ticks.Select(t => (DateTime.FromOADate(t.Position).Date, Time: t.Label.Split('\n')[0])).ToList();
            Assert.Equal(seen.Count, seen.Distinct().Count());

            // Seconds show only where they say something.
            var onMinutes = ticks.All(t => DateTime.FromOADate(t.Position).AddMilliseconds(500).Second == 0);
            Assert.All(seen, s => Assert.Equal(onMinutes ? 5 : 8, s.Time.Length));
        });
    }

    private static void WithGrid(Action<QueryStoreGridControl, Window> body)
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(),
                new ServerUtcOffset(),
                initialDatabase: "A",
                databases: new List<string> { "A" });
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());
            var window = new Window { Content = grid, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                Settle(window);
                body(grid, window);
            }
            finally
            {
                grid.CancelFetch();
                window.Close();
            }
        });
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static FieldInfo Field(string name) =>
        typeof(QueryStoreGridControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Set(object target, string name, object? value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void Invoke(object target, string method) =>
        target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, null);

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
