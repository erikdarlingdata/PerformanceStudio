using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A bar of the wait ribbon stands for its Query Store interval: with a daily interval the bars are
/// days side by side, and a tooltip names the whole day.
/// </summary>
public class WaitStatsRibbonIntervalTests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static WaitCategoryTimeSlice Bucket(int hour, int minutes) => new()
    {
        IntervalStartUtc = Epoch.AddHours(hour),
        BucketMinutes = minutes,
        WaitCategory = 1,
        WaitCategoryDesc = "CPU",
        WaitRatio = 1.0,
    };

    [Fact]
    public void DailyBarsFillTheChartAndNameTheWholeDay() =>
        WithBars([Bucket(0, 1440), Bucket(24, 1440), Bucket(48, 1440)], (bars, width) =>
        {
            Assert.Equal(3, bars.Count);
            Assert.All(bars, bar => Assert.True(bar.Width > width / 3 - 3, $"a bar of {bar.Width} in {width}"));
            Assert.Contains("2026-01-02 00:00 \u2013 2026-01-03 00:00", bars[1].Tip);
        });

    [Fact]
    public void ADayWithNoWaitsLeavesTheSpaceOfADay() =>
        WithBars([Bucket(0, 1440), Bucket(24, 1440), Bucket(72, 1440)], (bars, width) =>
        {
            Assert.Equal(3, bars.Count);
            Assert.Equal(width * 3 / 4, bars[2].Left, 1);
        });

    [Fact]
    public void AnHourStaysAnHour() =>
        WithBars([Bucket(0, 15), Bucket(1, 60), Bucket(3, 60)], (bars, width) =>
        {
            Assert.Equal(width * 3 / 4, bars[2].Left, 1);
            Assert.Contains("2026-01-01 00:00 \u2013 01:00", bars[0].Tip);
        });

    /// <summary>A change to hourly cut the day short, and no hour has waits yet.</summary>
    [Fact]
    public void ADayCutShortEndsWhereItsIntervalDoes() =>
        WithBars([Bucket(0, 1440), Bucket(24, 900)], (bars, _) =>
            Assert.Contains("2026-01-02 00:00 \u2013 15:00", bars[1].Tip));

    /// <summary>Rows of one bucket that differ read as the longest, as the Overview's merge does.</summary>
    [Fact]
    public void RowsOfABucketThatDifferReadAsTheLongest()
    {
        var shorter = Bucket(24, 60);
        shorter.WaitCategory = 2;

        WithBars([Bucket(0, 1440), Bucket(24, 900), shorter], (bars, _) =>
            Assert.Contains("2026-01-02 00:00 \u2013 15:00", bars[1].Tip));
    }

    private static void WithBars(
        List<WaitCategoryTimeSlice> data, Action<List<(double Left, double Width, string Tip)>, double> body) =>
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var window = new Window { Width = 816, Height = 200 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                var ribbon = new WaitStatsRibbonControl();
                window.Content = ribbon;
                window.Show();
                window.UpdateLayout();
                ribbon.SetData(data);

                var bars = ribbon.FindControl<Canvas>("RibbonCanvas")!.Children.OfType<Rectangle>()
                    .Where(r => ToolTip.GetTip(r) is TextBlock)
                    .Select(r => (Canvas.GetLeft(r), r.Width, ((TextBlock)ToolTip.GetTip(r)!).Text ?? ""))
                    .ToList();
                body(bars, ribbon.FindControl<Border>("RibbonBorder")!.Bounds.Width);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
                window.Close();
            }
        });
}
