using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class TimeRangeSlicerControl : UserControl
{
    /// <summary>The buckets on the time axis: the ones read, and an empty one for each step with no data (#911).</summary>
    private List<QueryStoreTimeSlice> _data = new();

    /// <summary>The buckets read alone, for the question whether a range has any data.</summary>
    private List<QueryStoreTimeSlice> _read = new();

    /// <summary>How far apart the buckets on the axis are at each time. Set when the buckets arrive.</summary>
    private Func<DateTime, TimeSpan> _stepAt = _ => TimeSpan.FromHours(1);

    /// <summary>The steps of the axis, or null with no buckets. The Overview's wait chart uses the same.</summary>
    internal Func<DateTime, TimeSpan>? StepAt => _read.Count > 0 ? _stepAt : null;

    /// <summary>The starts of the buckets on the axis that the range overlaps, the empty ones included.</summary>
    internal IEnumerable<DateTime> BucketStartsIn(DateTime startUtc, DateTime endUtc) =>
        Enumerable.Range(0, _data.Count)
            .Where(i => _data[i].IntervalStartUtc < endUtc && EndOf(i) > startUtc)
            .Select(i => _data[i].IntervalStartUtc);

    /// <summary>
    /// How far past the start of its hour the intervals of the bucket that starts at this time
    /// reach, in minutes, or null when none does or it has no data.
    /// </summary>
    internal int? BucketMinutesAt(DateTime startUtc) => _bucketMinutes.GetValueOrDefault(startUtc);

    private Dictionary<DateTime, int?> _bucketMinutes = new();

    /// <summary>The time the bucket at this place on the axis stands for: an hour, or its day.</summary>
    private TimeSpan LengthAt(int index)
    {
        var bucket = _data[index];
        return QueryStoreTimeline.BucketLength(bucket.IntervalStartUtc,
            index + 1 < _data.Count ? _data[index + 1].IntervalStartUtc : null, _stepAt, bucket.BucketMinutes);
    }

    private DateTime EndOf(int index) => _data[index].IntervalStartUtc + LengthAt(index);

    private string _metric = "cpu";

    // Range as normalised [0..1] positions within _data
    private double _rangeStart;
    private double _rangeEnd = 1.0;

    private const double HandleWidthPx = 8;
    private const double HandleGripWidthPx = 20; // extended hit-test area for easier grabbing
    private const double ChartPaddingTop = 16;
    private const double ChartPaddingBottom = 20;
    private const double DayLabelRowHeight = 11; // the MM/dd labels, under the move bar
    private const double PeakDotRadius = 7;
    // The top of the plotted values: under the day labels by the peak dot's radius, so that the dot
    // on the highest value does not cover a label (#947).
    private const double PlotTop = ChartPaddingTop + DayLabelRowHeight + PeakDotRadius;
    private const double MoveBarHeight = 14; // height of the draggable move bar at the top of the selection
    private const double AxisLabelInset = HandleWidthPx + 1; // keeps a label at an edge clear of the handle there

    // Cached brushes and objects to avoid allocations on every Redraw
    private static readonly SolidColorBrush FallbackChartFillBrush   = new(Color.Parse("#332EAEF1"));
    private static readonly SolidColorBrush FallbackChartLineBrush   = new(Color.Parse("#2EAEF1"));
    private static readonly SolidColorBrush FallbackLabelBrush       = new(Color.Parse("#E4E6EB"));
    private static readonly SolidColorBrush FallbackDayLineBrush     = new(Color.Parse("#55E4E6EB"));
    private static readonly SolidColorBrush FallbackForegroundBrush  = new(Color.Parse("#E4E6EB"));
    private static readonly SolidColorBrush FallbackOverlayBrush     = new(Color.Parse("#99000000"));
    private static readonly SolidColorBrush FallbackSelectedBrush    = new(Color.Parse("#22FFFFFF"));
    private static readonly SolidColorBrush FallbackHandleBrush      = new(Color.Parse("#E4E6EB"));
    private static readonly SolidColorBrush MoveBarBrush             = new(Color.Parse("#33FFFFFF"));
    private static readonly SolidColorBrush SelectRectFillBrush      = new(Color.Parse("#442EAEF1"));
    private static readonly Avalonia.Collections.AvaloniaList<double> DashArray = new() { 3, 3 };
    private static readonly Cursor CursorSizeAll     = new(StandardCursorType.SizeAll);
    private static readonly Cursor CursorSizeWE      = new(StandardCursorType.SizeWestEast);
    private static readonly FontFamily TooltipFont   = new("Cascadia Mono,Consolas,monospace");

    /// <summary>How close to a bucket edge, in buckets, counts as on it.</summary>
    private const double BucketEdgeSlack = 1e-6;

    private enum DragMode { None, MoveRange, DragStart, DragEnd, SelectRect }
    private DragMode _dragMode = DragMode.None;
    private double _dragOriginX;
    private double _dragOriginRangeStart;
    private double _dragOriginRangeEnd;
    private double _selectRectOriginX;   // canvas-x where drag-select started
    private double _selectRectCurrentX;  // canvas-x of current pointer during drag-select

    private string _activeFilterTag; // tag from user settings

    /// <summary>
    /// True while the current selection is the one a preset button (or the default from settings)
    /// produced and nothing has moved it since. <see cref="_activeFilterTag"/> alone cannot say
    /// this: it holds the settings default from construction, before any selection exists, so a
    /// grid opened on a range handed in from outside (the Overview drill-down) has a preset tag
    /// and a custom range at the same time.
    /// </summary>
    private bool _selectionIsPreset;

    /// <summary>The preset tag whose button is lit ("0" for a custom range). Internal for tests.</summary>
    internal string ActiveFilterTag => _activeFilterTag;

    private DispatcherTimer? _rangeChangedDebounce;

    public event EventHandler<TimeRangeChangedEventArgs>? RangeChanged;

    /// <summary>
    /// The offset holder of the connection whose data this slicer shows (E5). Assigned by the
    /// owner right after InitializeComponent, before any data is loaded. A slicer nobody assigns
    /// keeps a holder of its own at zero, which reads as UTC in Server mode.
    /// </summary>
    public ServerUtcOffset ServerOffset { get; set; } = new();

    /// <summary>The time now on the server, in UTC. A test sets its own.</summary>
    internal Func<DateTime> ServerUtcNow { get; set; }

    /// <summary>
    /// What one end's pickers were filled with, and the UTC time behind it. On the night the clocks
    /// go back a wall time happens twice, so reading an untouched picker back can land an hour off.
    /// </summary>
    private readonly record struct PickerFill(TimeDisplayMode Mode, DateTime? Wall, DateTime Utc);

    private PickerFill _startFill;
    private PickerFill _endFill;

    private readonly double _plotHeight;
    private bool _fillsHeight;

    /// <summary>
    /// The plot takes the height the host gives the slicer, in place of its own. For a host whose
    /// row is as high as what stands beside the slicer, as the Overview's is.
    /// </summary>
    public bool FillsHeight
    {
        get => _fillsHeight;
        set
        {
            _fillsHeight = value;
            ((Grid)SlicerBorder.Parent!).RowDefinitions[1].Height =
                value ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            SizePlot();
        }
    }

    /// <summary>A plot that fills has the height left under the header, so it has none of its own.</summary>
    private void SizePlot() =>
        SlicerBorder.Height = _fillsHeight ? double.NaN : _plotHeight - HeaderPanel.SecondLineHeight;

    public TimeRangeSlicerControl()
    {
        _activeFilterTag = AppSettingsService.Load().QueryStoreDefaultTimeRange;
        ServerUtcNow = () => ServerOffset.UtcNow;
        InitializeComponent();
        SlicerCanvas.PointerCaptureLost += Canvas_PointerCaptureLost;
        HeaderPanel.RequireChildren();
        TitleIcon.Child = AppIcons.MakeIcon(AppIcons.Calendar);
        SlicerBorder.SizeChanged += (_, _) => Redraw();
        /* The control keeps its height when the header takes a second line, so nothing below it
           moves, and the plot's time labels stay in view in a short window. */
        _plotHeight = SlicerBorder.Height;
        HeaderPanel.SizeChanged += (_, _) => SizePlot();
        SlicerCanvas.Focusable = true;
        SlicerCanvas.KeyDown += Canvas_KeyDown;
        HighlightActiveFilter();
    }

    /// <param name="stepAt">The steps of the axis, for buckets that are a sum over several databases.
    /// Without it they are taken from the buckets, as those of one database.</param>
    public void LoadData(List<QueryStoreTimeSlice> data, string metric,
        DateTime? selectionStart = null, DateTime? selectionEnd = null,
        Func<DateTime, TimeSpan>? stepAt = null)
    {
        _read = data;
        _bucketMinutes = data.ToDictionary(d => d.IntervalStartUtc, d => d.BucketMinutes);
        _stepAt = stepAt ?? QueryStoreTimeline.StepAt(
            [data.Select(d => (d.IntervalStartUtc, d.BucketMinutes))]);
        _data = QueryStoreTimeline.FillGaps(data, d => d.IntervalStartUtc,
            start => new QueryStoreTimeSlice { IntervalStartUtc = start }, _stepAt, d => d.BucketMinutes);
        _metric = metric;
        /* With one bucket no other range can be picked. A button that lit anyway changed what the
           next load selected (#970). */
        QuickFilterPanel.IsEnabled = _data.Count != 1;

        /* A selection that came from a preset (24h, 7d, ...) is not a range to keep: it is a window
           that ends "now", and a refresh that maps the old instants into the new buckets leaves its
           end on the old edge, so the newest bucket never shows while the preset button stays lit.
           Re-apply the preset instead. A range handed in from outside is the other case: the
           Overview drill-down sets the grid's starting range while the settings default is still
           the active tag, and nothing has been selected yet, so _selectionIsPreset is false and the
           range is restored. */
        if (selectionStart.HasValue && selectionEnd.HasValue && _data.Count >= 2 && !_selectionIsPreset)
        {
            // Restore a previous selection
            _rangeStart = GetNormFromDateTime(selectionStart.Value);
            _rangeEnd = GetNormFromDateTime(selectionEnd.Value);

            /* Same floor the custom-range popup enforces: each end clamps into [0,1] on its own,
               so a preserved range lying entirely outside the new data window maps BOTH ends to
               the same value, a zero-width selection with collapsed handles, refreshing over an
               empty window. Reachable since the Overview re-applies its remembered range on every
               reselect: leave a session open long enough and the old range ages off the FRONT of
               the window (both ends at 0). The floor is two-sided because the other edge, both ends
               at 1.0, is one where pushing the end out can do nothing. Normal aging never produces
               it (Query Store ages data off the front, so the window's end only moves forward) but
               a server-side Query Store purge or reset between reselects does, and so does a range
               typed in the custom popup that lies after the last bucket. Nothing upstream rejects an
               out-of-data range: DescribeRangeProblem only checks that both ends exist and are in
               order. */
            (_rangeStart, _rangeEnd) = EnforceMinimumInterval(_rangeStart, _rangeEnd, MinNormInterval);

            // A restored range is a custom one, whatever tag the settings default left lit.
            _activeFilterTag = "0";
            _selectionIsPreset = false;
            HighlightActiveFilter();
        }
        else
        {
            // Default selection from user settings
            _rangeEnd = 1.0;
            var defaultHours = int.TryParse(_activeFilterTag, out var h) ? h : 24;
            if (_data.Count >= 2)
            {
                _rangeStart = QuickRangeStart(defaultHours);
            }
            else
            {
                _rangeStart = 0;
            }
            _selectionIsPreset = _activeFilterTag != "0";
            HighlightActiveFilter();
        }

        /* A drag held over new data goes on from the range that data got, and so does a lost one. */
        if (_dragMode != DragMode.None)
        {
            _dragOriginRangeStart = _rangeStart;
            _dragOriginRangeEnd = _rangeEnd;
        }

        UpdateRangeLabel();
        Redraw();
        FireRangeChanged();
    }

    /// <summary>The end of the server's current hour: where an hourly interval that is open now ends.</summary>
    internal DateTime CurrentHourEnd()
    {
        var now = ServerUtcNow();
        return new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);
    }

    internal string Metric => _metric;

    public void SetMetric(string metric)
    {
        _metric = metric;
        Redraw();
    }

    public DateTime? SelectionStart => _data.Count > 0
        ? GetDateTimeAtNorm(_rangeStart)
        : null;

    public DateTime? SelectionEnd => _data.Count > 0
        ? GetEndDateTimeAtNorm(_rangeEnd)
        : null;

    private DateTime GetDateTimeAtNorm(double norm)
    {
        if (_data.Count == 0) return DateTime.UtcNow;
        var n = _data.Count;
        // norm is in bucket-index space: 0 = start of first bucket, 1 = end of last bucket
        var pos = norm * n;                       // fractional bucket index
        if (Math.Abs(pos - Math.Round(pos)) < BucketEdgeSlack) pos = Math.Round(pos);
        var idx = (int)Math.Floor(pos);
        idx = Math.Clamp(idx, 0, n - 1);
        var frac = pos - idx;                     // fraction within that bucket [0..1)
        var bucketStart = _data[idx].IntervalStartUtc;
        var ticks = bucketStart.Ticks + (long)(frac * LengthAt(idx).Ticks);
        ticks = Math.Clamp(ticks, _data[0].IntervalStartUtc.Ticks, EndOf(n - 1).Ticks);
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <summary>
    /// The time a selection ends at. On a bucket edge that is the end of the bucket before it, which
    /// is the start of the next one unless a change of interval left a space between them.
    /// </summary>
    private DateTime GetEndDateTimeAtNorm(double norm)
    {
        var pos = norm * _data.Count;
        var edge = (int)Math.Round(pos);
        if (edge >= 1 && edge <= _data.Count && Math.Abs(pos - edge) < BucketEdgeSlack)
            return DateTime.SpecifyKind(EndOf(edge - 1), DateTimeKind.Utc);
        return GetDateTimeAtNorm(norm);
    }

    private double GetNormFromDateTime(DateTime dt)
    {
        if (_data.Count == 0) return 0;
        var n = _data.Count;
        if (dt < _data[0].IntervalStartUtc) return 0;
        // Find first bucket whose end is past dt
        var idx = 0;
        while (idx < n && EndOf(idx) <= dt) idx++;
        if (idx == n) return 1.0; // dt is past all buckets
        // If dt is before this bucket's start (gap), snap to this bucket's start
        if (dt < _data[idx].IntervalStartUtc)
            return (double)idx / n;
        var frac = (double)(dt.Ticks - _data[idx].IntervalStartUtc.Ticks) / LengthAt(idx).Ticks;
        return Math.Clamp((idx + Math.Clamp(frac, 0, 1)) / n, 0, 1);
    }

    /// <summary>
    /// Widens a range narrower than <paramref name="minInterval"/> (one bucket) to exactly that
    /// width, inside [0, 1]. Two-sided: pushing the end out does nothing when the start is already
    /// at 1.0, so the start is pulled back from the end afterwards. Static and internal so the rule
    /// can be pinned without a popup.
    /// </summary>
    internal static (double Start, double End) EnforceMinimumInterval(double start, double end, double minInterval)
    {
        if (end - start < minInterval)
        {
            end = Math.Min(1, start + minInterval);
            start = Math.Max(0, end - minInterval);
        }
        return (start, end);
    }

    /// <summary>
    /// Widens a range to every bucket it touches, so that the handles and the labels name whole
    /// hours. The queries take every interval that overlaps the range (#822, #837).
    /// </summary>
    internal static (double Start, double End) SnapToBuckets(double start, double end, int buckets)
    {
        var first = Math.Clamp((int)Math.Floor(start * buckets + BucketEdgeSlack), 0, buckets - 1);
        var last = Math.Clamp((int)Math.Ceiling(end * buckets - BucketEdgeSlack), first + 1, buckets);
        return ((double)first / buckets, (double)last / buckets);
    }

    /// <summary>
    /// The same for a range that was moved: it keeps its width and goes to the nearest bucket edge,
    /// where widening it outward would add a bucket on every move.
    /// </summary>
    internal static (double Start, double End) SnapMovedRange(double start, double end, int buckets)
    {
        var width = Math.Clamp((int)Math.Ceiling((end - start) * buckets - BucketEdgeSlack), 1, buckets);
        var first = Math.Clamp((int)Math.Round(start * buckets), 0, buckets - width);
        return ((double)first / buckets, (double)(first + width) / buckets);
    }

    /// <summary>
    /// The selection no longer comes from a preset: a drag, a wheel zoom, a nudge or a typed range
    /// has moved it. Lights the Custom button and stops a refresh from snapping it back to a preset.
    /// </summary>
    private void MarkSelectionCustom()
    {
        _activeFilterTag = "0";
        _selectionIsPreset = false;
        HighlightActiveFilter();
    }

    private double MinNormInterval
    {
        get
        {
            if (_data.Count == 0) return 0;
            return 1.0 / _data.Count;
        }
    }

    private void CustomFilter_Click(object? sender, RoutedEventArgs e)
    {
        PopulatePickersFromSelection();
        ClearRangeValidation();
        DateTimePopup.IsOpen = true;
    }

    private void PopupApply_Click(object? sender, RoutedEventArgs e)
    {
        if (_data.Count < 2) { DateTimePopup.IsOpen = false; return; }

        // Back to UTC. Null until a bound has a date.
        var startUtc = PickedUtc(PickedWall(StartDatePicker, StartTimePicker), _startFill);
        var endUtc = PickedUtc(PickedWall(EndDatePicker, EndTimePicker), _endFill);

        /* #507: this used to close the popup on a missing date and quietly rewrite an end that
           landed before the start, both of which read as the picker ignoring what you typed. Say
           what is wrong and stay open on the entered values so they can be seen and corrected. */
        var problem = DescribeRangeProblem(startUtc, endUtc);
        if (problem != null)
        {
            ShowRangeValidation(problem);
            return;
        }

        /* A range no bucket overlaps used to be moved to the nearest hour that has data, without a
           word (#822). */
        var read = _read.ToHashSet();
        if (!Enumerable.Range(0, _data.Count).Any(i => read.Contains(_data[i])
                && _data[i].IntervalStartUtc < endUtc!.Value && EndOf(i) > startUtc!.Value))
        {
            ShowRangeValidation("There is no data in this range.");
            return;
        }

        ClearRangeValidation();

        (_rangeStart, _rangeEnd) = SnapToBuckets(
            GetNormFromDateTime(startUtc!.Value), GetNormFromDateTime(endUtc!.Value), _data.Count);

        MarkSelectionCustom();

        DateTimePopup.IsOpen = false;
        UpdateRangeLabel();
        Redraw();
        FireRangeChanged();
    }

    private void PopupCancel_Click(object? sender, RoutedEventArgs e)
    {
        DateTimePopup.IsOpen = false;
    }

    private void QuickFilter_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hoursStr && int.TryParse(hoursStr, out var hours))
        {
            _activeFilterTag = hoursStr;
            HighlightActiveFilter();
            ApplyQuickFilter(hours);
        }
    }

    private void ApplyQuickFilter(int hours)
    {
        if (_data.Count < 2) return;
        _rangeStart = QuickRangeStart(hours);
        _rangeEnd = 1.0;
        _selectionIsPreset = true;
        UpdateRangeLabel();
        Redraw();
        FireRangeChanged();
    }

    /// <summary>
    /// Where a quick range of this many hours starts, on a bucket edge. It counts back from the end
    /// of the last bucket, or from the end of the current hour when that is earlier: an open day
    /// ends at the coming midnight, and 24 hours back from there is only today.
    /// </summary>
    private double QuickRangeStart(int hours)
    {
        var end = EndOf(_data.Count - 1);
        var hourEnd = CurrentHourEnd();
        /* Only a last bucket that is still open ends after now. A clock that reads earlier than its
           start says nothing about it. */
        if (hourEnd < end && hourEnd > _data[^1].IntervalStartUtc)
            end = hourEnd;
        return SnapToBuckets(GetNormFromDateTime(end.AddHours(-hours)), 1.0, _data.Count).Start;
    }

    private void HighlightActiveFilter()
    {
        foreach (var child in QuickFilterPanel.Children)
        {
            if (child is not Button btn) continue;
            var tag = btn.Tag as string ?? "";
            var active = tag == _activeFilterTag;
            btn.BindBrush(Button.BorderBrushProperty, active ? "AccentBrush" : "SlicerBorderBrush");
            btn.BindBrush(Button.ForegroundProperty, active ? "AccentBrush" : "SlicerLabelBrush");
        }
    }

    /// <summary>
    /// What is wrong with an entered custom range, or null when it can be applied (#507).
    ///
    /// <para>Separate from the click handler and static so the rule can be tested without standing up
    /// a popup and driving two CalendarDatePickers, and so that adding a rule later means changing
    /// one method rather than the middle of an event handler.</para>
    /// </summary>
    internal static string? DescribeRangeProblem(DateTime? startUtc, DateTime? endUtc)
    {
        if (!startUtc.HasValue || !endUtc.HasValue)
            return "Pick both a start and an end date.";

        if (endUtc.Value == startUtc.Value)
            return "Start and end are the same. The end has to be after the start.";

        if (endUtc.Value < startUtc.Value)
            return "The end is before the start. Swap them, or move the end later.";

        return null;
    }

    /// <summary>
    /// Shows why the entered range was not applied, leaving the popup open on the values that caused
    /// it. Internal so a test can read the message a given pair of inputs produces (#507).
    /// </summary>
    internal void ShowRangeValidation(string message)
    {
        RangeValidationMessage.Text = message;
        RangeValidationMessage.IsVisible = true;
    }

    internal void ClearRangeValidation()
    {
        RangeValidationMessage.Text = "";
        RangeValidationMessage.IsVisible = false;
    }

    /// <summary>The validation text currently shown, or null when the popup is not complaining.</summary>
    internal string? CurrentRangeValidation =>
        RangeValidationMessage.IsVisible ? RangeValidationMessage.Text : null;

    private void PopulatePickersFromSelection()
    {
        if (_data.Count == 0) return;

        var startUtc = GetDateTimeAtNorm(_rangeStart);
        var endUtc = GetEndDateTimeAtNorm(_rangeEnd);
        var startDisplay = TimeDisplayHelper.ConvertForDisplay(startUtc, ServerOffset);
        var endDisplay = TimeDisplayHelper.ConvertForDisplay(endUtc, ServerOffset);

        StartDatePicker.SelectedDate = startDisplay.Date;
        StartTimePicker.SelectedTime = startDisplay.TimeOfDay;

        EndDatePicker.SelectedDate = endDisplay.Date;
        EndTimePicker.SelectedTime = endDisplay.TimeOfDay;

        // Set display date range limits from data bounds
        var firstDisplay = TimeDisplayHelper.ConvertForDisplay(_data[0].IntervalStartUtc, ServerOffset);
        var lastDisplay = TimeDisplayHelper.ConvertForDisplay(EndOf(_data.Count - 1), ServerOffset);
        StartDatePicker.DisplayDateStart = firstDisplay.Date;
        StartDatePicker.DisplayDateEnd = lastDisplay.Date;
        EndDatePicker.DisplayDateStart = firstDisplay.Date;
        EndDatePicker.DisplayDateEnd = lastDisplay.Date;

        // Read back from the pickers, which is what Apply compares with.
        _startFill = new(TimeDisplayHelper.Current, PickedWall(StartDatePicker, StartTimePicker), startUtc);
        _endFill = new(TimeDisplayHelper.Current, PickedWall(EndDatePicker, EndTimePicker), endUtc);
    }

    private static DateTime? PickedWall(CalendarDatePicker date, TimePicker time) =>
        date.SelectedDate?.Date + (time.SelectedTime ?? TimeSpan.Zero);

    /// <summary>
    /// A bound's UTC time: the one its pickers were filled from when neither they nor the display
    /// mode changed since, and otherwise what they now say.
    /// </summary>
    private DateTime? PickedUtc(DateTime? wall, PickerFill fill)
    {
        if (wall is not { } picked)
            return null;

        return fill.Mode == TimeDisplayHelper.Current && fill.Wall == picked
            ? fill.Utc
            : ConvertFromDisplay(picked);
    }

    /// <summary>
    /// The inverse of <see cref="TimeDisplayHelper.ConvertForDisplay(DateTime, ServerUtcOffset)"/>:
    /// what the custom-range popup was typed in, back to UTC. Server mode reads it on this slicer's
    /// own connection's clock (E5, <see cref="ServerUtcOffset.ToUtc"/>). Internal so a test can pin it without driving two pickers.
    /// </summary>
    internal DateTime ConvertFromDisplay(DateTime displayTime)
    {
        return TimeDisplayHelper.Current switch
        {
            TimeDisplayMode.Local => displayTime.ToUniversalTime(),
            TimeDisplayMode.Utc => DateTime.SpecifyKind(displayTime, DateTimeKind.Utc),
            TimeDisplayMode.Server => ServerOffset.ToUtc(displayTime),
            _ => displayTime.ToUniversalTime()
        };
    }

    private double[] GetMetricValues()
    {
        return _metric switch
        {
            "cpu" => _data.Select(d => d.TotalCpu).ToArray(),
            "avg-cpu" => _data.Select(d => d.AvgCpu).ToArray(),
            "duration" => _data.Select(d => d.TotalDuration).ToArray(),
            "avg-duration" => _data.Select(d => d.AvgDuration).ToArray(),
            "reads" => _data.Select(d => d.TotalReads).ToArray(),
            "avg-reads" => _data.Select(d => d.AvgReads).ToArray(),
            "writes" => _data.Select(d => d.TotalWrites).ToArray(),
            "avg-writes" => _data.Select(d => d.AvgWrites).ToArray(),
            "physical-reads" => _data.Select(d => d.TotalPhysicalReads).ToArray(),
            "avg-physical-reads" => _data.Select(d => d.AvgPhysicalReads).ToArray(),
            "memory" => _data.Select(d => d.TotalMemory).ToArray(),
            "avg-memory" => _data.Select(d => d.AvgMemory).ToArray(),
            "executions" => _data.Select(d => (double)d.TotalExecutions).ToArray(),
            _ => _data.Select(d => d.TotalCpu).ToArray(),
        };
    }

    private string GetMetricLabel()
    {
        return _metric switch
        {
            "cpu" => "Total CPU (ms)",
            "avg-cpu" => "Avg CPU (ms)",
            "duration" => "Total Duration (ms)",
            "avg-duration" => "Avg Duration (ms)",
            "reads" => "Total Reads",
            "avg-reads" => "Avg Reads",
            "writes" => "Total Writes",
            "avg-writes" => "Avg Writes",
            "physical-reads" => "Total Physical Reads",
            "avg-physical-reads" => "Avg Physical Reads",
            "memory" => "Total Memory (MB)",
            "avg-memory" => "Avg Memory (MB)",
            "executions" => "Executions",
            _ => "Total CPU (ms)",
        };
    }

    // ── Drawing ────────────────────────────────────────────────────────────

    public void Redraw()
    {
        /* The label above the chart is in the display mode too, and a redraw is how a mode change
           reaches this control. */
        UpdateRangeLabel();
        SlicerCanvas.Children.Clear();
        // The metric's name is in the header, outside the plot. The title's tooltip has it too, for a
        // bar too narrow to show it.
        MetricLabel.Text = _data.Count == 0 ? "" : GetMetricLabel();
        ToolTip.SetTip(MetricLabel, _data.Count == 0 ? null : MetricLabel.Text);
        ToolTip.SetTip(ToggleLabel, _data.Count == 0 ? null : MetricLabel.Text);
        if (_data.Count == 0) return;

        // Use the parent Border bounds — Canvas has no intrinsic size
        var w = SlicerBorder.Bounds.Width;
        var h = SlicerBorder.Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var values = GetMetricValues();
        var max = values.Max();
        if (max <= 0) max = 1;

        var chartTop = ChartPaddingTop;
        var chartBottom = h - ChartPaddingBottom;
        var chartHeight = chartBottom - PlotTop;
        if (chartHeight <= 0) return;

        var n = values.Length;
        var stepX = w / n;

        // Draw filled area + line for the chart
        var linePoints = new List<Point>(n);
        for (int i = 0; i < n; i++)
        {
            var x = i * stepX + stepX / 2;
            var y = chartBottom - (values[i] / max) * chartHeight;
            linePoints.Add(new Point(x, y));
        }
        /* One bucket has no neighbour to draw a line to: it is a flat block across the box. */
        if (n == 1)
            linePoints = new List<Point> { new(0, linePoints[0].Y), new(w, linePoints[0].Y) };
        // Area fill
        var fillBrush = TryFindBrush("SlicerChartFillBrush", FallbackChartFillBrush);
        var areaGeometry = new StreamGeometry();
        using (var ctx = areaGeometry.Open())
        {
            ctx.BeginFigure(new Point(linePoints[0].X, chartBottom), true);
            foreach (var pt in linePoints)
                ctx.LineTo(pt);
            ctx.LineTo(new Point(linePoints[^1].X, chartBottom));
            ctx.EndFigure(true);
        }
        SlicerCanvas.Children.Add(new Path
        {
            Data = areaGeometry,
            Fill = fillBrush,
        });

        // Line
        var lineBrush = TryFindBrush("SlicerChartLineBrush", FallbackChartLineBrush);
        var lineGeometry = new StreamGeometry();
        using (var ctx = lineGeometry.Open())
        {
            ctx.BeginFigure(linePoints[0], false);
            for (int i = 1; i < linePoints.Count; i++)
                ctx.LineTo(linePoints[i]);
            ctx.EndFigure(false);
        }
        SlicerCanvas.Children.Add(new Path
        {
            Data = lineGeometry,
            Stroke = lineBrush,
            StrokeThickness = 1.5,
        });

        // X-axis labels (show a few ticks)
        var labelBrush = TryFindBrush("SlicerLabelBrush", FallbackLabelBrush);
        int labelInterval = Math.Max(1, n / 8);
        var timeLabelsEnd = double.NegativeInfinity;
        for (int i = 0; i < n; i += labelInterval)
        {
            var x = i * stepX + stepX / 2;
            var dt = TimeDisplayHelper.ConvertForDisplay(_data[i].IntervalStartUtc, ServerOffset);
            var label = dt.ToString("MM/dd HH:mm", TimeDisplayHelper.Culture);
            var tb = new TextBlock
            {
                Text = label,
                FontSize = 9,
                Foreground = labelBrush,
            };
            var labelWidth = AxisLabels.Measure(SlicerCanvas, tb);
            // The last label moves left as far as it must to stay in the plot.
            var left = Math.Min(x - labelWidth / 2, w - AxisLabelInset - labelWidth);
            AxisLabels.Place(SlicerCanvas, tb, left, chartBottom + 2, w, AxisLabelInset, ref timeLabelsEnd);
        }

        // ── Day-boundary vertical dashed lines ─────────────────────────────
        // Walk buckets and detect when the display-mode date changes.
        var dayLineBrush = TryFindBrush("SlicerLabelBrush", FallbackDayLineBrush);
        var dayLabelsEnd = double.NegativeInfinity;
        for (int di = 1; di < n; di++)
        {
            var prevDisplay = TimeDisplayHelper.ConvertForDisplay(_data[di - 1].IntervalStartUtc, ServerOffset);
            var curDisplay  = TimeDisplayHelper.ConvertForDisplay(_data[di].IntervalStartUtc, ServerOffset);
            if (curDisplay.Date != prevDisplay.Date)
            {
                var xDay = di * stepX; // left edge of the bucket where the new day starts
                SlicerCanvas.Children.Add(new Line
                {
                    StartPoint = new Point(xDay, chartTop),
                    EndPoint   = new Point(xDay, chartBottom),
                    Stroke = dayLineBrush,
                    StrokeThickness = 1,
                    StrokeDashArray = DashArray,
                    Opacity = 0.5,
                });
                var dayLabel = new TextBlock
                {
                    Text = curDisplay.ToString("MM/dd", TimeDisplayHelper.Culture),
                    FontSize = 8,
                    Foreground = dayLineBrush,
                    Opacity = 0.8,
                };
                AxisLabels.Measure(SlicerCanvas, dayLabel);
                // Right of its line or not at all: moved left it would name the day at another line.
                AxisLabels.Place(SlicerCanvas, dayLabel, xDay + 2, chartTop, w, AxisLabelInset, ref dayLabelsEnd);
            }
        }

        /* One bucket leaves nothing to select: no handles and no move bar. */
        if (n == 1)
        {
            AddBucketHitRects(values, stepX, chartTop, chartBottom);
            return;
        }

        // ── Overlays + selection ───────────────────────────────────────────
        var overlayBrush = TryFindBrush("SlicerOverlayBrush", FallbackOverlayBrush);
        var selectedBrush = TryFindBrush("SlicerSelectedBrush", FallbackSelectedBrush);
        var handleBrush = TryFindBrush("SlicerHandleBrush", FallbackHandleBrush);

        var selLeft = _rangeStart * w;
        var selRight = _rangeEnd * w;

        // Left overlay
        if (selLeft > 0)
        {
            SlicerCanvas.Children.Add(new Rectangle
            {
                Width = selLeft,
                Height = h,
                Fill = overlayBrush,
            });
            Canvas.SetLeft(SlicerCanvas.Children[^1], 0);
            Canvas.SetTop(SlicerCanvas.Children[^1], 0);
        }

        // Right overlay
        if (selRight < w)
        {
            SlicerCanvas.Children.Add(new Rectangle
            {
                Width = w - selRight,
                Height = h,
                Fill = overlayBrush,
            });
            Canvas.SetLeft(SlicerCanvas.Children[^1], selRight);
            Canvas.SetTop(SlicerCanvas.Children[^1], 0);
        }

        // Selected region (darker = more visible)
        SlicerCanvas.Children.Add(new Rectangle
        {
            Width = Math.Max(0, selRight - selLeft),
            Height = h,
            Fill = selectedBrush,
        });
        Canvas.SetLeft(SlicerCanvas.Children[^1], selLeft);
        Canvas.SetTop(SlicerCanvas.Children[^1], 0);

        // Left handle
        DrawHandle(selLeft, h, handleBrush);
        // Right handle
        DrawHandle(selRight - HandleWidthPx, h, handleBrush);

        // Selection border top and bottom lines
        var borderBrush = TryFindBrush("SlicerHandleBrush", handleBrush);
        // Top border of selection
        SlicerCanvas.Children.Add(new Line
        {
            StartPoint = new Point(selLeft, 0),
            EndPoint = new Point(selRight, 0),
            Stroke = borderBrush,
            StrokeThickness = 1,
            Opacity = 0.5,
        });
        // Bottom border of selection
        SlicerCanvas.Children.Add(new Line
        {
            StartPoint = new Point(selLeft, h),
            EndPoint = new Point(selRight, h),
            Stroke = borderBrush,
            StrokeThickness = 1,
            Opacity = 0.5,
        });

        // ── Move bar at the top of the selection ────────────────────────────
        var moveBar = new Rectangle
        {
            Width  = Math.Max(0, selRight - selLeft),
            Height = MoveBarHeight,
            Fill   = MoveBarBrush,
            Cursor = CursorSizeAll,
        };
        Canvas.SetLeft(moveBar, selLeft);
        Canvas.SetTop(moveBar, 0);
        SlicerCanvas.Children.Add(moveBar);
        // Grip dots in the move bar centre
        var moveBarMidX = (selLeft + selRight) / 2;
        var moveBarMidY = MoveBarHeight / 2;
        for (int gi = -1; gi <= 1; gi++)
        {
            var dot = new Ellipse
            {
                Width = 3, Height = 3,
                Fill = handleBrush,
                Opacity = 0.5,
            };
            Canvas.SetLeft(dot, moveBarMidX + gi * 6 - 1.5);
            Canvas.SetTop(dot, moveBarMidY - 1.5);
            SlicerCanvas.Children.Add(dot);
        }

        // ── Drag-select rectangle overlay ──────────────────────────────────
        if (_dragMode == DragMode.SelectRect)
        {
            var rx1 = Math.Min(_selectRectOriginX, _selectRectCurrentX);
            var rx2 = Math.Max(_selectRectOriginX, _selectRectCurrentX);
            var selRectBrush = TryFindBrush("SlicerChartLineBrush", FallbackChartLineBrush);
            // Semi-transparent fill
            SlicerCanvas.Children.Add(new Rectangle
            {
                Width = rx2 - rx1,
                Height = h,
                Fill = SelectRectFillBrush,
            });
            Canvas.SetLeft(SlicerCanvas.Children[^1], rx1);
            Canvas.SetTop(SlicerCanvas.Children[^1], 0);
            // Border
            SlicerCanvas.Children.Add(new Rectangle
            {
                Width = rx2 - rx1,
                Height = h,
                Stroke = selRectBrush,
                StrokeThickness = 1.5,
                Fill = Brushes.Transparent,
            });
            Canvas.SetLeft(SlicerCanvas.Children[^1], rx1);
            Canvas.SetTop(SlicerCanvas.Children[^1], 0);
        }

        AddBucketHitRects(values, stepX, chartTop, chartBottom);

        // ── Peak dot: fixed at the maximum-value bucket within the selection ──
        var selStartIdx = (int)Math.Floor(_rangeStart * n);
        var selEndIdx   = Math.Min(n - 1, (int)Math.Ceiling(_rangeEnd * n) - 1);
        if (selStartIdx <= selEndIdx)
        {
            var dotBrush = TryFindBrush("SlicerChartLineBrush", FallbackChartLineBrush);
            var peakIdx = selStartIdx;
            for (int pi = selStartIdx + 1; pi <= selEndIdx; pi++)
                if (values[pi] > values[peakIdx]) peakIdx = pi;

            var dotX = peakIdx * stepX + stepX / 2;
            var dotY = chartBottom - (values[peakIdx] / max) * chartHeight;
            var dot = new Ellipse
            {
                Width           = PeakDotRadius * 2,
                Height          = PeakDotRadius * 2,
                Fill            = dotBrush,
                Stroke          = TryFindBrush("BackgroundBrush", Brushes.Black),
                StrokeThickness = 2,
            };
            Canvas.SetLeft(dot, dotX - PeakDotRadius);
            Canvas.SetTop(dot,  dotY - PeakDotRadius);
            SlicerCanvas.Children.Add(dot);
        }

        // ── Handle hit zones ──────────────────────────────────────────────
        // Drawn last so they sit above per-bucket tooltip rectangles and
        // receive pointer events in the handle areas without interference.
        var leftHitZone = new Rectangle
        {
            Width  = HandleGripWidthPx * 2,
            Height = h,
            Fill   = Brushes.Transparent,
            Cursor = CursorSizeWE,
        };
        Canvas.SetLeft(leftHitZone, selLeft - HandleGripWidthPx);
        Canvas.SetTop(leftHitZone, 0);
        SlicerCanvas.Children.Add(leftHitZone);

        var rightHitZone = new Rectangle
        {
            Width  = HandleGripWidthPx * 2,
            Height = h,
            Fill   = Brushes.Transparent,
            Cursor = CursorSizeWE,
        };
        Canvas.SetLeft(rightHitZone, selRight - HandleGripWidthPx);
        Canvas.SetTop(rightHitZone, 0);
        SlicerCanvas.Children.Add(rightHitZone);
    }

    /// <summary>A see-through rectangle over each bucket, which carries its tooltip.</summary>
    private void AddBucketHitRects(double[] values, double stepX, double chartTop, double chartBottom)
    {
        var metricLabel = GetMetricLabel();
        for (int i = 0; i < values.Length; i++)
        {
            var val              = values[i];
            var valText          = _metric is "executions" ? $"{val:N0}" : QueryStoreMetricFormat.FormatCell(val, 2);

            var share            = _data[i].HasDailyShare ? "\nIncludes an even share of a daily interval" : "";

            var tipContent = new TextBlock
            {
                Text = $"{metricLabel}: {valText}\n{BucketRangeText(_data[i].IntervalStartUtc, LengthAt(i), ServerOffset)}{share}",
                FontSize   = 12,
                FontFamily = TooltipFont,
                Padding    = new Thickness(6, 4),
            };

            var hitRect = new Rectangle
            {
                Width   = Math.Max(1, stepX),
                Height  = chartBottom - chartTop,
                Fill    = Brushes.Transparent,
                Opacity = 1,
            };

            ToolTip.SetTip(hitRect, tipContent);
            ToolTip.SetPlacement(hitRect, PlacementMode.Pointer);
            ToolTip.SetHorizontalOffset(hitRect, 0);
            ToolTip.SetVerticalOffset(hitRect, -16);
            ToolTip.SetShowDelay(hitRect, 300);

            Canvas.SetLeft(hitRect, i * stepX);
            Canvas.SetTop(hitRect, chartTop);
            SlicerCanvas.Children.Add(hitRect);
        }
    }

    /// <summary>
    /// The time a bucket covers, in the display mode: the second line of this bar's tooltip and of
    /// the Overview wait chart's (#911). The end has its date when that is not the start's.
    /// </summary>
    internal static string BucketRangeText(DateTime startUtc, TimeSpan step, ServerUtcOffset server)
    {
        var start = TimeDisplayHelper.ConvertForDisplay(startUtc, server);
        var end = TimeDisplayHelper.ConvertForDisplay(startUtc + step, server);
        var endText = end.ToString(end.Date == start.Date ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return $"{start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} \u2013 {endText}{TimeDisplayHelper.Suffix}";
    }

    private void DrawHandle(double x, double canvasHeight, IBrush brush)
    {
        // Handle bar
        SlicerCanvas.Children.Add(new Rectangle
        {
            Width = HandleWidthPx,
            Height = canvasHeight,
            Fill = brush,
            Opacity = 0.7,
        });
        Canvas.SetLeft(SlicerCanvas.Children[^1], x);
        Canvas.SetTop(SlicerCanvas.Children[^1], 0);

        // Grip lines (3 short horizontal lines in the middle of the handle)
        var midY = canvasHeight / 2;
        for (int i = -1; i <= 1; i++)
        {
            var gy = midY + i * 5;
            SlicerCanvas.Children.Add(new Line
            {
                StartPoint = new Point(x + 2, gy),
                EndPoint = new Point(x + HandleWidthPx - 2, gy),
                Stroke = Brushes.Black,
                StrokeThickness = 1,
                Opacity = 0.6,
            });
        }
    }

    private IBrush TryFindBrush(string key, IBrush fallback)
    {
        if (this.TryFindResource(key, this.ActualThemeVariant, out var resource) && resource is IBrush brush)
            return brush;
        return fallback;
    }

    // ── Interaction ────────────────────────────────────────────────────────

    private void Canvas_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_data.Count < 2) return;
        SlicerCanvas.Focus();
        var pos = e.GetPosition(SlicerCanvas);
        var w = SlicerBorder.Bounds.Width;
        if (w <= 0) return;

        var selLeft = _rangeStart * w;
        var selRight = _rangeEnd * w;

        _dragOriginX = pos.X;
        _dragOriginRangeStart = _rangeStart;
        _dragOriginRangeEnd = _rangeEnd;

        // Click on move bar (top strip of the selection) → move
        if (pos.Y <= MoveBarHeight && pos.X >= selLeft && pos.X <= selRight)
        {
            _dragMode = DragMode.MoveRange;
            e.Pointer.Capture(SlicerCanvas);
            e.Handled = true;
            return;
        }

        // Check if near left handle
        if (Math.Abs(pos.X - selLeft) <= HandleGripWidthPx)
        {
            _dragMode = DragMode.DragStart;
            e.Pointer.Capture(SlicerCanvas);
            e.Handled = true;
            return;
        }

        // Check if near right handle
        if (Math.Abs(pos.X - selRight) <= HandleGripWidthPx)
        {
            _dragMode = DragMode.DragEnd;
            e.Pointer.Capture(SlicerCanvas);
            e.Handled = true;
            return;
        }

        // Inside selection: Shift+click → move, plain click → box-select (refine)
        if (pos.X >= selLeft && pos.X <= selRight
            && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            _dragMode = DragMode.MoveRange;
            e.Pointer.Capture(SlicerCanvas);
            e.Handled = true;
            return;
        }

        // Default: start drag-select rectangle (works both inside and outside selection)
        _selectRectOriginX = pos.X;
        _selectRectCurrentX = pos.X;
        _dragMode = DragMode.SelectRect;
        e.Pointer.Capture(SlicerCanvas);
        e.Handled = true;
    }

    private void Canvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_data.Count < 2) return;
        var w = SlicerBorder.Bounds.Width;
        if (w <= 0) return;

        var pos = e.GetPosition(SlicerCanvas);

        if (_dragMode == DragMode.None)
        {
            // Update cursor
            var selLeft  = _rangeStart * w;
            var selRight = _rangeEnd * w;

            if (pos.Y <= MoveBarHeight && pos.X >= selLeft && pos.X <= selRight)
            {
                SlicerCanvas.Cursor = CursorSizeAll;
            }
            else if (Math.Abs(pos.X - selLeft) <= HandleGripWidthPx ||
                     Math.Abs(pos.X - selRight) <= HandleGripWidthPx)
            {
                SlicerCanvas.Cursor = CursorSizeWE;
            }
            else
            {
                SlicerCanvas.Cursor = Cursor.Default;
            }

            return;
        }

        var deltaX = pos.X - _dragOriginX;
        var deltaNorm = deltaX / w;
        var minInterval = MinNormInterval;

        switch (_dragMode)
        {
            case DragMode.DragStart:
            {
                var newStart = Math.Clamp(_dragOriginRangeStart + deltaNorm, 0, _rangeEnd - minInterval);
                _rangeStart = newStart;
                break;
            }
            case DragMode.DragEnd:
            {
                var newEnd = Math.Clamp(_dragOriginRangeEnd + deltaNorm, _rangeStart + minInterval, 1);
                _rangeEnd = newEnd;
                break;
            }
            case DragMode.MoveRange:
            {
                var span = _dragOriginRangeEnd - _dragOriginRangeStart;
                var newStart = _dragOriginRangeStart + deltaNorm;
                if (newStart < 0) newStart = 0;
                if (newStart + span > 1) newStart = 1 - span;
                _rangeStart = newStart;
                _rangeEnd = newStart + span;
                break;
            }
            case DragMode.SelectRect:
            {
                _selectRectCurrentX = Math.Clamp(pos.X, 0, w);
                UpdateRangeLabel();
                Redraw();
                e.Handled = true;
                return;
            }
        }

        UpdateRangeLabel();
        Redraw();
        e.Handled = true;
    }

    private void Canvas_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragMode == DragMode.None) return;
        var released = _dragMode;

        if (_dragMode == DragMode.SelectRect)
        {
            var w = SlicerBorder.Bounds.Width;
            if (w > 0)
            {
                var rx1 = Math.Min(_selectRectOriginX, _selectRectCurrentX);
                var rx2 = Math.Max(_selectRectOriginX, _selectRectCurrentX);
                // Only apply if the rectangle has meaningful width (> 4px)
                if (rx2 - rx1 > 4)
                {
                    _rangeStart = Math.Clamp(rx1 / w, 0, 1);
                    _rangeEnd   = Math.Clamp(rx2 / w, 0, 1);
                }
            }
        }

        /* Every press sets a drag mode, the select rectangle included, and the origin values are
           captured on every press. A release that left the selection where it started (a click to
           give the slicer keyboard focus, a handle grabbed and let go, a rectangle of a few pixels)
           changed nothing, so it must not clear the preset or fire RangeChanged, which reruns the
           Query Store query and rebuilds the grid. The redraw still happens: it erases the
           rectangle. Nothing but the move handler writes these fields during a drag, so exact
           equality is enough. */
        var moved = _rangeStart != _dragOriginRangeStart || _rangeEnd != _dragOriginRangeEnd;

        /* A drag ends anywhere inside a bucket, and the selection is made of whole ones. A move too
           small to reach another bucket lands back where it started, which is no change. One bucket
           counts too: a press is ignored there, but new data can arrive while a drag is held. */
        if (moved && _data.Count > 0)
        {
            (_rangeStart, _rangeEnd) = released == DragMode.MoveRange
                ? SnapMovedRange(_rangeStart, _rangeEnd, _data.Count)
                : SnapToBuckets(_rangeStart, _rangeEnd, _data.Count);
            moved = Math.Abs(_rangeStart - _dragOriginRangeStart) > 1e-9
                || Math.Abs(_rangeEnd - _dragOriginRangeEnd) > 1e-9;
        }

        _dragMode = DragMode.None;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (!moved)
        {
            UpdateRangeLabel();
            Redraw();
            return;
        }

        MarkSelectionCustom();
        UpdateRangeLabel();
        Redraw();
        FireRangeChanged();
    }

    /// <summary>
    /// A drag whose capture was taken away (Alt+Tab, a touch cancel) gets no release: the range goes
    /// back to where it started and nothing is fetched. A release ends the drag before it drops the
    /// capture, so there is nothing to do here then.
    /// </summary>
    private void Canvas_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        _dragMode = DragMode.None;
        _rangeStart = _dragOriginRangeStart;
        _rangeEnd = _dragOriginRangeEnd;
        UpdateRangeLabel();
        Redraw();
    }

    private void Canvas_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_data.Count < 2) return;
        // Only zoom if Ctrl is held
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

        var w = SlicerBorder.Bounds.Width;
        if (w <= 0) return;

        var pos = e.GetPosition(SlicerCanvas);
        var n = _data.Count;
        var pivot = Math.Clamp(pos.X / w, 0, 1) * n; // in buckets, as everything below is
        var (from, to) = SnapToBuckets(_rangeStart, _rangeEnd, n);
        var width = (int)Math.Round((to - from) * n);

        /* Zoom in (wheel up) shrinks the range, zoom out (wheel down) widens it, by about 15% and
           never by less than one whole bucket: rounding a smaller step outward would undo it. */
        var newWidth = e.Delta.Y > 0
            ? Math.Max(1, (int)Math.Floor(width * 0.85))
            : Math.Min(n, (int)Math.Ceiling(width / 0.85));

        // Keep the pivot point stable in the range
        var pivotInRange = (pivot - _rangeStart * n) / ((_rangeEnd - _rangeStart) * n);
        var first = (int)Math.Round(pivot - pivotInRange * newWidth);
        if (pivotInRange is >= 0 and <= 1)
        {
            // Rounding must not push the bucket under the pointer out of the range.
            var under = Math.Min(n - 1, (int)Math.Floor(pivot));
            first = Math.Clamp(first, under - newWidth + 1, under);
        }
        first = Math.Clamp(first, 0, n - newWidth);

        var newStart = (double)first / n;
        var newEnd = (double)(first + newWidth) / n;
        e.Handled = true;

        // At one bucket, or the whole chart, there is nothing to change: keep the preset, skip the refetch.
        if (Math.Abs(newStart - _rangeStart) <= 1e-9 && Math.Abs(newEnd - _rangeEnd) <= 1e-9)
            return;

        _rangeStart = newStart;
        _rangeEnd = newEnd;

        MarkSelectionCustom();
        UpdateRangeLabel();
        Redraw();
        FireRangeChanged();
    }

    private void Canvas_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_data.Count < 2) return;
        var n = _data.Count;
        var step = 1.0 / n; // one bucket

        double delta = e.Key switch
        {
            Key.Left  => -step,
            Key.Right =>  step,
            _ => 0,
        };
        if (delta == 0) return;

        var span = _rangeEnd - _rangeStart;
        var newStart = _rangeStart + delta;
        if (newStart < 0) newStart = 0;
        if (newStart + span > 1) newStart = 1 - span;
        // A nudge against the edge moves nothing: keep the preset and skip the refetch.
        if (Math.Abs(newStart - _rangeStart) <= 1e-9)
        {
            e.Handled = true;
            return;
        }
        _rangeStart = newStart;
        _rangeEnd = newStart + span;

        MarkSelectionCustom();
        UpdateRangeLabel();
        Redraw();
        DebouncedFireRangeChanged();
        e.Handled = true;
    }

    private void DebouncedFireRangeChanged()
    {
        _rangeChangedDebounce?.Stop();
        _rangeChangedDebounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _rangeChangedDebounce.Tick += (_, _) =>
        {
            _rangeChangedDebounce.Stop();
            FireRangeChanged();
        };
        _rangeChangedDebounce.Start();
    }

    private void UpdateRangeLabel()
    {
        if (_data.Count == 0)
        {
            RangeLabel.Text = "";
            ToolTip.SetTip(RangeLabel, null);
            return;
        }
        var startUtc = GetDateTimeAtNorm(_rangeStart);
        var endUtc = GetEndDateTimeAtNorm(_rangeEnd);
        var start = TimeDisplayHelper.ConvertForDisplay(startUtc, ServerOffset);
        var end = TimeDisplayHelper.ConvertForDisplay(endUtc, ServerOffset);
        // The length is taken in UTC: a clock change inside the range is not an hour of it.
        var span = endUtc - startUtc;
        var spanText = span.TotalHours >= 48
            ? $"{span.TotalDays:F1}d"
            : $"{span.TotalHours:F0}h";
        RangeLabel.Text = $"{start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} → {end.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}{TimeDisplayHelper.Suffix}  ({spanText})";
        // For a bar too narrow to show all of it.
        ToolTip.SetTip(RangeLabel, RangeLabel.Text);
    }

    private void FireRangeChanged()
    {
        if (_data.Count == 0) return;
        RangeChanged?.Invoke(this, new TimeRangeChangedEventArgs(
            GetDateTimeAtNorm(_rangeStart),
            GetEndDateTimeAtNorm(_rangeEnd)));
    }
}

public class TimeRangeChangedEventArgs : EventArgs
{
    public DateTime StartUtc { get; }
    public DateTime EndUtc { get; }

    public TimeRangeChangedEventArgs(DateTime startUtc, DateTime endUtc)
    {
        StartUtc = startUtc;
        EndUtc = endUtc;
    }
}

