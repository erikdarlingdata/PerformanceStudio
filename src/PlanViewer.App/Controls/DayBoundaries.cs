using System;
using System.Collections.Generic;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

/// <summary>
/// Where the day-change lines on the time charts go. One rule for the slicer's neighbours (the wait
/// ribbon and the Overview wait chart), so a line and the "MM/dd" label beside it always agree with
/// the time axis the user chose.
///
/// <para>The lines used to sit where the UTC hour was 0. The default display mode is Local, so for
/// anyone not on UTC they landed hours away from the day change the labels and the slicer show (five
/// buckets early in US Eastern, ten late in UTC+10). The rule here is the slicer's own: walk the
/// buckets, convert each start to the display time, and put the line on the first bucket whose
/// display date differs from the one before. With an offset that is not a whole number of hours, such
/// as +5:30, the line lands on the first bucket that starts on the new date, the bucket after the one
/// that contains local midnight, which is what the slicer does too.</para>
/// </summary>
internal static class DayBoundaries
{
    /// <summary>
    /// The indexes of the buckets that start a new display-mode day. Index 0 never qualifies: it has
    /// no bucket before it to differ from, and a line there would sit on the chart's own edge.
    /// <paramref name="toDisplay"/> turns a bucket's UTC start into the time the axis shows.
    /// </summary>
    internal static List<int> Indices(IReadOnlyList<DateTime> bucketStartsUtc, Func<DateTime, DateTime> toDisplay)
    {
        var result = new List<int>();
        if (bucketStartsUtc.Count < 2) return result;

        var previous = toDisplay(bucketStartsUtc[0]).Date;
        for (int i = 1; i < bucketStartsUtc.Count; i++)
        {
            var current = toDisplay(bucketStartsUtc[i]).Date;
            if (current != previous) result.Add(i);
            previous = current;
        }
        return result;
    }

    /// <summary>The same, in the user's current display mode and the connection's server offset.</summary>
    internal static List<int> Indices(IReadOnlyList<DateTime> bucketStartsUtc, int serverUtcOffsetMinutes) =>
        Indices(bucketStartsUtc, utc => TimeDisplayHelper.ConvertForDisplay(utc, serverUtcOffsetMinutes));
}
