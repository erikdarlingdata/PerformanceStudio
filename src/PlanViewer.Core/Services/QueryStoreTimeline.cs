using System;
using System.Collections.Generic;
using System.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// The time axis of the Query Store charts. The queries return only the buckets that have data, so
/// an axis built from them alone leaves the quiet hours out (#911). The empty buckets added here are
/// for drawing: they are in no fetch and no total.
/// <para>One rule for a bucket, for every chart (#1012). It starts at the hour its intervals
/// started in. Its data covers <see cref="Coverage"/> from there, and a rate is its total divided
/// by that. On the axis it takes <see cref="BucketLength"/>: the step there, or less where the next
/// bucket or the end of its own intervals comes sooner.</para>
/// <para>Where databases share one axis, as on the Overview's time slicer, a total whose data covers
/// more than its place there is shared over the places it covers (<see cref="Spread"/>).</para>
/// </summary>
public static class QueryStoreTimeline
{
    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    /// <summary>The longest Query Store interval there is (INTERVAL_LENGTH_MINUTES = 1440).</summary>
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    /// <summary>
    /// The time a bucket's data covers: an hour, or up to where the last of its intervals ends when
    /// that is later. The open interval counts at its full length, as on the wait ribbon.
    /// </summary>
    /// <param name="bucketMinutes">The minutes from the bucket's hour to the end of its last interval.</param>
    public static TimeSpan Coverage(int? bucketMinutes) =>
        bucketMinutes is int minutes && minutes > OneHour.TotalMinutes ? TimeSpan.FromMinutes(minutes) : OneHour;

    /// <summary>
    /// The databases' buckets, with each one that is longer than its place on their common axis
    /// cut into those places, each with the part of the totals that its time is of the whole. So a
    /// daily database beside an hourly one is not drawn as a day's work in one hour, and the bars
    /// still add up to the same totals (#1012). The open interval is shared up to the end of the
    /// current hour, not over hours to come. Every other bucket comes back as it was.
    /// </summary>
    /// <param name="stepAt">The steps of the common axis, from <see cref="StepAt"/>.</param>
    /// <param name="currentHourEnd">The end of the server's current hour, in UTC.</param>
    public static List<DatabaseTimeSlice> Spread(
        IReadOnlyCollection<DatabaseTimeSlice> slices, Func<DateTime, TimeSpan> stepAt, DateTime currentHourEnd)
    {
        var starts = slices.Select(s => s.IntervalStartUtc).Distinct().OrderBy(t => t).ToList();
        var spread = new List<DatabaseTimeSlice>();
        foreach (var slice in slices)
        {
            var start = slice.IntervalStartUtc;
            var end = start + Coverage(slice.BucketMinutes);
            /* A clock that reads earlier than the bucket's start says nothing about it. */
            if (currentHourEnd > start && currentHourEnd < end)
                end = currentHourEnd;

            var places = new List<(DateTime From, DateTime To)>();
            for (var from = start; from < end;)
            {
                var found = starts.BinarySearch(from);
                var later = found >= 0 ? found + 1 : ~found;
                var length = BucketLength(from, later < starts.Count ? starts[later] : null, stepAt);
                places.Add((from, from + length < end ? from + length : end));
                from += length;
            }

            if (places.Count == 1)
            {
                spread.Add(slice);
                continue;
            }

            /* Executions are whole numbers: each place gets what the running total has reached. */
            long executions = 0;
            foreach (var (from, to) in places)
            {
                var share = (to - from) / (end - start);
                var reached = (long)Math.Round(slice.TotalExecutions * ((to - start) / (end - start)));
                spread.Add(new DatabaseTimeSlice
                {
                    DatabaseName = slice.DatabaseName,
                    IntervalStartUtc = from,
                    BucketMinutes = (int)(to - from).TotalMinutes,
                    IsShare = true,
                    TotalCpu = slice.TotalCpu * share,
                    TotalDuration = slice.TotalDuration * share,
                    TotalReads = slice.TotalReads * share,
                    TotalWrites = slice.TotalWrites * share,
                    TotalPhysicalReads = slice.TotalPhysicalReads * share,
                    TotalMemory = slice.TotalMemory * share,
                    TotalExecutions = reached - executions,
                });
                executions = reached;
            }
        }
        return spread;
    }

    /// <summary>
    /// How far apart the buckets of a chart are at each time, from the bucket minutes that each
    /// database's buckets carry: one hour for 60 or less, else one day. 1440 is the only interval
    /// longer than an hour, so a value in between is a daily one that was cut short or that started
    /// part way through a day. A database whose interval changed keeps the old step until its first
    /// bucket with the new one (#920). Where databases differ, the shortest step wins. With no value
    /// at all the step is guessed from the bucket starts.
    /// </summary>
    public static Func<DateTime, TimeSpan> StepAt(
        IEnumerable<IEnumerable<(DateTime Start, int? BucketMinutes)>> databases)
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
        List<(DateTime Start, int? BucketMinutes)> buckets)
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
    /// <param name="bucketMinutes">
    /// The bucket's own minutes. Until a later bucket has data, only this says that a
    /// change of interval cut the open day short. An hour or less is not read: a bucket is then an
    /// hour, which can hold several intervals.
    /// </param>
    public static TimeSpan BucketLength(
        DateTime start, DateTime? next, Func<DateTime, TimeSpan> stepAt, int? bucketMinutes = null)
    {
        var length = stepAt(start);
        if (next - start is { } distance && distance < length)
            length = distance;
        return bucketMinutes is int minutes && minutes > OneHour.TotalMinutes && minutes < length.TotalMinutes
            ? TimeSpan.FromMinutes(minutes)
            : length;
    }

    /// <summary>
    /// The guess, for buckets with no bucket minutes: one hour, or, when all of them are further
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
    /// <param name="minutesOf">
    /// A bucket's own minutes, when it has them. The first empty bucket after it starts where it
    /// ends, so that a daily interval that started part way through a day is followed by one at
    /// midnight.
    /// </param>
    public static List<T> FillGaps<T>(
        IEnumerable<T> buckets, Func<T, DateTime> startOf, Func<DateTime, T> empty, TimeSpan step,
        Func<T, int?>? minutesOf = null) =>
        FillGaps(buckets, startOf, empty, _ => step, minutesOf);

    /// <summary>
    /// The same where the step differs along the axis. A gap is filled at the step it starts with,
    /// and what that leaves before the next bucket at the step of that bucket.
    /// </summary>
    public static List<T> FillGaps<T>(
        IEnumerable<T> buckets, Func<T, DateTime> startOf, Func<DateTime, T> empty,
        Func<DateTime, TimeSpan> stepAt, Func<T, int?>? minutesOf = null)
    {
        var filled = new List<T>();
        foreach (var bucket in buckets.OrderBy(startOf))
        {
            if (filled.Count > 0)
            {
                var previous = startOf(filled[^1]);
                var next = startOf(bucket);
                var end = previous + BucketLength(previous, null, stepAt, minutesOf?.Invoke(filled[^1]));
                for (var t = end; ;)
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
