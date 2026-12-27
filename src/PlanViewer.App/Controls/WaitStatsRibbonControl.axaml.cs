using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

/// <summary>
/// Stacked ribbon chart showing wait stats over time (X = buckets, an hour or a day each, Y = wait seconds per second).
/// Top 3 categories get distinct colors; the rest go into "Others".
/// </summary>
public partial class WaitStatsRibbonControl : UserControl
{
    private List<WaitCategoryTimeSlice> _data = new();
    private IReadOnlyList<(DateTime Start, TimeSpan Length)> _buckets = [];

    /// <summary>The time the average is over, or null for that of the whole axis.</summary>
    private (DateTime Start, DateTime End)? _covered;

    private string? _highlightCategory;

    /// <summary>The categories with the most wait over the whole ribbon, largest first. The rest are its "Others".</summary>
    internal IReadOnlyList<string> TopCategories { get; private set; } = [];

    /// <summary>
    /// The offset holder of the connection whose data this ribbon shows (E5). Assigned by the
    /// owner right after InitializeComponent. A ribbon nobody assigns keeps a holder of its own at
    /// zero, which reads as UTC in Server mode.
    /// </summary>
    public ServerUtcOffset ServerOffset { get; set; } = new();

    public event EventHandler<string>? CategoryClicked;
    public event EventHandler<string>? CategoryDoubleClicked;

    private const double PaddingTop = 14; // extra room for average label
    private const double PaddingBottom = 16;

    public WaitStatsRibbonControl()
    {
        InitializeComponent();
        RibbonBorder.SizeChanged += (_, _) => Redraw();
    }

    /// <param name="buckets">The buckets of the selected range, the quiet ones too. Without them the
    /// axis runs from the first bucket with waits to the last.</param>
    /// <param name="covered">The time the average is over, the same as the bar's: see
    /// <see cref="WaitRate.TimeCovered"/>. Without it that is the whole axis.</param>
    public void SetData(List<WaitCategoryTimeSlice> data,
        IReadOnlyList<(DateTime Start, TimeSpan Length)>? buckets = null, (DateTime Start, DateTime End)? covered = null)
    {
        _data = data;
        _buckets = buckets ?? [];
        _covered = covered;
        TopCategories = data
            .GroupBy(d => d.WaitCategoryDesc)
            .Select(g => (Cat: g.Key, Total: g.Sum(SecondsOf)))
            .OrderByDescending(x => x.Total)
            .Take(3)
            .Select(x => x.Cat)
            .ToList();
        Redraw();
    }

    public void SetHighlight(string? category)
    {
        _highlightCategory = category;
        Redraw();
    }

    /// <summary>The buckets on the axis, in time order: those of the range, and any other with waits.</summary>
    private List<(DateTime Start, TimeSpan Length)> Timeline(
        Dictionary<DateTime, List<WaitCategoryTimeSlice>> bucketLookup)
    {
        int? MinutesOf(DateTime start) =>
            bucketLookup.TryGetValue(start, out var items) ? items.Max(s => s.BucketMinutes) : null;

        // The quiet buckets between two with data are on it too
        var stepAt = QueryStoreTimeline.StepAt([bucketLookup.Keys.Select(t => (t, MinutesOf(t)))]);
        var starts = QueryStoreTimeline.FillGaps(bucketLookup.Keys, t => t, t => t, stepAt, MinutesOf);
        var filled = starts.Select((start, i) => (Start: start, Length: QueryStoreTimeline.BucketLength(
            start, i + 1 < starts.Count ? starts[i + 1] : null, stepAt, MinutesOf(start))));

        return _buckets.Count == 0
            ? filled.ToList()
            : _buckets.UnionBy(filled.Where(b => bucketLookup.ContainsKey(b.Start)), b => b.Start)
                .OrderBy(b => b.Start).ToList();
    }

    /// <summary>The wait time behind a slice: its rate over the length of its bucket.</summary>
    private static double SecondsOf(WaitCategoryTimeSlice slice) =>
        slice.WaitRatio * QueryStoreTimeline.Coverage(slice.BucketMinutes).TotalSeconds;

