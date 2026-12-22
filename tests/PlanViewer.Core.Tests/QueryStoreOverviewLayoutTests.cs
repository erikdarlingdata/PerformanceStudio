using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// How the Overview shares its height. The metric cards are as high as the tallest one's content and
/// no higher, the states, slicer and wait chart row takes what they leave, between 170 and 360 or a
/// third of the room where that is more, and the rest stays empty at the bottom. Also the one name
/// the view goes by.
///
/// <para>The control is the whole content of its window, so the window's size is the control's.</para>
/// </summary>
public class QueryStoreOverviewLayoutTests
{
    private const double TopRowMin = 170;
    private const double TopRowMax = 360;
    private const double TopRowMargin = 20;  // Margin="10" on the row
    private const double CardsMargin = 10;   // under the cards' scroller
    private const string Tip = "Query Store across all databases";

    [Theory]
    [InlineData(1000, 700, 1)]
    [InlineData(1000, 700, 3)]
    [InlineData(1000, 700, 9)]
    [InlineData(1280, 800, 1)]
    [InlineData(1280, 800, 3)]
    [InlineData(1280, 800, 9)]
    [InlineData(1920, 1080, 1)]
    [InlineData(1920, 1080, 3)]
    [InlineData(1920, 1080, 9)]
    public void CardsAreAsHighAsTheirContentAndTheTopRowTakesWhatTheyLeave(double width, double height, int databases)
    {
        With(width, height, (overview, window) =>
        {
            Fill(overview, databases);
            Settle(window);

            var cardHeight = AssertCardsFitTheirContent(overview);
            var parts = Parts(overview);

            Assert.True(parts.Scroller.Extent.Height <= parts.Scroller.Viewport.Height + 0.5, "the cards scroll");
            Assert.True(parts.Scroller.Bounds.Bottom <= height - CardsMargin + 0.5);

            var room = height - parts.Bar.Bounds.Height - parts.Legend.DesiredSize.Height;
            var topRow = parts.TopRow.Bounds.Height + TopRowMargin;
            Assert.Equal(Math.Min(TopRowMax, room - cardHeight - CardsMargin), topRow, 2.0);

            // The slicer's plot and the wait chart both reach the bottom of that row.
            var slicer = overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!;
            var plot = slicer.FindControl<Border>("SlicerBorder")!;
            Assert.Equal(parts.TopRow.Bounds.Height, slicer.Bounds.Height, 1.0);
            Assert.Equal(slicer.Bounds.Height, Bottom(plot, slicer) + 6 + 1, 1.5);  // its margin and the edge
            var waits = overview.FindControl<Border>("WaitStatsBorder")!;
            Assert.Equal(parts.TopRow.Bounds.Height, Bottom(waits, parts.TopRow), 1.0);
        });
    }

    [Theory]
    [InlineData(1000, 700, 21)]
    [InlineData(1280, 450, 12)]
    public void CardsHigherThanTheRoomScrollInsideIt(double width, double height, int databases)
    {
        With(width, height, (overview, window) =>
        {
            Fill(overview, databases);
            Settle(window);

            AssertCardsFitTheirContent(overview);
            var parts = Parts(overview);

            Assert.True(parts.Scroller.Extent.Height > parts.Scroller.Viewport.Height + 1,
                $"extent {parts.Scroller.Extent.Height}, viewport {parts.Scroller.Viewport.Height}");
            Assert.Equal(height - CardsMargin, parts.Scroller.Bounds.Bottom, 1.0);

            var room = height - parts.Bar.Bounds.Height - parts.Legend.DesiredSize.Height;
            Assert.Equal(Math.Max(TopRowMin, room / 3), parts.TopRow.Bounds.Height + TopRowMargin, 1.5);

            // And once there is little to show again, the row above takes the height back.
            var scrolledTopRow = parts.TopRow.Bounds.Height;
            Fill(overview, 1);
            Settle(window);

            AssertCardsFitTheirContent(overview);
            Assert.Equal(parts.Scroller.Extent.Height, parts.Scroller.Viewport.Height, 0.5);
            Assert.True(parts.TopRow.Bounds.Height > scrolledTopRow + 20,
                $"{scrolledTopRow} -> {parts.TopRow.Bounds.Height}");
        });
    }

