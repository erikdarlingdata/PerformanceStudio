using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The time range slicer's pointer handling, its presets across a refresh, the custom-range floor,
/// and the day lines on the charts beside it.
/// </summary>
public class TimeRangeSlicerInteractionTests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<QueryStoreTimeSlice> Hours(int count) =>
        Enumerable.Range(0, count).Select(i => new QueryStoreTimeSlice
        {
            IntervalStartUtc = Epoch.AddHours(i),
            TotalCpu = 100,
            TotalDuration = 200,
            TotalExecutions = 10,
        }).ToList();

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>A slicer in a window, 48 hourly buckets loaded: the default preset (24h) selects the second day.</summary>
    private sealed class Rig : IDisposable
    {
        public readonly TimeRangeSlicerControl Slicer = new();
        public readonly Window Window;
        public int Fired;
        public double Width => Slicer.FindControl<Border>("SlicerBorder")!.Bounds.Width;

        public Rig(int buckets = 48)
        {
            Window = new Window { Content = Slicer, Width = 816, Height = 300 };
            Window.Show();
            Settle(Window);
            Slicer.LoadData(Hours(buckets), "cpu");
            Settle(Window);
            Slicer.RangeChanged += (_, _) => Fired++;
        }

        /// <summary>A point in the slicer canvas, translated to window coordinates.</summary>
        public Point At(double x, double y = 60) =>
            Slicer.FindControl<Canvas>("SlicerCanvas")!.TranslatePoint(new Point(x, y), Window)!.Value;

        public void Click(string buttonName) =>
            Slicer.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        public void Dispose() => Window.Close();
    }

    private static void AssertNear(DateTime expected, DateTime? actual)
    {
        Assert.NotNull(actual);
        Assert.True(Math.Abs((expected - actual!.Value).TotalSeconds) < 2,
            $"expected {expected:O}, got {actual:O}");
    }

    // ---- One bucket ---------------------------------------------------------------------------------

    /// <summary>
    /// A database whose Query Store was just turned on has one bucket. It shows across the box with its
    /// time, with nothing to drag or zoom, and the selected range is that bucket (#965).
    /// </summary>
    [Fact]
    public void OneBucketIsShownAcrossTheBox_AndCannotBeDraggedOrZoomed()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig(buckets: 1);
            var canvas = rig.Slicer.FindControl<Canvas>("SlicerCanvas")!;

            var line = Assert.Single(canvas.Children.OfType<Avalonia.Controls.Shapes.Path>(), p => p.Stroke != null);
            Assert.Equal(rig.Width, line.Data!.Bounds.Width, 1.0);
            var label = Assert.Single(canvas.Children.OfType<TextBlock>());
            Assert.Matches(@"^\d\d.\d\d \d\d.\d\d$", label.Text);
            Assert.NotEqual("", rig.Slicer.FindControl<TextBlock>("MetricLabel")!.Text);
            Assert.DoesNotContain(canvas.Children.OfType<Control>(), c => c.Cursor != null);

            /* With one bucket a drag, a zoom or an arrow key ends where it started, so the range alone
               does not show that the bar ignored it. A bar that took the input also changes the pointer
               or keeps the event from the window. */
            var pressesPassedOn = 0;
            var wheelsPassedOn = 0;
            var keysPassedOn = 0;
            rig.Window.PointerPressed += (_, _) => pressesPassedOn++;
            rig.Window.PointerWheelChanged += (_, _) => wheelsPassedOn++;
            rig.Window.KeyDown += (_, _) => keysPassedOn++;

            rig.Window.MouseMove(rig.At(2));
            Assert.Null(canvas.Cursor);
            var drawn = canvas.Children.ToArray();
            rig.Window.MouseDown(rig.At(2), MouseButton.Left);
            rig.Window.MouseMove(rig.At(0.5 * rig.Width));
            Assert.Equal(drawn, canvas.Children.ToArray());
            Assert.Equal(1, pressesPassedOn);
            rig.Window.MouseUp(rig.At(0.5 * rig.Width), MouseButton.Left);

            rig.Window.MouseWheel(rig.At(0.5 * rig.Width), new Vector(0, 1), RawInputModifiers.Control);
            Assert.Equal(1, wheelsPassedOn);

            Assert.True(canvas.Focus());
            rig.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.Equal(1, keysPassedOn);

            Assert.Equal(0, rig.Fired);
            AssertNear(Epoch, rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(1), rig.Slicer.SelectionEnd);
        });
    }

    /// <summary>
    /// With one bucket a quick range or a custom range has nothing to pick. A button that lit all the
    /// same changed what the next load selected (#970).
    /// </summary>
    [Fact]
    public void WithOneBucketAQuickRangeCannotBeClicked()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig(buckets: 1);
            var lit = rig.Slicer.ActiveFilterTag;
            var button = rig.Slicer.FindControl<Button>("QF_3")!;
            var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), rig.Window)!.Value;

            rig.Window.MouseDown(at, MouseButton.Left);
            rig.Window.MouseUp(at, MouseButton.Left);

            Assert.Equal(lit, rig.Slicer.ActiveFilterTag);
            Assert.False(button.IsEffectivelyEnabled);
            Assert.False(rig.Slicer.FindControl<Button>("QF_Custom")!.IsEffectivelyEnabled);

            rig.Slicer.LoadData(Hours(48), "cpu", rig.Slicer.SelectionStart, rig.Slicer.SelectionEnd);
            Assert.True(button.IsEffectivelyEnabled);
        });
    }

    // ---- Dragging uses the press-time range --------------------------------------------------------

    /// <summary>
    /// The handle follows the press-time position plus the total movement, however many moves it took
    /// to get there and whichever way they went on the way. The release then takes in the whole of the
    /// hour it landed in (#822).
    /// </summary>
    [Fact]
    public void DraggingTheStartHandleInStepsLandsOnPressTimeValuePlusTotalMovement()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            var w = rig.Width;
            var pressX = 0.5 * w; // the 24h preset starts at half of 48 buckets

            rig.Window.MouseDown(rig.At(pressX), MouseButton.Left);
            rig.Window.MouseMove(rig.At(pressX - 0.05 * w));
            rig.Window.MouseMove(rig.At(pressX - 0.15 * w));
            rig.Window.MouseMove(rig.At(pressX - 0.10 * w));
            rig.Window.MouseMove(rig.At(pressX - 0.20 * w));
            rig.Window.MouseUp(rig.At(pressX - 0.20 * w), MouseButton.Left);

            AssertNear(Epoch.AddHours(14), rig.Slicer.SelectionStart); // 48 * 0.3 = 14.4
            AssertNear(Epoch.AddHours(48), rig.Slicer.SelectionEnd);
            Assert.Equal(1, rig.Fired);
            Assert.Equal("0", rig.Slicer.ActiveFilterTag);
        });
    }

    [Fact]
    public void DraggingTheMoveBarInStepsKeepsTheSpanAndFollowsTheTotalMovement()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            var w = rig.Width;
            var pressX = 0.75 * w; // inside the selection [0.5, 1], on the move bar

            rig.Window.MouseDown(rig.At(pressX, 5), MouseButton.Left);
            rig.Window.MouseMove(rig.At(pressX - 0.05 * w, 5));
            rig.Window.MouseMove(rig.At(pressX - 0.30 * w, 5));
            rig.Window.MouseMove(rig.At(pressX - 0.10 * w, 5));
            rig.Window.MouseUp(rig.At(pressX - 0.10 * w, 5), MouseButton.Left);

            // 48 * 0.4 = 19.2: the nearest hour, and still 24 hours wide
            AssertNear(Epoch.AddHours(19), rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(43), rig.Slicer.SelectionEnd);
            Assert.Equal(1, rig.Fired);
        });
    }

    // ---- A release that moved nothing does nothing -------------------------------------------------

    [Fact]
    public void AClickOnTheCanvasThatMovesNothingKeepsThePresetAndDoesNotRefetch()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            var w = rig.Width;
            Assert.Equal("24", rig.Slicer.ActiveFilterTag);

            rig.Window.MouseDown(rig.At(0.2 * w), MouseButton.Left);
            rig.Window.MouseUp(rig.At(0.2 * w), MouseButton.Left);

            Assert.Equal(0, rig.Fired);
            Assert.Equal("24", rig.Slicer.ActiveFilterTag);
            AssertNear(Epoch.AddHours(24), rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(48), rig.Slicer.SelectionEnd);
        });
    }

    [Fact]
    public void ATinySelectRectangleIsTreatedAsAClick()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            var w = rig.Width;

            rig.Window.MouseDown(rig.At(0.2 * w), MouseButton.Left);
            rig.Window.MouseMove(rig.At(0.2 * w + 3));
            rig.Window.MouseUp(rig.At(0.2 * w + 3), MouseButton.Left);

            Assert.Equal(0, rig.Fired);
            Assert.Equal("24", rig.Slicer.ActiveFilterTag);
        });
    }

    [Fact]
    public void AHandleGrabbedAndLetGoWithoutMovingDoesNotRefetch()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            var handleX = 0.5 * rig.Width;

            rig.Window.MouseDown(rig.At(handleX), MouseButton.Left);
            rig.Window.MouseUp(rig.At(handleX), MouseButton.Left);

            Assert.Equal(0, rig.Fired);
            Assert.Equal("24", rig.Slicer.ActiveFilterTag);
        });
    }

    /// <summary>The other side of the guard: a real rectangle still applies, fires once and lights Custom.</summary>
    [Fact]
    public void ADraggedSelectRectangleStillAppliesAndFiresOnce()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            var w = rig.Width;

            rig.Window.MouseDown(rig.At(0.1 * w), MouseButton.Left);
            rig.Window.MouseMove(rig.At(0.2 * w));
            rig.Window.MouseMove(rig.At(0.3 * w));
            rig.Window.MouseUp(rig.At(0.3 * w), MouseButton.Left);

            AssertNear(Epoch.AddHours(4), rig.Slicer.SelectionStart); // 48 * 0.1 = 4.8
            AssertNear(Epoch.AddHours(15), rig.Slicer.SelectionEnd);  // 48 * 0.3 = 14.4
            Assert.Equal(1, rig.Fired);
            Assert.Equal("0", rig.Slicer.ActiveFilterTag);
        });
    }

    // ---- A preset survives a refresh; a handed-in range does too -----------------------------------

    /// <summary>
    /// With "3h" lit, a reload that carries the old range and brings one more hour of data has to
    /// slide the window to the new end. Before the fix the old end mapped onto the new bucket
    /// boundary and the newest hour never showed, with the button still lit.
    /// </summary>
    [Fact]
    public void ARefreshWithAPresetLitSlidesTheWindowToTheNewestHour()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            rig.Click("QF_3");
            AssertNear(Epoch.AddHours(45), rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(48), rig.Slicer.SelectionEnd);

            rig.Slicer.LoadData(Hours(49), "cpu", rig.Slicer.SelectionStart, rig.Slicer.SelectionEnd);

            AssertNear(Epoch.AddHours(46), rig.Slicer.SelectionStart);
            AssertNear(Epoch.AddHours(49), rig.Slicer.SelectionEnd);
            Assert.Equal("3", rig.Slicer.ActiveFilterTag);
        });
    }

    [Fact]
    public void ARefreshAfterADragKeepsTheCustomRange()
    {
        HeadlessUi.Run(() =>
        {
            using var rig = new Rig();
            var w = rig.Width;
            rig.Window.MouseDown(rig.At(0.1 * w), MouseButton.Left);
            rig.Window.MouseMove(rig.At(0.2 * w));
            rig.Window.MouseMove(rig.At(0.3 * w));
            rig.Window.MouseUp(rig.At(0.3 * w), MouseButton.Left);
            var start = rig.Slicer.SelectionStart;
            var end = rig.Slicer.SelectionEnd;

            rig.Slicer.LoadData(Hours(49), "cpu", start, end);

            AssertNear(start!.Value, rig.Slicer.SelectionStart);
            AssertNear(end!.Value, rig.Slicer.SelectionEnd);
            Assert.Equal("0", rig.Slicer.ActiveFilterTag);
        });
    }

    /// <summary>
    /// The Overview drill-down hands the grid's slicer a range before it has any data, while the
    /// settings default (a preset) is still the lit tag. That range must be restored, not replaced by
    /// the preset, and it must stay through the next refresh.
    /// </summary>
    [Fact]
    public void ARangeHandedInBeforeTheFirstLoadIsRestoredNotReplacedByThePreset()
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            var window = new Window { Content = slicer, Width = 816, Height = 300 };
            window.Show();
            try
            {
                Settle(window);
                Assert.Equal("24", slicer.ActiveFilterTag); // the settings default, before any selection

                var from = Epoch.AddHours(10);
                var to = Epoch.AddHours(20);
                slicer.LoadData(Hours(48), "cpu", from, to);

                AssertNear(from, slicer.SelectionStart);
                AssertNear(to, slicer.SelectionEnd);
                Assert.Equal("0", slicer.ActiveFilterTag); // a custom range, so no preset button is lit

                slicer.LoadData(Hours(49), "cpu", slicer.SelectionStart, slicer.SelectionEnd);

                AssertNear(from, slicer.SelectionStart);
                AssertNear(to, slicer.SelectionEnd);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- A restored range on longer buckets ----------------------------------------------------------

    /// <summary>
    /// A range from the hourly Overview on a chart of three whole days is every day that it touches,
    /// which is what the queries read, and the first or last day when it is outside all of them (#1054).
    /// </summary>
    [Theory]
    [InlineData(10, 13, 0, 24)]
    [InlineData(34, 37, 24, 48)]
    [InlineData(22, 25, 0, 48)]
    [InlineData(23, 26, 0, 48)]
    [InlineData(-5, -2, 0, 24)]
    [InlineData(80, 83, 48, 72)]
    [InlineData(0, 48, 0, 48)]
    [InlineData(13, 37, 0, 48)] // 24 hours at 12:30
    [InlineData(12, 60, 0, 72)]
    public void ARestoredRangeIsRoundedOutwardToWholeBuckets(int from, int to, int start, int end)
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            var days = Enumerable.Range(0, 3).Select(d => new QueryStoreTimeSlice
                { IntervalStartUtc = Epoch.AddDays(d), BucketMinutes = 1440, TotalCpu = 100 }).ToList();

            slicer.LoadData(days, "cpu", Epoch.AddHours(from), Epoch.AddHours(to));

            AssertNear(Epoch.AddHours(start), slicer.SelectionStart);
            AssertNear(Epoch.AddHours(end), slicer.SelectionEnd);
        });
    }

    // ---- The handles of a narrow selection -----------------------------------------------------------

    /// <summary>
    /// One hour, or a day, of 60 days: both handles are in reach of a press at either edge, and the
    /// nearer one moves (#1054).
    /// </summary>
    [Theory]
    [InlineData(700, 701)]
    [InlineData(700, 724)]
    [InlineData(1416, 1440)] // ends at the right edge of the box
    public void OnANarrowSelectionEachEdgeCanBeDragged(int from, int to)
    {
        HeadlessUi.Run(() =>
        {
            foreach (var right in new[] { false, true })
            {
                var slicer = new TimeRangeSlicerControl();
                var window = new Window { Content = slicer, Width = 816, Height = 300 };
                try
                {
                    window.Show();
                    Settle(window);
                    slicer.LoadData(Hours(1440), "cpu", Epoch.AddHours(from), Epoch.AddHours(to));
                    Settle(window);
                    var width = slicer.FindControl<Border>("SlicerBorder")!.Bounds.Width;
                    Point At(double x) => slicer.FindControl<Canvas>("SlicerCanvas")!
                        .TranslatePoint(new Point(x, 60), window)!.Value;

                    // At the right edge of the box the end can only go left, so the press is inside there.
                    var atBoxEdge = to == 1440;
                    var x = right ? width * to / 1440 + (atBoxEdge ? -2 : 2) : width * from / 1440 - 2;
                    var by = right && !atBoxEdge ? 50 : right ? -5 : -50;
                    window.MouseDown(At(x), MouseButton.Left);
                    window.MouseMove(At(x + by));
                    window.MouseUp(At(x + by), MouseButton.Left);

                    if (right)
                    {
                        AssertNear(Epoch.AddHours(from), slicer.SelectionStart);
                        Assert.NotEqual(Epoch.AddHours(to), slicer.SelectionEnd);
                    }
                    else
                    {
                        Assert.True(slicer.SelectionStart < Epoch.AddHours(from));
                        AssertNear(Epoch.AddHours(to), slicer.SelectionEnd);
                    }
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }

    /// <summary>
    /// Arrow keys keep a selection on the bucket edges. When it drifted by a rounding step, a drag of
    /// the handle at the edge of the box had a minimum above its maximum, and threw (#1054).
    /// </summary>
    [Theory]
    [InlineData(48, 43, true)]
    [InlineData(24, 12, false)]
    public void AHandleCanBeDraggedAfterArrowKeysMovedTheRangeToTheEdge(int buckets, int from, bool right)
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            var window = new Window { Content = slicer, Width = 816, Height = 300 };
            try
            {
                window.Show();
                Settle(window);
                slicer.LoadData(Hours(buckets), "cpu", Epoch.AddHours(from), Epoch.AddHours(from + 1));
                Settle(window);
                var canvas = slicer.FindControl<Canvas>("SlicerCanvas")!;
                Assert.True(canvas.Focus());
                var last = right ? buckets - 1 : 0;
                for (var i = 0; i < Math.Abs(last - from); i++)
                    window.KeyPress(right ? Key.Right : Key.Left, RawInputModifiers.None,
                        right ? PhysicalKey.ArrowRight : PhysicalKey.ArrowLeft, null);
                AssertNear(Epoch.AddHours(last), slicer.SelectionStart);
                AssertNear(Epoch.AddHours(last + 1), slicer.SelectionEnd);

                var x = right ? slicer.FindControl<Border>("SlicerBorder")!.Bounds.Width - 2 : 2;
                Point At(double at) => canvas.TranslatePoint(new Point(at, 60), window)!.Value;
                var to = right ? x - 5 : x + 5;
                window.MouseDown(At(x), MouseButton.Left);
                window.MouseMove(At(to));
                window.MouseUp(At(to), MouseButton.Left);

                AssertNear(Epoch.AddHours(last), slicer.SelectionStart);
                AssertNear(Epoch.AddHours(last + 1), slicer.SelectionEnd);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- Day lines at midnight in the display zone -------------------------------------------------

    private static Func<DateTime, DateTime> Zone(TimeSpan offset)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", offset, "test", "test");
        return utc => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
    }

    private static List<DateTime> HourStarts(int count) =>
        Enumerable.Range(0, count).Select(i => Epoch.AddHours(i)).ToList();

    [Fact]
    public void DayLinesFallOnMidnightInTheDisplayZoneNotOnUtcMidnight()
    {
        // US Eastern, standard time: local midnight is 05:00 UTC, so 2026-01-01 05:00 and 2026-01-02 05:00.
        Assert.Equal(new[] { 5, 29 }, DayBoundaries.Indices(HourStarts(48), Zone(TimeSpan.FromHours(-5))).ToArray());
        // UTC+10: local midnight is 14:00 UTC, so 2026-01-01 14:00 and 2026-01-02 14:00.
        Assert.Equal(new[] { 14, 38 }, DayBoundaries.Indices(HourStarts(48), Zone(TimeSpan.FromHours(10))).ToArray());
    }

    [Fact]
    public void WithAHalfHourOffsetTheLineIsOnTheFirstBucketOfTheNewDate()
    {
        // +5:30: 19:00 UTC is 00:30 local, the first bucket that starts on the new date.
        Assert.Equal(new[] { 19, 43 }, DayBoundaries.Indices(HourStarts(48), Zone(new TimeSpan(5, 30, 0))).ToArray());
    }

    [Fact]
    public void WithAHalfHourOffsetAndHalfHourBucketsTheLineIsOnLocalMidnightItself()
    {
        // +5:30: local midnight is 18:30 UTC. With half-hour buckets one starts exactly there, so the
        // line sits on local midnight itself: Epoch 00:00 + 18.5 h is bucket 37, and the next one is 85.
        var starts = Enumerable.Range(0, 96).Select(i => Epoch.AddMinutes(30 * i)).ToList();
        var lines = DayBoundaries.Indices(starts, Zone(new TimeSpan(5, 30, 0)));

        Assert.Equal(new[] { 37, 85 }, lines.ToArray());
        Assert.All(lines, i => Assert.Equal(new TimeSpan(18, 30, 0), starts[i].TimeOfDay));
    }

    /// <summary>
    /// A zone with US Eastern's rule: UTC-5, and one hour more from the second Sunday of March at 02:00
    /// to the first Sunday of November at 02:00 local time.
    /// </summary>
    private static Func<DateTime, DateTime> EasternWithDaylightSaving()
    {
        var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
        var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1), start, end);
        var zone = TimeZoneInfo.CreateCustomTimeZone(
            "test-dst", TimeSpan.FromHours(-5), "test-dst", "test-std", "test-dst", new[] { rule });
        return utc => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
    }

    [Fact]
    public void ADaylightSavingSpringForwardDayGetsOneLineAndNoneIsDoubledOrMissing()
    {
        // 2026-03-08 is the 23-hour day: local midnight is 05:00 UTC (UTC-5) and the next one is 04:00 UTC
        // (UTC-4, after the clocks moved at 07:00 UTC). Buckets start 2026-03-07 12:00 UTC.
        var begin = new DateTime(2026, 3, 7, 12, 0, 0, DateTimeKind.Utc);
        var starts = Enumerable.Range(0, 60).Select(i => begin.AddHours(i)).ToList();

        var lines = DayBoundaries.Indices(starts, EasternWithDaylightSaving());

        Assert.Equal(
            new[] { new DateTime(2026, 3, 8, 5, 0, 0), new DateTime(2026, 3, 9, 4, 0, 0) },
            lines.Select(i => starts[i]).ToArray());
    }

    [Fact]
    public void ADaylightSavingFallBackDayGetsOneLineAndNoneIsDoubledOrMissing()
    {
        // 2026-11-01 is the 25-hour day: its 01:00 local happens twice (05:00 and 06:00 UTC) and must not
        // draw a second line. Local midnight is 04:00 UTC (UTC-4) and the next one is 05:00 UTC (UTC-5).
        var begin = new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc);
        var starts = Enumerable.Range(0, 60).Select(i => begin.AddHours(i)).ToList();

        var lines = DayBoundaries.Indices(starts, EasternWithDaylightSaving());

        Assert.Equal(
            new[] { new DateTime(2026, 11, 1, 4, 0, 0), new DateTime(2026, 11, 2, 5, 0, 0) },
            lines.Select(i => starts[i]).ToArray());
    }

    [Fact]
    public void InUtcTheLinesAreWhereTheyAlwaysWere()
    {
        Assert.Equal(new[] { 24 }, DayBoundaries.Indices(HourStarts(48), Zone(TimeSpan.Zero)).ToArray());
    }

    /// <summary>
    /// The ribbon itself, through the display-mode seam it has: Server mode with a fixed offset. Its
    /// dashed day lines have to sit on the bucket edges the helper picks, which are the ones its
    /// date labels sit on.
    /// </summary>
    [Fact]
    public void TheWaitRibbonDrawsItsDayLinesAtMidnightOfTheDisplayMode()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            TimeDisplayHelper.Current = TimeDisplayMode.Server;
            var ribbon = new WaitStatsRibbonControl { ServerOffset = new ServerUtcOffset { Minutes = -300 } };
            var window = new Window { Content = ribbon, Width = 816, Height = 200 };
            window.Show();
            try
            {
                var data = new List<WaitCategoryTimeSlice>
                {
                    new() { IntervalStartUtc = Epoch, BucketMinutes = 60, WaitCategory = 1, WaitCategoryDesc = "CPU", WaitRatio = 1.0 },
                    new() { IntervalStartUtc = Epoch.AddHours(47), BucketMinutes = 60, WaitCategory = 1, WaitCategoryDesc = "CPU", WaitRatio = 1.0 },
                };
                ribbon.SetData(data);
                Settle(window);
                ribbon.SetData(data);

                var canvas = ribbon.FindControl<Canvas>("RibbonCanvas")!;
                var stepX = ribbon.FindControl<Border>("RibbonBorder")!.Bounds.Width / 48;
                var dayLines = canvas.Children.OfType<Line>()
                    .Where(l => l.StrokeDashArray is { Count: 2 } d && d[0] == 4 && d[1] == 4)
                    .Select(l => l.StartPoint.X)
                    .OrderBy(x => x)
                    .ToList();

                Assert.Equal(2, dayLines.Count);
                Assert.Equal(5 * stepX, dayLines[0], 6);
                Assert.Equal(29 * stepX, dayLines[1], 6);

                var labels = canvas.Children.OfType<TextBlock>().Select(t => t.Text).ToList();
                // 05:00 UTC on Jan 1 is 00:00 on Jan 1 at -5, and its label is the new day, not the one ending
                Assert.Contains("01/01", labels);
                Assert.Contains("01/02", labels);
                Assert.DoesNotContain("12/31", labels);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
                window.Close();
            }
        });
    }
}
