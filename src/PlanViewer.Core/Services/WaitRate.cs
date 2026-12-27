using System;
using System.Collections.Generic;

namespace PlanViewer.Core.Services;

/// <summary>The average on the wait charts, in wait seconds per second of the time they show.</summary>
public static class WaitRate
{
    /// <summary>
    /// All the wait time over all the time from start to end, so that quiet time counts as zero and
    /// every bucket counts by its length. Zero for a range with no time in it.
    /// </summary>
    public static double Average(double totalSeconds, DateTime start, DateTime end) =>
        end > start ? totalSeconds / (end - start).TotalSeconds : 0;

    /// <summary>
    /// The time that the waits read for a range are from. The queries read whole intervals, so it is
    /// that of the buckets the range overlaps, or the range itself while no buckets are known. It ends
    /// at the time of the read when the last bucket is still open.
    /// </summary>
    /// <param name="buckets">The buckets the range overlaps, in time order.</param>
    /// <param name="readAt">The server's clock at the read, in UTC.</param>
    public static (DateTime Start, DateTime End) TimeCovered(
        IReadOnlyList<(DateTime Start, TimeSpan Length)> buckets, DateTime startUtc, DateTime endUtc, DateTime readAt)
    {
        var start = buckets.Count > 0 ? buckets[0].Start : startUtc;
        var end = buckets.Count > 0 ? buckets[^1].Start + buckets[^1].Length : endUtc;
        /* The last bucket has started, so a clock that reads earlier than that says nothing. */
        var lastStart = buckets.Count > 0 ? buckets[^1].Start : startUtc;
        return (start, readAt > lastStart && readAt < end ? readAt : end);
    }
}
