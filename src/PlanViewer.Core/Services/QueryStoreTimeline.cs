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
    /// How far apart the buckets of a chart are, from the Query Store interval lengths the buckets
    /// carry: one hour when any is 60 minutes or less, else one day. 1440 is the only longer
    /// interval, so a length in between is a daily one that was cut short. With no length at all
    /// the step is guessed from the bucket starts.
    /// </summary>
    public static TimeSpan BucketStep(IEnumerable<int?> intervalMinutes, IEnumerable<DateTime> bucketStarts)
    {
        var shortest = intervalMinutes.Min(); // nulls are passed over
        if (shortest == null)
            return BucketStep(bucketStarts);
        return shortest <= OneHour.TotalMinutes ? OneHour : OneDay;
    }

    /// <summary>
    /// The guess, for buckets with no interval length: one hour, or, when all of them are further
    /// apart than that, the smallest distance between them, up to a day.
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
