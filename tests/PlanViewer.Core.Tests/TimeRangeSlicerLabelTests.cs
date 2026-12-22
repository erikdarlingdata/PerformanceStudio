using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The text of the Query Store time range bar stays readable (#906): the metric's name, the time
/// and day labels, the range label and the popup's buttons.
/// </summary>
public class TimeRangeSlicerLabelTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    /// <summary>The slicer's size in the Overview when the window is 1280 x 800.</summary>
    private const double OverviewWidth = 494;
    private const double OverviewHeight = 175;

    /// <summary>The slicer's width beside the wait stats in the grid when the window is 1280 wide.</summary>
    private const double GridWidth = 840;

    private static readonly DateTime Epoch = new(2026, 11, 23, 3, 0, 0, DateTimeKind.Utc);

    private static List<QueryStoreTimeSlice> Hours(int count) =>
        Enumerable.Range(0, count).Select(i => new QueryStoreTimeSlice
        {
            IntervalStartUtc = Epoch.AddHours(i),
            TotalCpu = 100,
        }).ToList();

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>A slicer at a given size, in the app's font, with hourly buckets loaded.</summary>
    private static void WithSlicer(double width, double height, int hours, string metric,
        Action<TimeRangeSlicerControl, Window> body)
    {
        var slicer = new TimeRangeSlicerControl();
        var window = new Window { Content = slicer, Width = width, Height = height, FontFamily = new FontFamily(AppFont) };
        /* The range label asks for Cascadia Mono, which the headless font manager lacks: its stand-in
           is twice as wide. Inter is a little wider than Cascadia Mono, so a label that fits here fits. */
        slicer.FindControl<TextBlock>("RangeLabel")!.FontFamily = new FontFamily(AppFont);
        window.Show();
        try
        {
            Settle(window);
            slicer.LoadData(Hours(hours), metric);
            Settle(window);
            body(slicer, window);
        }
        finally
        {
            window.Close();
        }
    }

    private static Rect In(Visual visual, Visual parent) =>
        new(visual.TranslatePoint(default, parent)!.Value, visual.Bounds.Size);

    private static bool IsWhole(TextBlock text) =>
        !text.TextLayout.TextLines.Any(l => l.HasCollapsed)
        && text.Bounds.Width + 0.5 >= text.TextLayout.WidthIncludingTrailingWhitespace
        && text.Bounds.Height + 0.5 >= text.TextLayout.Height;

    [Theory]
    [InlineData(OverviewWidth, "cpu", "Total CPU (ms)")]
    [InlineData(OverviewWidth, "avg-physical-reads", "Avg Physical Reads")]
    [InlineData(OverviewWidth, "physical-reads", "Total Physical Reads")]
    [InlineData(GridWidth, "physical-reads", "Total Physical Reads")]
    public void TheMetricNameIsOutsideThePlotAndWhole(double width, string metric, string name)
    {
        HeadlessUi.Run(() => WithSlicer(width, OverviewHeight, 720, metric, (slicer, _) =>
        {
            var label = Assert.Single(slicer.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == name);
            var plot = In(slicer.FindControl<Border>("SlicerBorder")!, slicer);
            var bounds = In(label, slicer);

            Assert.False(bounds.Intersects(plot), $"the name at {bounds} is in the plot at {plot}");
            Assert.True(IsWhole(label), $"the name is cut: {bounds}");
            Assert.True(bounds.Left >= 0 && bounds.Right <= width, $"the name is outside the control: {bounds}");

            var buttons = In(slicer.FindControl<StackPanel>("QuickFilterPanel")!, slicer);
            Assert.False(bounds.Intersects(buttons), $"the name at {bounds} is under the buttons at {buttons}");
        }));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(OverviewWidth)]
    [InlineData(GridWidth)]
    [InlineData(1900)]
    public void TimeAndDayLabelsAreWholeInsideThePlotAndApart(double width)
    {
        HeadlessUi.Run(() =>
        {
            foreach (var hours in new[] { 6, 24, 27, 48, 7 * 24, 14 * 24, 30 * 24 })
            {
                WithSlicer(width, OverviewHeight, hours, "cpu", (slicer, window) =>
                {
                    // The whole range selected puts a handle on each edge, the most the labels have to clear.
                    slicer.FindControl<Button>("QF_720")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Settle(window);

                    var canvas = slicer.FindControl<Canvas>("SlicerCanvas")!;
                    var plotWidth = slicer.FindControl<Border>("SlicerBorder")!.Bounds.Width;
                    var labels = canvas.Children.OfType<TextBlock>().ToList();
                    var times = labels.Where(t => t.FontSize == 9).ToList();
                    var days = labels.Where(t => t.FontSize == 8).ToList();

                    Assert.NotEmpty(times);
                    Assert.Equal(TimeDisplayHelper.ConvertForDisplay(Epoch, slicer.ServerOffset).ToString("MM/dd HH:mm"), times[0].Text);
                    if (hours >= 27)
                        Assert.NotEmpty(days);

                    foreach (var label in labels)
                    {
                        Assert.True(IsWhole(label), $"{hours}h at {width}: '{label.Text}' is cut");
                        Assert.True(label.Bounds.Left >= 8 && label.Bounds.Right <= plotWidth - 8,
                            $"{hours}h at {width}: '{label.Text}' at {label.Bounds} is past a handle of a {plotWidth} plot");
                    }

                    foreach (var row in new[] { times, days })
                    {
                        for (var i = 1; i < row.Count; i++)
                        {
                            Assert.True(row[i].Bounds.Left > row[i - 1].Bounds.Right,
                                $"{hours}h at {width}: '{row[i - 1].Text}' and '{row[i].Text}' touch");
                        }
                    }
                });
            }
        });
    }

    [Theory]
    [InlineData(TimeDisplayMode.Local, "")]
    [InlineData(TimeDisplayMode.Utc, " (UTC)")]
    [InlineData(TimeDisplayMode.Server, " (Server)")]
    public void TheOverviewSizedBarShowsTheWholeRangeWithItsZone(TimeDisplayMode mode, string zone)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = mode;
                WithSlicer(OverviewWidth, OverviewHeight, 720, "cpu", (slicer, _) =>
                {
                    var label = slicer.FindControl<TextBlock>("RangeLabel")!;
                    var start = TimeDisplayHelper.ConvertForDisplay(Epoch.AddHours(720 - 24), slicer.ServerOffset);
                    var end = TimeDisplayHelper.ConvertForDisplay(Epoch.AddHours(720), slicer.ServerOffset);
                    var expected = $"{start:yyyy-MM-dd HH:mm} → {end:yyyy-MM-dd HH:mm}{zone}  (24h)";

                    Assert.Equal(expected, label.Text);
                    Assert.Equal(expected, ToolTip.GetTip(label));
                    Assert.True(IsWhole(label), $"the range label is cut at {label.Bounds}");
                    var bounds = In(label, slicer);
                    Assert.True(bounds.Left >= 0 && bounds.Right <= OverviewWidth, $"outside the control: {bounds}");

                    // The taller header still leaves the plot whole.
                    var plot = In(slicer.FindControl<Border>("SlicerBorder")!, slicer);
                    Assert.True(plot.Bottom <= OverviewHeight, $"the plot ends at {plot.Bottom}");
                });
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    [Fact]
    public void TheGridSizedBarKeepsTheHeaderOnOneLine()
    {
        HeadlessUi.Run(() => WithSlicer(GridWidth, OverviewHeight, 720, "physical-reads", (slicer, _) =>
        {
            var label = slicer.FindControl<TextBlock>("RangeLabel")!;
            var buttons = In(slicer.FindControl<StackPanel>("QuickFilterPanel")!, slicer);
            var bounds = In(label, slicer);

            Assert.True(IsWhole(label), $"the range label is cut at {bounds}");
            Assert.True(bounds.Center.Y > buttons.Top && bounds.Center.Y < buttons.Bottom,
                $"the range label at {bounds} is not on the buttons' line {buttons}");
        }));
    }

    [Fact]
    public void ThePopupButtonsShowTheirWholeTextInTheMiddle()
    {
        HeadlessUi.Run(() =>
        {
            var popup = new TimeRangeSlicerControl().FindControl<Popup>("DateTimePopup")!;
            var content = popup.Child!;
            popup.Child = null;
            var window = new Window { Content = content, Width = 600, Height = 500, FontFamily = new FontFamily(AppFont) };
            window.Show();
            try
            {
                Settle(window);
                var buttons = content.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Content is "Cancel" or "Apply").ToList();
                Assert.Equal(2, buttons.Count);

                foreach (var button in buttons)
                {
                    var text = button.GetVisualDescendants().OfType<TextBlock>().Single();
                    var bounds = In(text, button);

                    Assert.True(IsWhole(text), $"'{button.Content}' is cut: {bounds} in {button.Bounds.Size}");
                    Assert.True(bounds.Top >= 0 && bounds.Bottom <= button.Bounds.Height,
                        $"'{button.Content}' leaves the button: {bounds}");
                    Assert.True(Math.Abs(bounds.Center.X - button.Bounds.Width / 2) <= 1,
                        $"'{button.Content}' is off centre: {bounds} in {button.Bounds.Size}");
                }
            }
            finally
            {
                window.Close();
            }
        });
    }
}