    /// <summary>The average over the time covered.</summary>
    private double AverageRate(List<(DateTime Start, TimeSpan Length)> timeline)
    {
        var (start, end) = _covered ?? (timeline[0].Start, timeline[^1].Start + timeline[^1].Length);
        return WaitRate.Average(_data.Sum(SecondsOf), start, end);
    }

    internal void Redraw()
    {
        RibbonCanvas.Children.Clear();
        if (_data.Count == 0) return;

        var w = RibbonBorder.Bounds.Width;
        var h = RibbonBorder.Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var chartH = h - PaddingTop - PaddingBottom;
        if (chartH <= 0) return;

        var top3 = new HashSet<string>(TopCategories);

        // Group by bucket into a lookup
        var bucketLookup = _data
            .GroupBy(d => d.IntervalStartUtc)
            .ToDictionary(g => g.Key, g => g.ToList());

        if (bucketLookup.Count == 0) return;

        var timeline = Timeline(bucketLookup);
        var allStarts = timeline.Select(b => b.Start).ToList();

        var n = allStarts.Count;
        if (n == 0) return;
        var barGap = Math.Min(2.0, Math.Max(0.5, w / n * 0.1));
        var stepX = w / n;

        // Compute max total per bucket for Y scaling (only buckets with data)
        var avgWait = AverageRate(timeline);
        /* The average can be above every bar: an open bucket's bar is over its full length. */
        var maxTotal = Math.Max(avgWait, bucketLookup.Values.Max(b => b.Sum(x => x.WaitRatio)));
        if (maxTotal <= 0) maxTotal = 1;

        // Build ordered category list: top3 first, then "Others"
        var orderedCats = new List<string>(TopCategories) { "Others" };

        // ── Vertical dashed lines at day boundaries (midnight in the display mode) ──
        // Collected once and shared with the labels below, so a line and its date cannot disagree.
        var dayIndices = DayBoundaries.Indices(allStarts, ServerOffset);
        var dashBrush = TryFindBrush("SlicerLabelBrush", new SolidColorBrush(Color.Parse("#E4E6EB")));
        foreach (var i in dayIndices)
        {
            var lineX = i * stepX;
            var line = new Line
            {
                StartPoint = new Point(lineX, PaddingTop),
                EndPoint = new Point(lineX, PaddingTop + chartH),
                Stroke = dashBrush,
                StrokeThickness = 1,
                StrokeDashArray = [4, 4],
                Opacity = 0.5,
            };
            RibbonCanvas.Children.Add(line);
        }

        // ── Stacked bars ───────────────────────────────────────────────────
        for (int i = 0; i < n; i++)
        {
            var start = allStarts[i];
            var x = i * stepX;

            // Skip drawing if no data for this bucket (gap in timeline)
            if (!bucketLookup.TryGetValue(start, out var bucketItems))
                continue;

            var length = timeline[i].Length;

            double y = PaddingTop + chartH; // bottom

            // Aggregate into top3 + Others per bucket
            var catValues = new Dictionary<string, double>();
            foreach (var cat in orderedCats)
                catValues[cat] = 0;

            foreach (var s in bucketItems)
            {
                if (top3.Contains(s.WaitCategoryDesc))
                    catValues[s.WaitCategoryDesc] += s.WaitRatio;
                else
                    catValues["Others"] += s.WaitRatio;
            }

            // Draw stacked from bottom
            foreach (var cat in orderedCats)
            {
                var ratio = catValues[cat];
                if (ratio <= 0) continue;

                var segH = (ratio / maxTotal) * chartH;
                y -= segH;

                var brush = ResolveBrush(cat, cat != "Others");
                var opacity = (_highlightCategory != null && cat != _highlightCategory) ? 0.25 : 1.0;

                var rect = new Rectangle
                {
                    Width = Math.Max(1, stepX - barGap),
                    Height = Math.Max(0.5, segH),
                    Fill = brush,
                    Opacity = opacity,
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                RibbonCanvas.Children.Add(rect);

                var tipBlock = new TextBlock
                {
                    Text = $"{cat}: {WaitRatioFormatter.Format(ratio)}\n{TimeRangeSlicerControl.BucketRangeText(start, length, ServerOffset)}",
                    FontSize = 13,
                    Padding = new Thickness(6, 4),
                };
                ToolTip.SetTip(rect, tipBlock);
                ToolTip.SetVerticalOffset(rect, 12);
                ToolTip.SetShowDelay(rect, 200);

                var capturedCat = cat;
                rect.PointerPressed += (_, pe) =>
                {
                    if (pe.ClickCount == 2)
                        CategoryDoubleClicked?.Invoke(this, capturedCat);
                    else
                        CategoryClicked?.Invoke(this, capturedCat);
                    pe.Handled = true;
                };
            }
        }

        // ── Horizontal dashed average line ─────────────────────────────────
        if (avgWait > 0)
        {
            var avgY = PaddingTop + chartH - (avgWait / maxTotal) * chartH;
            var avgLine = new Line
            {
                StartPoint = new Point(0, avgY),
                EndPoint = new Point(w, avgY),
                Stroke = dashBrush,
                StrokeThickness = 1,
                StrokeDashArray = [6, 3],
                Opacity = 0.7,
            };
            RibbonCanvas.Children.Add(avgLine);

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
            RibbonCanvas.Children.Add(avgLabel);
        }

        // ── X-axis labels aligned to day boundaries (midnight in the display mode) ──
        var labelBrush = dashBrush;

        if (dayIndices.Count > 0)
        {
            // Skip labels when day boundaries are too dense to avoid overlap
            // ~40px per label is a reasonable minimum at fontSize=8
            int labelSkip = 1;
            if (dayIndices.Count > 1)
            {
                var avgGapPx = (dayIndices[^1] - dayIndices[0]) * stepX / (dayIndices.Count - 1);
                if (avgGapPx < 40) labelSkip = (int)Math.Ceiling(40.0 / avgGapPx);
            }

            var labelsEnd = double.NegativeInfinity;
            for (int li = 0; li < dayIndices.Count; li += labelSkip)
            {
                var i = dayIndices[li];
                var dt = allStarts[i];
                var tb = new TextBlock
                {
                    Text = TimeDisplayHelper.FormatForDisplay(dt, ServerOffset, "MM/dd"),
                    FontSize = 8,
                    Foreground = labelBrush,
                };
                AxisLabels.Measure(RibbonCanvas, tb);
                AxisLabels.Place(RibbonCanvas, tb, i * stepX + 2, h - PaddingBottom + 1, w, inset: 0, ref labelsEnd);
            }
        }
        else
        {
            // Fallback if no day boundary exists (range < 1 day)
            int labelInterval = Math.Max(1, n / 6);
            var labelsEnd = double.NegativeInfinity;
            for (int i = 0; i < n; i += labelInterval)
            {
                var dt = allStarts[i];
                var tb = new TextBlock
                {
                    Text = TimeDisplayHelper.FormatForDisplay(dt, ServerOffset, "MM/dd HH:mm"),
                    FontSize = 8,
                    Foreground = labelBrush,
                };
                // No line belongs to it, so it moves left rather than past the right edge.
                var left = Math.Min(i * stepX, w - AxisLabels.Measure(RibbonCanvas, tb));
                AxisLabels.Place(RibbonCanvas, tb, left, h - PaddingBottom + 1, w, inset: 0, ref labelsEnd);
            }
        }
    }

    private IBrush ResolveBrush(string category, bool isNamed)
    {
        if (!isNamed)
            return TryFindBrush("WaitCategory.Others", new SolidColorBrush(Color.Parse("#676E73")));
        return TryFindBrush($"WaitCategory.{category}", new SolidColorBrush(Color.Parse("#676E73")));
    }

    private IBrush TryFindBrush(string key, IBrush fallback)
    {
        if (this.TryFindResource(key, this.ActualThemeVariant, out var resource) && resource is IBrush brush)
            return brush;
        return fallback;
    }
}