    /// <summary>Under about 54px of canvas the slicer draws nothing, and still takes drags.</summary>
    [Theory]
    [InlineData(640, 480)]
    [InlineData(640, 360)]
    public void TheSlicerIsStillDrawnInAShortWindow(double width, double height)
    {
        With(width, height, (overview, window) =>
        {
            Load(overview, window, databases: 12);

            var slicer = overview.FindControl<TimeRangeSlicerControl>("OverviewTimeSlicer")!;
            var canvas = slicer.FindControl<Canvas>("SlicerCanvas")!;
            Assert.True(canvas.Children.Count > 0, $"nothing drawn on a canvas {canvas.Bounds.Height} high");

            var parts = Parts(overview);
            Assert.Equal(TopRowMin, parts.TopRow.Bounds.Height + TopRowMargin, 1.5);
            Assert.True(parts.Scroller.Extent.Height > parts.Scroller.Viewport.Height + 1, "the cards do not scroll");
        });
    }

    [Fact]
    public void ATallWindowGivesTheTopRowAThirdOfTheRoom()
    {
        With(1000, 1400, (overview, window) =>
        {
            Fill(overview, 3);
            Settle(window);

            var parts = Parts(overview);
            var room = 1400 - parts.Bar.Bounds.Height - parts.Legend.DesiredSize.Height;
            Assert.True(room / 3 > TopRowMax);
            Assert.Equal(room / 3, parts.TopRow.Bounds.Height + TopRowMargin, 1.5);
        });
    }

    /// <summary>The cards have their height before they have their bars, so nothing jumps.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(12)]
    public void TheTopRowDoesNotMoveWhenTheMetricsArrive(int databases)
    {
        With(1000, 500, (overview, window) =>
        {
            var parts = Parts(overview);
            var atFirst = parts.TopRow.Bounds.Height;

            overview.ApplyStates(States(databases));
            Settle(window);
            var waiting = parts.TopRow.Bounds.Height;

            overview.ApplyMetrics(Metrics(databases));
            Settle(window);
            var loaded = parts.TopRow.Bounds.Height;

            Assert.Equal(loaded, waiting, 8.0);
            // Before the states name the databases, a full set is assumed.
            if (databases > 5)
                Assert.Equal(loaded, atFirst, 8.0);
        }, topN: 5);
    }

    /// <summary>More databases arrive without the window moving: the cards take the room there is.</summary>
    [Fact]
    public void CardsThatGrowOrShrinkAreGivenTheirNewHeight()
    {
        With(1280, 800, (overview, window) =>
        {
            var heights = new List<double>();
            foreach (var databases in new[] { 1, 12, 2 })
            {
                Fill(overview, databases);
                Settle(window);

                heights.Add(AssertCardsFitTheirContent(overview));
                var scroller = Parts(overview).Scroller;
                Assert.Equal(scroller.Extent.Height, scroller.Viewport.Height, 0.5);
            }

            Assert.True(heights[1] > heights[0] && heights[1] > heights[2], string.Join(", ", heights));
        });
    }

    [Fact]
    public void TheWaitChartIsDrawnAgainWhenTheCardsChangeItsHeight()
    {
        With(1000, 700, (overview, window) =>
        {
            Load(overview, window, databases: 1);

            var waits = overview.FindControl<Border>("WaitStatsBorder")!;
            var before = waits.Bounds.Height;
            AssertBarStandsOnTheAxis(overview, waits);

            overview.ApplyMetrics(Metrics(21));
            Settle(window);

            Assert.True(waits.Bounds.Height < before - 50, $"{before} -> {waits.Bounds.Height}");
            AssertBarStandsOnTheAxis(overview, waits);
        });
    }

    [Fact]
    public void TheToolbarButtonAndTheViewSegmentGoByOneName()
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            var button = session.FindControl<Button>("QueryStoreOverviewButton")!;
            var segment = session.FindControl<RadioButton>("OverviewViewSegment")!;

