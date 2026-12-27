using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The labels under the wait stats chart are whole, inside it and apart (#962).</summary>
public class WaitStatsRibbonLabelTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    /// <summary>The first hour at or after a fixed date that the axis shows as midnight.</summary>
    private static DateTime Midnight(ServerUtcOffset server)
    {
        var hour = new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);
        while (TimeDisplayHelper.ConvertForDisplay(hour, server).Hour != 0)
            hour = hour.AddHours(1);
        return hour;
    }

    /// <summary>A ribbon of a given width over hourly buckets that start at a midnight.</summary>
    private static void WithRibbon(double width, int hours, Action<List<TextBlock>, List<double>, double> body)
    {
        var ribbon = new WaitStatsRibbonControl();
        var window = new Window { Content = ribbon, Width = width, Height = 120, FontFamily = new FontFamily(AppFont) };
        window.Show();
        try
        {
            window.UpdateLayout();
            var start = Midnight(ribbon.ServerOffset);
            ribbon.SetData(Enumerable.Range(0, hours).Select(i => new WaitCategoryTimeSlice
            {
                IntervalStartUtc = start.AddHours(i),
                WaitCategory = 1,
                WaitCategoryDesc = "CPU",
                WaitRatio = 1.0,
            }).ToList());
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var canvas = ribbon.FindControl<Canvas>("RibbonCanvas")!;
            var labels = canvas.Children.OfType<TextBlock>().ToList();
            var dayLines = canvas.Children.OfType<Line>()
                .Where(l => l.StartPoint.X == l.EndPoint.X).Select(l => l.StartPoint.X).ToList();
            body(labels, dayLines, canvas.Bounds.Width);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertInsideAndApart(List<TextBlock> labels, double width, string where)
    {
        Assert.NotEmpty(labels);
        foreach (var label in labels)
            Assert.True(label.Bounds.Left >= 0 && label.Bounds.Right <= width,
                $"{where}: '{label.Text}' at {label.Bounds} is past a chart {width} wide");

        for (var i = 1; i < labels.Count; i++)
            Assert.True(labels[i].Bounds.Left > labels[i - 1].Bounds.Right,
                $"{where}: '{labels[i - 1].Text}' and '{labels[i].Text}' touch");
    }

    /// <summary>
    /// With one bucket the average is that bucket. The stack adds the largest category first, and
    /// for these three that is a rounding step above the sum in the order they came.
    /// </summary>
    [Fact]
    public void OneBucketStillHasItsAverageLine()
    {
        HeadlessUi.Run(() =>
        {
            var ribbon = new WaitStatsRibbonControl();
            var window = new Window { Content = ribbon, Width = 500, Height = 120 };
            window.Show();
            try
            {
                window.UpdateLayout();
                var start = Midnight(ribbon.ServerOffset);
                Assert.True((0.7 + 0.4) + 0.1 > (0.1 + 0.4) + 0.7, "the values no longer show the rounding");
                ribbon.SetData(new[] { ("Lock", 0.1), ("CPU", 0.4), ("Latch", 0.7) }
                    .Select(w => new WaitCategoryTimeSlice
                    {
                        IntervalStartUtc = start,
                        WaitCategoryDesc = w.Item1,
                        WaitRatio = w.Item2,
                    }).ToList());
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var labels = ribbon.FindControl<Canvas>("RibbonCanvas")!.Children.OfType<Border>()
                    .Select(b => (b.Child as TextBlock)?.Text);
                Assert.Contains(labels, t => t != null && t.StartsWith("avg: ", StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheAverageIsNamedWithASpaceAfterItsColon()
    {
        HeadlessUi.Run(() =>
        {
            var ribbon = new WaitStatsRibbonControl();
            var window = new Window { Content = ribbon, Width = 500, Height = 120 };
            window.Show();
            try
            {
                window.UpdateLayout();
                var start = Midnight(ribbon.ServerOffset);
                ribbon.SetData(Enumerable.Range(0, 5).Select(i => new WaitCategoryTimeSlice
                {
                    IntervalStartUtc = start.AddHours(i),
                    WaitCategory = 1,
                    WaitCategoryDesc = "CPU",
                    WaitRatio = 1.0,
                }).ToList());
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var label = Assert.Single(ribbon.FindControl<Canvas>("RibbonCanvas")!.Children.OfType<Border>());
                Assert.StartsWith("avg: ", ((TextBlock)label.Child!).Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>The last day has only just started, so its line is at the right edge.</summary>
    [Theory]
    [InlineData(300)]
    [InlineData(494)]
    [InlineData(840)]
    [InlineData(1900)]
    public void DayLabelsAreInsideTheChartAndApart(double width)
    {
        HeadlessUi.Run(() =>
        {
            foreach (var days in new[] { 2, 7, 14, 30 })
            {
                WithRibbon(width, days * 24 + 2, (labels, dayLines, chartWidth) =>
                {
                    AssertInsideAndApart(labels, chartWidth, $"{days}d at {width}");

                    // With room for them all, only the last one, which the edge would cut, is left out.
                    if (width / days >= 70)
                        Assert.InRange(labels.Count, days - 1, days);

                    // Each day's name is just right of its own line.
                    foreach (var label in labels)
                    {
                        var line = dayLines.Where(x => x <= label.Bounds.Left).DefaultIfEmpty(double.NegativeInfinity).Max();
                        Assert.True(label.Bounds.Left - line < 3, $"{days}d at {width}: '{label.Text}' is not at its line");
                    }
                });
            }
        });
    }

    [Theory]
    [InlineData(200)]
    [InlineData(300)]
    [InlineData(494)]
    [InlineData(840)]
    public void HourLabelsOfARangeInOneDayAreInsideTheChartAndApart(double width)
    {
        HeadlessUi.Run(() =>
        {
            foreach (var hours in new[] { 2, 7, 13, 23 })
            {
                WithRibbon(width, hours, (labels, _, chartWidth) =>
                    AssertInsideAndApart(labels, chartWidth, $"{hours}h at {width}"));
            }
        });
    }
}
