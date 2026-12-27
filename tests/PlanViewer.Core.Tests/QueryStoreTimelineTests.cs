using System;
using System.Linq;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The buckets a Query Store chart puts on its time axis (#911).</summary>
public class QueryStoreTimelineTests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(new[] { 0, 1, 4 }, new[] { 0, 1, 2, 3, 4 })]
    [InlineData(new[] { 0, 24, 72 }, new[] { 0, 24, 48, 72 })]     // a daily interval
    [InlineData(new[] { 0, 120 }, new[] { 0, 24, 48, 72, 96, 120 })] // no interval is longer than a day
    [InlineData(new[] { 0, 2, 5 }, new[] { 0, 2, 5 })]             // no room for an empty step before the next
    [InlineData(new[] { 4, 0, 1 }, new[] { 0, 1, 2, 3, 4 })]
    [InlineData(new[] { 7 }, new[] { 7 })]
    [InlineData(new int[0], new int[0])]
    public void TheGapsAreFilledAtTheStepOfTheData(int[] read, int[] drawn)
    {
        var starts = read.Select(h => Epoch.AddHours(h)).ToList();

        var filled = QueryStoreTimeline.FillGaps(starts, t => t, t => t, QueryStoreTimeline.BucketStep(starts));

        Assert.Equal(drawn.Select(h => Epoch.AddHours(h)), filled);
        Assert.All(filled, t => Assert.Equal(DateTimeKind.Utc, t.Kind));
    }

    // A bucket is written as (hour after the epoch, minutes its intervals reach past the hour's start).

    [Theory]
    // Hourly, then daily: one bucket a day from the change on, and the quiet hours before it.
    [InlineData(new[] { 21, 60, 23, 60, 24, 1440, 48, 1440, 96, 1440 }, new[] { 21, 22, 23, 24, 48, 72, 96 })]
    // The daily interval that began at the change was cut short and starts mid-day.
    [InlineData(new[] { 13, 60, 15, 540, 24, 1440, 48, 1440 }, new[] { 13, 14, 15, 24, 48 })]
    // Daily, cut short by a change to hourly at 10:00.
    [InlineData(new[] { 0, 600, 10, 60, 13, 60 }, new[] { 0, 10, 11, 12, 13 })]
    // Daily, then quiet days, then hourly: empty days, and empty hours from midnight on.
    [InlineData(new[] { 0, 1440, 75, 60 }, new[] { 0, 24, 48, 72, 73, 74, 75 })]
    // An hour that began with short intervals and ended in a daily one (#989): the query gives it
    // the minutes from the hour to midnight, here 600 for 14:00.
    [InlineData(new[] { 13, 60, 14, 600, 24, 1440, 48, 1440 }, new[] { 13, 14, 24, 48 })]
    public void EachStretchOfAChangedIntervalHasItsOwnStep(int[] read, int[] drawn)
    {
        Assert.Equal(drawn.Select(h => Epoch.AddHours(h)), Filled(read));
    }

    [Fact]
    public void WhereDatabasesDifferTheShortestStepHoldsUntilItsDatabaseChanges()
    {
        var daily = new[] { 0, 1440, 24, 1440, 48, 1440, 96, 1440 };

        // Hourly from end to end, and quiet after its first hours: every hour is on the axis.
        var hourly = Filled(daily, [1, 60, 3, 60]);
        Assert.Equal(Enumerable.Range(0, 97).Select(h => Epoch.AddHours(h)), hourly);

        // It changes to a daily interval at hour 24: a bucket a day from there.
        var changed = Filled(daily, [1, 60, 3, 60, 24, 1440]);
        Assert.Equal(
            Enumerable.Range(0, 25).Concat([48, 72, 96]).Select(h => Epoch.AddHours(h)), changed);
    }

    [Fact]
    public void ABucketCutShortStandsForTheTimeUpToTheNextOne()
    {
        Func<DateTime, TimeSpan> daily = _ => TimeSpan.FromDays(1);

        Assert.Equal(TimeSpan.FromHours(9), QueryStoreTimeline.BucketLength(Epoch.AddHours(15), Epoch.AddHours(24), daily));
        Assert.Equal(TimeSpan.FromDays(1), QueryStoreTimeline.BucketLength(Epoch, Epoch.AddHours(48), daily));
        Assert.Equal(TimeSpan.FromDays(1), QueryStoreTimeline.BucketLength(Epoch, null, daily));
    }

    /// <summary>The axis of the sum of the databases' buckets, in hours after the epoch.</summary>
    private static System.Collections.Generic.List<DateTime> Filled(params int[][] databases)
    {
        var buckets = databases
            .Select(d => d.Chunk(2).Select(b => (Start: Epoch.AddHours(b[0]), BucketMinutes: (int?)b[1])).ToList())
            .ToList();

        return QueryStoreTimeline.FillGaps(
            buckets.SelectMany(d => d).Select(b => b.Start).Distinct(), t => t, t => t,
            QueryStoreTimeline.StepAt(buckets));
    }
}
