using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class QueryStoreOverviewControl : UserControl
{
    // ── Wait Stats Chart (stacked by database) ──────────────────────────────

    private void DrawWaitStatsChart()
    {
        WaitStatsCanvas.Children.Clear();
        if (_waitSlices.Count == 0)
        {
            var msg = new TextBlock
            {
                Text = _supportsWaitStats ? "No wait stats data" : "Wait stats not supported (SQL 2017+ required)",
                FontSize = 10,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            };
            msg[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("ForegroundMutedBrush");
            Canvas.SetLeft(msg, 10);
            Canvas.SetTop(msg, 20);
            WaitStatsCanvas.Children.Add(msg);
            return;
        }

        if (_dbColorMap.Count == 0) return; // not yet initialized by DrawBarCards

        var w = WaitStatsBorder.Bounds.Width;
        var h = WaitStatsBorder.Bounds.Height;
        if (w < 10 || h < 10) return;

        const double paddingTop = 4;
        const double paddingBottom = 16;
        var chartH = h - paddingTop - paddingBottom;
        if (chartH <= 0) return;

        // Consolidate: sum ALL wait ratios per database per hour (ignore wait category)
        var unread = _unreadMetrics.Select(u => u.Database).ToHashSet();
        var dbHourData = _waitSlices
            .Where(s => !unread.Contains(s.DatabaseName)) // left out here as they are from the cards
            .GroupBy(s => new { s.DatabaseName, s.IntervalStartUtc })
            .Select(g => (Db: g.Key.DatabaseName, Hour: g.Key.IntervalStartUtc, Total: g.Sum(x => x.WaitAmountHours),
                Minutes: g.Max(x => x.BucketMinutes)))
            .ToList();

        if (dbHourData.Count == 0) return;

        /* The bar's buckets in the range the waits were read for, so the quiet hours at its edges
           show as they do on the bar, and the steps are the bar's (#911). The waits' own hours give
           the step only when the bar has no buckets. A daily bucket can start hours before a range
           on an hourly axis: it has its rate in the range's hours, not an axis from its start. */
        var waitHours = dbHourData.Select(x => x.Hour).Distinct().ToList();
        var stepAt = OverviewTimeSlicer.StepAt;
        if (stepAt == null)
        {
            var guess = QueryStoreTimeline.BucketStep(waitHours);
            stepAt = _ => guess;
        }
        var longBefore = dbHourData
            .Where(x => OverviewTimeSlicer.StepAt != null && x.Hour < _waitRange.Start
                && QueryStoreTimeline.Coverage(x.Minutes) > stepAt(x.Hour))
            .Select(x => x.Hour);
        var axisHours = waitHours.Except(longBefore)
            .Union(OverviewTimeSlicer.BucketStartsIn(_waitRange.Start, _waitRange.End));
        var allHours = QueryStoreTimeline.FillGaps(axisHours, h => h, h => h, stepAt);
        var n = allHours.Count;
        if (n == 0) return;

        // Use the same top-N databases + Others as the bar cards
        var topDbs = _dbColorMap.Keys.ToList();

        /* A rate holds for all the time its bucket covers, so a daily database has it in every
           hour of its day where another database makes the chart hourly. The hours say what the
           ribbon says for the same database and time (#1012). */
        var hourLookup = dbHourData
            .SelectMany(x =>
            {
                // The hours are in order, so each row's are found without a walk over all of them.
                var first = allHours.BinarySearch(x.Hour);
                var end = x.Hour + QueryStoreTimeline.Coverage(x.Minutes);
                return allHours.Skip(first < 0 ? ~first : first).TakeWhile(h => h < end)
                    .Select(h => (Slot: h, Item: x));
            })
            .GroupBy(x => x.Slot, x => x.Item)
            .ToDictionary(g => g.Key, g => g.ToList());

        TimeSpan LengthAt(int i) => QueryStoreTimeline.BucketLength(
            allHours[i], i + 1 < n ? allHours[i + 1] : null, stepAt, OverviewTimeSlicer.BucketMinutesAt(allHours[i]));

        /* The largest stacked total, for the Y scale, and the average: the waits over the part of the
           selected range that the axis covers, quiet hours included, up to when they were read. A
           clock that reads earlier than the last bucket's start says nothing about it. */
        var covered = WaitRate.TimeCovered(Enumerable.Range(0, n).Select(i => (allHours[i], LengthAt(i))).ToList(),
            _waitRange.Start, _waitRange.End, _waitsReadAt);
        var start = Later(covered.Start, _waitRange.Start);
        var stop = Earlier(covered.End, _waitRange.End);
        // A long bucket can run on past the axis, so its own end needs the time of the read too.
        var readAt = _waitsReadAt > allHours[^1] ? _waitsReadAt : DateTime.MaxValue;
        double maxTotal = 0;
        double waitSeconds = 0;
        for (var i = 0; i < n; i++)
        {
            var from = Later(allHours[i], start);
            var to = Earlier(allHours[i] + LengthAt(i), stop);
            if (!hourLookup.TryGetValue(allHours[i], out var items)) continue;
            maxTotal = Math.Max(maxTotal, items.Sum(x => x.Total));
            foreach (var item in items)
            {
                /* The rate is over the bucket's full length. The waits of one that is still running
                   all belong to the time that has passed. */
                var full = QueryStoreTimeline.Coverage(item.Minutes);
                var end = Earlier(item.Hour + full, readAt);
                var shared = Earlier(to, end) - Later(from, item.Hour);
                if (shared > TimeSpan.Zero)
                    waitSeconds += item.Total * full.TotalSeconds * (shared / (end - item.Hour));
            }
        }
        var avgWait = WaitRate.Average(waitSeconds, start, stop);
        // A running bucket's own rate can be under the average, so the scale has room for both.
        maxTotal = Math.Max(maxTotal, avgWait);
        if (maxTotal <= 0) maxTotal = 1;

        var stepX = w / n;
        var barGap = Math.Min(2.0, Math.Max(0.5, stepX * 0.1));
        const double segGap = 1.0; // surface gap between stacked segments so bands stay distinct

        for (int i = 0; i < n; i++)
        {
            var hour = allHours[i];
            if (!hourLookup.TryGetValue(hour, out var items)) continue;

            // Aggregate per database
            var dbTotals = new Dictionary<string, double>();
            double othersTotal = 0;
            foreach (var item in items)
            {
                if (topDbs.Contains(item.Db))
                    dbTotals[item.Db] = dbTotals.GetValueOrDefault(item.Db) + item.Total;
                else
                    othersTotal += item.Total;
            }

            var length = LengthAt(i);
            var hourText = TimeRangeSlicerControl.BucketRangeText(hour, length, _serverOffset);
            double y = paddingTop + chartH; // bottom
            var x = i * stepX;

            // Draw stacked bars: top databases first, then others
            foreach (var db in topDbs)
            {
                var val = dbTotals.GetValueOrDefault(db);
                if (val <= 0) continue;
                var segH = (val / maxTotal) * chartH;
                y -= segH;

                /* A database whose bucket is longer than the hour here names its own time: the
                   value is its average over that. */
                var own = items.First(x => x.Db == db);
                var dbText = own.Minutes is { } minutes && QueryStoreTimeline.Coverage(minutes) > length
                    ? TimeRangeSlicerControl.BucketRangeText(own.Hour, QueryStoreTimeline.Coverage(minutes), _serverOffset)
                    : hourText;

                var color = _dbColorMap.GetValueOrDefault(db, OthersColor);
                var rect = new Rectangle
                {
                    Width = Math.Max(1, stepX - barGap),
                    Height = Math.Max(0.5, segH - segGap),
                    Fill = new SolidColorBrush(color),
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                WaitStatsCanvas.Children.Add(rect);

                ToolTip.SetTip(rect, $"{db}: {WaitRatioFormatter.Format(val)}\n{dbText}");
                ToolTip.SetShowDelay(rect, 200);
            }

            if (othersTotal > 0)
            {
                var segH = (othersTotal / maxTotal) * chartH;
                y -= segH;
                var rect = new Rectangle
                {
                    Width = Math.Max(1, stepX - barGap),
                    Height = Math.Max(0.5, segH - segGap),
                    Fill = new SolidColorBrush(OthersColor),
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                WaitStatsCanvas.Children.Add(rect);
                ToolTip.SetTip(rect, $"Others: {WaitRatioFormatter.Format(othersTotal)}\n{hourText}");
                ToolTip.SetShowDelay(rect, 200);
            }
        }

        // X-axis labels at day boundaries (midnight in the display mode)
        var labelsEnd = double.NegativeInfinity;
        foreach (var i in DayBoundaries.Indices(allHours, _serverOffset))
        {
            var xDay = i * stepX;
            var dayLine = new Line
            {
                StartPoint = new Point(xDay, paddingTop),
                EndPoint = new Point(xDay, paddingTop + chartH),
                StrokeThickness = 1,
                StrokeDashArray = [4, 4],
                Opacity = 0.3,
            };
            dayLine[!Shape.StrokeProperty] = new DynamicResourceExtension("ForegroundBrush");
            WaitStatsCanvas.Children.Add(dayLine);
            var tb = new TextBlock
            {
                Text = TimeDisplayHelper.FormatForDisplay(allHours[i], _serverOffset, "MM/dd"),
                FontSize = 8,
            };
            tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("ForegroundBrush");
            AxisLabels.Measure(WaitStatsCanvas, tb);
            AxisLabels.Place(WaitStatsCanvas, tb, xDay + 2, h - paddingBottom + 1, w, inset: 1, ref labelsEnd);
        }

        // ── Horizontal dashed average line ─────────────────────────────────
        if (avgWait > 0)
        {
            var avgY = paddingTop + chartH - (avgWait / maxTotal) * chartH;
            var avgLine = new Line
            {
                StartPoint = new Point(0, avgY),
                EndPoint = new Point(w, avgY),
                StrokeThickness = 1,
                StrokeDashArray = [6, 3],
                Opacity = 0.7,
            };
            avgLine[!Shape.StrokeProperty] = new DynamicResourceExtension("ForegroundBrush");
            WaitStatsCanvas.Children.Add(avgLine);

            var avgLabel = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#B0D0D0D0")),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1),
                Child = new TextBlock
                {
                    Text = $"avg: {WaitRatioFormatter.Format(avgWait)}",
                    FontSize = 10,
                    Foreground = Brushes.Black,
                },
            };
            Canvas.SetLeft(avgLabel, 2);
            Canvas.SetTop(avgLabel, Math.Max(0, avgY - 16));
            WaitStatsCanvas.Children.Add(avgLabel);
        }
    }

    private static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;

    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

}
