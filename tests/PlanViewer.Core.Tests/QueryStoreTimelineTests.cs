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
}
