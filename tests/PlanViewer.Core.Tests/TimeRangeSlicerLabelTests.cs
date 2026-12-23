using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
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

    /// <summary>A header that lost a child says so as it loads, not as an index out of range.</summary>
    [Fact]
    public void AHeaderWithAChildMissingSaysWhichItNeeds()
    {
        HeadlessUi.Run(() =>
        {
            var header = new SlicerHeaderPanel();
            for (var i = 0; i < 4; i++)
                header.Children.Add(new TextBlock());

            var thrown = Assert.Throws<InvalidOperationException>(header.RequireChildren);

            Assert.Contains("needs 5 children", thrown.Message);
        });
    }

    /// <summary>The header measures the font it draws, so a title in a wider one is still whole.</summary>
    [Theory]
    [InlineData(OverviewWidth)]
    [InlineData(GridWidth)]
    public void ATitleInAWiderFontIsStillWhole(double width)
    {
        HeadlessUi.Run(() => WithSlicer(width, OverviewHeight, 720, "physical-reads", (slicer, window) =>
        {
            var title = slicer.FindControl<TextBlock>("ToggleLabel")!;
            title.FontSize = 18;
            Settle(window);

            Assert.True(IsWhole(title), $"the title is cut: {title.Bounds}");
        }));
    }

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
            Assert.Equal(name, ToolTip.GetTip(label));
            Assert.True(bounds.Left >= 0 && bounds.Right <= width, $"the name is outside the control: {bounds}");

            var buttons = In(slicer.FindControl<StackPanel>("QuickFilterPanel")!, slicer);
            Assert.False(bounds.Intersects(buttons), $"the name at {bounds} is under the buttons at {buttons}");
        }));
    }

    /// <summary>
    /// The Overview's bar in a 1000 x 700 window. The title has its room first: the metric's name
    /// joins the range on the second line, or is left out where it does not fit there.
    /// </summary>
    [Theory]
    [InlineData(382, "cpu", true)]
    [InlineData(382, "physical-reads", false)]
    [InlineData(340, "physical-reads", false)]
    public void ANarrowBarKeepsItsTitleWhole(double width, string metric, bool metricShown)
    {
        HeadlessUi.Run(() => WithSlicer(width, OverviewHeight, 24, metric, (slicer, _) =>
        {
            var title = slicer.FindControl<TextBlock>("ToggleLabel")!;
            Assert.True(IsWhole(title), $"the title is cut: {title.Bounds}");

            var name = slicer.FindControl<TextBlock>("MetricLabel")!;
            if (name.Bounds.Width > 0)
            {
                Assert.True(IsWhole(name), $"the name is cut: {name.Bounds}");
                Assert.True(In(name, slicer).Top >= In(title, slicer).Bottom - 0.5,
                    $"the name at {In(name, slicer)} is beside the title at {In(title, slicer)}");
                Assert.False(In(name, slicer).Intersects(In(slicer.FindControl<TextBlock>("RangeLabel")!, slicer)));
            }

            if (metricShown)
                Assert.True(name.Bounds.Width > 0, "the name is left out");
            // Left out or not, the title says it.
            Assert.Equal(name.Text, ToolTip.GetTip(title));
        }));
    }

    /// <summary>
    /// The range label's length changes during a drag. A name that was left out needs some room to
    /// spare before it comes back, so that it does not come and go under the pointer.
    /// </summary>
    [Fact]
    public void AMetricNameLeftOutDoesNotFlickerBack()
    {
        HeadlessUi.Run(() => WithSlicer(420, OverviewHeight, 24, "physical-reads", (slicer, window) =>
        {
            var name = slicer.FindControl<TextBlock>("MetricLabel")!;
            bool Shows() => name.Bounds.Width > 0;
            void SetWidth(double width)
            {
                window.Width = width;
                Settle(window);
            }

            var narrow = 420;
            while (Shows() && narrow > 300)
                SetWidth(--narrow);
            Assert.False(Shows(), "the name was never left out");
            Assert.True(narrow < 419, "the name was left out from the start");

            SetWidth(narrow + 18);
            Assert.False(Shows(), "the name came back for 18 px");

            SetWidth(narrow + 30);
            Assert.True(Shows(), "the name did not come back for 30 px");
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

                    // Each day's name is at its own line: no other line is between the two.
                    var lines = canvas.Children.OfType<Avalonia.Controls.Shapes.Line>()
                        .Where(l => l.StartPoint.X == l.EndPoint.X && l.StrokeDashArray is { Count: > 0 })
                        .Select(l => l.StartPoint.X).ToList();
                    var perDay = 24 * plotWidth / hours;
                    foreach (var day in days)
                    {
                        var line = lines.Where(x => x <= day.Bounds.Left).DefaultIfEmpty(double.NegativeInfinity).Max();
                        // The first label may be moved right, clear of the handle at the edge.
                        if (day.Bounds.Left > 9.5)
                            Assert.True(day.Bounds.Left - line < Math.Min(perDay, 3),
                                $"{hours}h at {width}: '{day.Text}' at {day.Bounds} is not at its line {line}");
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

    [Fact]
    public void TheOverviewSizedBarShowsTheWholeRangeWithItsZone()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Local;
                WithSlicer(OverviewWidth, OverviewHeight, 720, "cpu", (slicer, window) =>
                {
                    var label = slicer.FindControl<TextBlock>("RangeLabel")!;
                    foreach (var (mode, zone) in new[]
                    {
                        (TimeDisplayMode.Local, ""), (TimeDisplayMode.Utc, " (UTC)"),
                        (TimeDisplayMode.Server, " (Server)"), (TimeDisplayMode.Local, ""),
                    })
                    {
                        // A change of Time display on a loaded bar is a redraw.
                        TimeDisplayHelper.Current = mode;
                        slicer.Redraw();
                        Settle(window);

                        var start = TimeDisplayHelper.ConvertForDisplay(Epoch.AddHours(720 - 24), slicer.ServerOffset);
                        var end = TimeDisplayHelper.ConvertForDisplay(Epoch.AddHours(720), slicer.ServerOffset);
                        var expected = $"{start:yyyy-MM-dd HH:mm} → {end:yyyy-MM-dd HH:mm}{zone}  (24h)";

                        Assert.Equal(expected, label.Text);
                        Assert.Equal(expected, ToolTip.GetTip(label));
                        Assert.True(IsWhole(label), $"the range label is cut at {label.Bounds}");
                        var bounds = In(label, slicer);
                        Assert.True(bounds.Left >= 0 && bounds.Right <= OverviewWidth, $"outside the control: {bounds}");
                    }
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

    /// <summary>The Overview gives the bar about this height in a window 720 or 768 high.</summary>
    [Fact]
    public void AShortOverviewStillShowsTheTimeLabels()
    {
        const double height = 150;
        HeadlessUi.Run(() => WithSlicer(OverviewWidth, height, 720, "cpu", (slicer, _) =>
        {
            var canvas = slicer.FindControl<Canvas>("SlicerCanvas")!;
            var time = canvas.Children.OfType<TextBlock>().First(t => t.FontSize == 9);

            Assert.True(In(time, slicer).Bottom <= height, $"the time labels end at {In(time, slicer).Bottom}");
        }));
    }

    [Fact]
    public void TheHeaderTakesASecondLineOutOfThePlotAndDoesNotFlipBack()
    {
        HeadlessUi.Run(() => WithSlicer(GridWidth, OverviewHeight, 720, "cpu", (slicer, window) =>
        {
            var range = slicer.FindControl<TextBlock>("RangeLabel")!;
            var plot = slicer.FindControl<Border>("SlicerBorder")!;
            bool TwoLines() => In(range, slicer).Top > In(slicer.FindControl<StackPanel>("QuickFilterPanel")!, slicer).Bottom - 1;
            void SetWidth(double width)
            {
                window.Width = width;
                Settle(window);
            }

            Assert.False(TwoLines());
            var bottom = In(plot, slicer).Bottom;

            var narrow = GridWidth;
            while (!TwoLines() && narrow > 300)
                SetWidth(--narrow);
            Assert.True(TwoLines(), "the header never took a second line");
            Assert.Equal(bottom, In(plot, slicer).Bottom, 0.5);

            // A range label a few characters shorter leaves it there, as a drag of the selection does.
            SetWidth(narrow + 18);
            Assert.True(TwoLines(), "the header went back to one line for 18 px");

            SetWidth(narrow + 30);
            Assert.False(TwoLines());
            Assert.Equal(bottom, In(plot, slicer).Bottom, 0.5);
            Assert.Equal(120, plot.Bounds.Height, 0.5);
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
                    .Where(b => b.Content is "Cancel" or "Set Time Range").ToList();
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

    /// <summary>The dot on the peak does not reach into the row the day labels are in (#947).</summary>
    [Theory]
    [InlineData(GridWidth)]
    [InlineData(300)]
    public void ThePeakDotStaysOutOfTheDayLabelRow(double width)
    {
        HeadlessUi.Run(() => WithSlicer(width, OverviewHeight, 48, "cpu", (slicer, window) =>
        {
            var data = Hours(48);
            // The peak is the first hour of a new day: the dot sits on that day's line, beside its label.
            var peak = Enumerable.Range(1, data.Count - 1).First(i =>
                TimeDisplayHelper.ConvertForDisplay(data[i].IntervalStartUtc, slicer.ServerOffset).Date
                != TimeDisplayHelper.ConvertForDisplay(data[i - 1].IntervalStartUtc, slicer.ServerOffset).Date);
            data[peak].TotalCpu = 1000;
            slicer.LoadData(data, "cpu");
            Settle(window);
            // The whole range, so that the peak is inside the selection.
            slicer.FindControl<Button>("QF_720")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle(window);

            var canvas = slicer.FindControl<Canvas>("SlicerCanvas")!;
            var dot = In(Assert.Single(canvas.Children.OfType<Ellipse>(), e => e.Width > 10), canvas);
            var days = canvas.Children.OfType<TextBlock>().Where(t => t.FontSize == 8)
                .Select(t => In(t, canvas)).ToList();

            Assert.NotEmpty(days);
            var labelRowBottom = days.Max(d => d.Bottom);
            Assert.True(dot.Top >= labelRowBottom, $"the dot at {dot} is in the label row, which ends at {labelRowBottom}");
            // It is still the peak's dot, on the peak's bucket and in the plot.
            var bucket = canvas.Bounds.Width / data.Count;
            Assert.InRange(dot.Center.X, peak * bucket, (peak + 1) * bucket);
            Assert.True(dot.Bottom <= canvas.Bounds.Height, $"the dot at {dot} is under the plot");
        }));
    }
}
