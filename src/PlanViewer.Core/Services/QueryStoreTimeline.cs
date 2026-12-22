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
    /// How far apart the buckets of a chart are at each time, from the interval minutes that each
    /// database's buckets carry: one hour for 60 or less, else one day. 1440 is the only interval
    /// longer than an hour, so a value in between is a daily one that was cut short or that started
    /// part way through a day. A database whose interval changed keeps the old step until its first
    /// bucket with the new one (#920). Where databases differ, the shortest step wins. With no value
    /// at all the step is guessed from the bucket starts.
    /// </summary>
    public static Func<DateTime, TimeSpan> StepAt(
        IEnumerable<IEnumerable<(DateTime Start, int? IntervalMinutes)>> databases)
    {
        var all = databases.Select(d => d.ToList()).ToList();
        var histories = all.Select(StepChanges).Where(changes => changes.Count > 0).ToList();

        if (histories.Count == 0)
        {
            var guess = BucketStep(all.SelectMany(d => d).Select(b => b.Start));
            return _ => guess;
        }

        /* A database's step at a time is that of its last change by then, or of its first one. */
        return time => histories.Min(changes =>
            changes[Math.Max(0, changes.FindLastIndex(c => c.Start <= time))].Step);
    }

    /// <summary>One database's first step, and each bucket where the step is another one, in time order.</summary>
    private static List<(DateTime Start, TimeSpan Step)> StepChanges(
        List<(DateTime Start, int? IntervalMinutes)> buckets)
    {
        var changes = new List<(DateTime Start, TimeSpan Step)>();
        foreach (var (start, minutes) in buckets.OrderBy(b => b.Start))
        {
            if (minutes == null)
                continue;

            var step = minutes <= OneHour.TotalMinutes ? OneHour : OneDay;
            if (changes.Count == 0 || changes[^1].Step != step)
                changes.Add((start, step));
        }
        return changes;
    }

    /// <summary>
    /// The time one bucket on the axis stands for: the step there, or less where the next bucket
    /// starts sooner, as it does after an interval that a change of length cut short.
    /// </summary>
    /// <param name="intervalMinutes">
    /// The bucket's own interval minutes. Until a later bucket has data, only this says that a
    /// change of interval cut the open day short. An hour or less is not read: a bucket is then an
    /// hour, which can hold several intervals.
    /// </param>
    public static TimeSpan BucketLength(
        DateTime start, DateTime? next, Func<DateTime, TimeSpan> stepAt, int? intervalMinutes = null)
    {
        var length = stepAt(start);
        if (next - start is { } distance && distance < length)
            length = distance;
        return intervalMinutes is int minutes && minutes > OneHour.TotalMinutes && minutes < length.TotalMinutes
            ? TimeSpan.FromMinutes(minutes)
            : length;
    }

    /// <summary>
    /// The guess, for buckets with no interval length: one hour, or, when all of them are further
    /// apart than that, the smallest distance between them, up to a day.
    /// </summary>
    public static TimeSpan BucketStep(IEnumerable<DateTime> bucketStarts)
    {
        var ordered = bucketStarts.Distinct().OrderBy(t => t).ToList();
        if (ordered.Count < 2)
            return OneHour;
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
        IEnumerable<T> buckets, Func<T, DateTime> startOf, Func<DateTime, T> empty, TimeSpan step) =>
        FillGaps(buckets, startOf, empty, _ => step);

    /// <summary>
    /// The same where the step differs along the axis. A gap is filled at the step it starts with,
    /// and what that leaves before the next bucket at the step of that bucket.
    /// </summary>
    public static List<T> FillGaps<T>(
        IEnumerable<T> buckets, Func<T, DateTime> startOf, Func<DateTime, T> empty,
        Func<DateTime, TimeSpan> stepAt)
    {
        var filled = new List<T>();
        foreach (var bucket in buckets.OrderBy(startOf))
        {
            if (filled.Count > 0)
            {
                var previous = startOf(filled[^1]);
                var next = startOf(bucket);
                for (var t = previous + stepAt(previous); ;)
                {
                    var step = t + stepAt(t) <= next ? stepAt(t) : stepAt(next);
                    if (t + step > next)
                        break;
                    filled.Add(empty(t));
                    t += step;
                }
            }
            filled.Add(bucket);
        }
        return filled;
    }
}
