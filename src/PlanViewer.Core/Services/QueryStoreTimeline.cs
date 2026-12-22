using System;
using System.Collections.Generic;
using System.Linq;

namespace PlanViewer.Core.Services;

/// <summary>
/// The time axis of the Query Store charts. The queries return only the buckets that have data, so
/// an axis built from them alone leaves the quiet hours out (#911). The empty buckets added here are
/// for drawing: they are in no fetch and no total.
/// </summary>
public static class QueryStoreTimeline
{
    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    /// <summary>The longest Query Store interval there is (INTERVAL_LENGTH_MINUTES = 1440).</summary>
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    /// <summary>
    /// How far apart the buckets of a chart are: one hour, or, when the Query Store interval is
    /// longer than that, the smallest distance between the buckets, up to a day.
    /// </summary>
    public static TimeSpan BucketStep(IEnumerable<DateTime> bucketStarts)
    {
        var ordered = bucketStarts.Distinct().OrderBy(t => t).ToList();
        var smallest = OneDay;
        for (var i = 1; i < ordered.Count; i++)
        {
            var distance = ordered[i] - ordered[i - 1];
            if (distance < smallest)
                smallest = distance;
        }
        return smallest < OneHour ? OneHour : smallest;
    }

    /// <summary>
    /// The buckets in time order, with an empty one for each step between two of them that has
    /// none. Nothing is added before the first or after the last.
    /// </summary>
    public static List<T> FillGaps<T>(
        IEnumerable<T> buckets, Func<T, DateTime> startOf, Func<DateTime, T> empty, TimeSpan step)
    {
        var filled = new List<T>();
        foreach (var bucket in buckets.OrderBy(startOf))
        {
            if (filled.Count > 0)
            {
                var next = startOf(bucket);
                for (var t = startOf(filled[^1]) + step; t + step <= next; t += step)
                    filled.Add(empty(t));
            }
            filled.Add(bucket);
        }
        return filled;
    }
}
