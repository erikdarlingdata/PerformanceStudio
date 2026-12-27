using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

// The night the clocks go back, one wall time happens twice. In 2026 Pacific clocks went from
// 02:00 back to 01:00 on 1 November, at 09:00 UTC, so 01:00 was both 08:00 and 09:00 UTC. The
// custom range popup keeps the UTC it filled its pickers from, and uses it for an end nobody
// changed (#866).
public class TimeRangeSlicerRepeatedHourTests
{
    private static readonly DateTime Night = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(8, 11)] // the start is the first 01:00
    [InlineData(6, 8)]  // the end is the first 01:00
    [InlineData(8, 9)]  // both pickers say 01:00
    public void AnUnchangedRangeIsAppliedAsItWas(int from, int to)
    {
        WithPopup(from, to, (slicer, apply) =>
        {
            var applied = apply();

            Assert.Null(slicer.CurrentRangeValidation);
            Assert.Equal(Night.AddHours(from), applied.StartUtc);
            Assert.Equal(Night.AddHours(to), applied.EndUtc);
        });
    }

    [Fact]
    public void ChangingOneEndLeavesTheOtherAsItWas()
    {
        WithPopup(8, 11, (slicer, apply) =>
        {
            // 04:00 Pacific, after the change: 12:00 UTC.
            slicer.FindControl<TimePicker>("EndTimePicker")!.SelectedTime = TimeSpan.FromHours(4);

            var applied = apply();

            Assert.Equal(Night.AddHours(8), applied.StartUtc);
            Assert.Equal(Night.AddHours(12), applied.EndUtc);
        });
    }

    [Fact]
    public void AfterAModeChangeThePickersAreReadInTheNewMode()
    {
        WithPopup(8, 11, (slicer, apply) =>
        {
            // The pickers say 01:00 and 03:00, which are now UTC times.
            TimeDisplayHelper.Current = TimeDisplayMode.Utc;

            var applied = apply();

            Assert.Equal(Night.AddHours(1), applied.StartUtc);
            Assert.Equal(Night.AddHours(3), applied.EndUtc);
        });
    }

    [Fact]
    public void OpeningThePopupAgainFillsFromTheNewSelection()
    {
        WithPopup(8, 11, (slicer, apply) =>
        {
            slicer.LoadData(Hours(), "cpu", Night.AddHours(6), Night.AddHours(8));
            Click(slicer, "QF_Custom");

            var applied = apply();

            Assert.Equal(Night.AddHours(6), applied.StartUtc);
            Assert.Equal(Night.AddHours(8), applied.EndUtc);
        });
    }

    /// <summary>
    /// The new start reads 01:00 as the old one did, and is an hour earlier. What the pickers were
    /// filled from before must not stand in for it, and reading 01:00 back would give 09:00 UTC.
    /// </summary>
    [Fact]
    public void ARefillWithTheSameWallTimeTakesTheNewUtcTime()
    {
        WithPopup(9, 11, (slicer, apply) =>
        {
            slicer.LoadData(Hours(), "cpu", Night.AddHours(8), Night.AddHours(11));
            Click(slicer, "QF_Custom");

            var applied = apply();

            Assert.Equal(Night.AddHours(8), applied.StartUtc);
            Assert.Equal(Night.AddHours(11), applied.EndUtc);
        });
    }

    /// <summary>
    /// A slicer in Server mode with a range selected and the custom range popup open. The function
    /// passed on clicks Set Time Range and gives the range that click raised.
    /// </summary>
    private static void WithPopup(int from, int to,
        Action<TimeRangeSlicerControl, Func<TimeRangeChangedEventArgs>> act)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            TimeRangeSlicerControl slicer = new()
            {
                ServerOffset = new ServerUtcOffset
                {
                    Minutes = -420,
                    TimeZone = ServerUtcOffsetTimeZoneTests.CustomPacific(),
                },
            };
            var window = new Window { Content = slicer, Width = 1200, Height = 400 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Server;
                window.Show();
                window.UpdateLayout();
                TimeRangeChangedEventArgs? applied = null;
                slicer.LoadData(Hours(), "cpu", Night.AddHours(from), Night.AddHours(to));
                slicer.RangeChanged += (_, e) => applied = e;
                Click(slicer, "QF_Custom");

                act(slicer, () =>
                {
                    // Loading data raises the event too, so only what comes after the click counts.
                    applied = null;
                    Click(slicer, "PopupApplyButton");
                    Assert.True(applied != null, $"Apply raised no range. {slicer.CurrentRangeValidation}");
                    return applied!;
                });
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
            }
        });
    }

    private static List<QueryStoreTimeSlice> Hours() =>
        Enumerable.Range(0, 24).Select(i => new QueryStoreTimeSlice
        {
            IntervalStartUtc = Night.AddHours(i),
            TotalCpu = 100,
            TotalExecutions = 1,
        }).ToList();

    private static void Click(TimeRangeSlicerControl slicer, string buttonName) =>
        slicer.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
