using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A bucket of the time range bar is as long as its interval: a day with a daily Query Store
/// interval, so a time inside that day is inside the bucket.
/// </summary>
public class TimeRangeSlicerDailyIntervalTests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static QueryStoreTimeSlice Bucket(int hour, int minutes) => new()
    {
        IntervalStartUtc = Epoch.AddHours(hour),
        IntervalMinutes = minutes,
        TotalCpu = 100,
        TotalExecutions = 10,
    };

    private static List<QueryStoreTimeSlice> Days(params int[] days) =>
        days.Select(d => Bucket(d * 24, 1440)).ToList();

    [Theory]
    [InlineData(5, 9)]
    [InlineData(1, 2)]
    [InlineData(23, 24)]
    public void ARangeTypedInsideADayTakesThatDay(int from, int to) =>
        WithSlicer(Days(0, 1, 2), slicer =>
        {
            var applied = Type(slicer, 24 + from, 24 + to);

            Assert.Null(slicer.CurrentRangeValidation);
            Assert.Equal((Epoch.AddDays(1), Epoch.AddDays(2)), applied);
        });

    [Theory]
    [InlineData("QF_3", 2)]
    [InlineData("QF_24", 2)]
    [InlineData("QF_48", 1)]
    [InlineData("QF_168", 0)]
    public void AQuickRangeOfADailyIntervalIsWholeDaysUpToTheEndOfTheLast(string button, int firstDay) =>
        WithSlicer(Days(0, 1, 2), slicer =>
        {
            Click(slicer, button);

            Assert.Equal(Epoch.AddDays(firstDay), slicer.SelectionStart);
            Assert.Equal(Epoch.AddDays(3), slicer.SelectionEnd);
        });

    /// <summary>A range handed in from outside, as the Overview's drill-down does, keeps its times.</summary>
    [Fact]
    public void ARangeHandedInKeepsItsTimesInsideTheDays() =>
        WithSlicer(Days(0, 1, 2), slicer =>
        {
            Assert.Equal(Epoch.AddHours(30), slicer.SelectionStart!.Value, TimeSpan.FromSeconds(1));
            Assert.Equal(Epoch.AddHours(54), slicer.SelectionEnd!.Value, TimeSpan.FromSeconds(1));
        }, Epoch.AddHours(30), Epoch.AddHours(54));

    [Fact]
    public void ADayAfterHoursIsADayAndTheHoursStayHours() =>
        WithSlicer([Bucket(22, 60), Bucket(23, 60), Bucket(24, 1440), Bucket(48, 1440)], slicer =>
        {
            Assert.Equal((Epoch.AddHours(24), Epoch.AddHours(48)), Type(slicer, 36, 37));
            Assert.Equal((Epoch.AddHours(23), Epoch.AddHours(24)), Type(slicer, 23, 24));
        });

    /// <summary>A change to hourly cuts the open day short: it ends where the hours begin.</summary>
    [Fact]
    public void ADayThatHoursFollowEndsWhereTheyBegin() =>
        WithSlicer([Bucket(0, 900), Bucket(15, 60), Bucket(16, 60)], slicer =>
            Assert.Equal((Epoch, Epoch.AddHours(15)), Type(slicer, 10, 11)));

    /// <summary>The same day before the first new hour has data: only its own length says it was cut.</summary>
    [Fact]
    public void ADayCutShortWithNothingAfterItEndsAtItsOwnLength() =>
        WithSlicer([Bucket(0, 1440), Bucket(24, 900)], slicer =>
        {
            Assert.Equal(Epoch.AddHours(39), slicer.SelectionEnd);

            Type(slicer, 40, 41);

            Assert.Equal("There is no data in this range.", slicer.CurrentRangeValidation);
        });

    /// <summary>Intervals shorter than an hour are grouped by the hour, so their length is not the bucket's.</summary>
    [Fact]
    public void AQuarterHourIntervalStillMakesBucketsOfAnHour() =>
        WithSlicer([Bucket(0, 15), Bucket(1, 15)], slicer => Assert.Equal(Epoch.AddHours(2), slicer.SelectionEnd));

    /// <summary>A slicer in a window in UTC mode, with these buckets loaded.</summary>
    private static void WithSlicer(List<QueryStoreTimeSlice> data, Action<TimeRangeSlicerControl> act,
        DateTime? from = null, DateTime? to = null)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var slicer = new TimeRangeSlicerControl();
            var window = new Window { Content = slicer, Width = 1200, Height = 400 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                window.Show();
                window.UpdateLayout();
                slicer.LoadData(data, "cpu", from, to);
                act(slicer);
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
            }
        });
    }

    /// <summary>Types a range in the custom popup, in hours after the first day's midnight, and applies it.</summary>
    private static (DateTime, DateTime) Type(TimeRangeSlicerControl slicer, int fromHour, int toHour)
    {
        Click(slicer, "QF_Custom");
        var from = Epoch.AddHours(fromHour);
        var to = Epoch.AddHours(toHour);
        slicer.FindControl<CalendarDatePicker>("StartDatePicker")!.SelectedDate = from.Date;
        slicer.FindControl<TimePicker>("StartTimePicker")!.SelectedTime = from.TimeOfDay;
        slicer.FindControl<CalendarDatePicker>("EndDatePicker")!.SelectedDate = to.Date;
        slicer.FindControl<TimePicker>("EndTimePicker")!.SelectedTime = to.TimeOfDay;
        Click(slicer, "PopupApplyButton");
        return (slicer.SelectionStart!.Value, slicer.SelectionEnd!.Value);
    }

    private static void Click(TimeRangeSlicerControl slicer, string buttonName) =>
        slicer.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