            Assert.Equal("Overview", ((Control)button.Content!).GetLogicalDescendants().OfType<TextBlock>().Single().Text);
            Assert.Equal("Overview", segment.Content);
            Assert.Equal(Tip, ToolTip.GetTip(button));
            Assert.Equal(Tip, ToolTip.GetTip(segment));
        });
    }

    [Fact]
    public void SettingsHeadsTheOverviewsOptionsWithItsName()
    {
        HeadlessUi.Run(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            window.Show();
            Dispatcher.UIThread.RunJobs();

            try
            {
                var detail = window.FindControl<ContentControl>("DetailPanel")!;
                var texts = ((Control)detail.Content!).GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.Contains("Query Store Overview", texts);
                Assert.DoesNotContain("Multi QS Overview", texts);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ── Harness ─────────────────────────────────────────────────────────────

    /// <summary>A whole load, from fetches that answer at once.</summary>
    private static void Load(QueryStoreOverviewControl overview, Window window, int databases)
    {
        var epoch = DateTime.UtcNow.Date.AddDays(-1);
        var none = new List<(string Database, string Error)>();
        overview.FetchStates = _ => Task.FromResult(States(databases));
        overview.FetchTimeSlices = (_, _) => Task.FromResult((Enumerable.Range(0, 48)
            .Select(h => new DatabaseTimeSlice { DatabaseName = Name(0), IntervalStartUtc = epoch.AddHours(h - 24), TotalCpu = 100 })
            .ToList(), none));
        overview.FetchMetrics = (_, _, _, _) => Task.FromResult((Metrics(databases), none));
        overview.FetchWaits = (_, start, _, _) => Task.FromResult((new List<DatabaseWaitAmountTimeSlice>
            { new() { DatabaseName = Name(0), IntervalStartUtc = start.Date.AddHours(start.Hour + 1), WaitAmountHours = 1 } }, none));

        var load = overview.LoadAsync();
        for (var i = 0; i < 200 && !load.IsCompleted; i++)
            Dispatcher.UIThread.RunJobs();
        Assert.True(load.IsCompleted, "the dispatcher ran out of work first");
        Settle(window);
    }

    private static void With(double width, double height, Action<QueryStoreOverviewControl, Window> body,
        int topN = 20)
    {
        HeadlessUi.Run(() =>
        {
            var overview = new QueryStoreOverviewControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new InMemoryCredentialService(), new ServerUtcOffset(), topN: topN);
            var window = new Window { Content = overview, Width = width, Height = height };
            try
            {
                window.Show();
                Settle(window);
                body(overview, window);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static string Name(int i) => $"database{i:00}";

    private static List<DatabaseQueryStoreState> States(int count) => Enumerable.Range(0, count)
        .Select(i => new DatabaseQueryStoreState { DatabaseName = Name(i), State = QueryStoreState.ReadWrite })
        .ToList();

    private static List<DatabaseMetrics> Metrics(int count) => Enumerable.Range(0, count)
        .Select(i => new DatabaseMetrics
        {
            DatabaseName = Name(i),
            TotalCpu = 1000 - i,
            TotalDuration = 1000,
            TotalExecutions = 10,
            TotalReads = 100,
            TotalWrites = 100,
            TotalPhysicalReads = 100,
            TotalMemory = 100,
        }).ToList();

    private static void Fill(QueryStoreOverviewControl overview, int databases)
    {
        overview.ApplyStates(States(databases));
        overview.ApplyMetrics(Metrics(databases));
    }

    /// <summary>Every card is as high as the one with the most in it, from the top of the row.</summary>
    private static double AssertCardsFitTheirContent(QueryStoreOverviewControl overview)
    {
        var cards = overview.FindControl<Grid>("MetricsGrid")!.Children.OfType<Border>().ToList();
        var tallest = cards.Max(c => c.Child!.DesiredSize.Height + c.Padding.Top + c.Padding.Bottom);

        Assert.All(cards, card =>
        {
            Assert.Equal(0, card.Bounds.Top);
            Assert.Equal(tallest, card.Bounds.Height, 1.0);
        });
        return tallest;
    }

    private static (Control Bar, Control TopRow, Control Legend, ScrollViewer Scroller) Parts(
        QueryStoreOverviewControl overview)
    {
        var rows = (Panel)overview.Content!;
        return (rows.Children[0], rows.Children[1], rows.Children[2], (ScrollViewer)rows.Children[3]);
    }

    private static double Bottom(Visual child, Visual ancestor) =>
        child.TranslatePoint(new Point(0, child.Bounds.Height), ancestor)!.Value.Y;

    /// <summary>The chart leaves 16 under its bars for the day labels, and a bar 1 over the axis.</summary>
    private static void AssertBarStandsOnTheAxis(QueryStoreOverviewControl overview, Border waits)
    {
        var bars = overview.FindControl<Canvas>("WaitStatsCanvas")!.Children.OfType<Rectangle>().ToList();
        Assert.NotEmpty(bars);
        Assert.Equal(waits.Bounds.Height - 17, bars.Max(b => Canvas.GetTop(b) + b.Height), 1.0);
    }
}
