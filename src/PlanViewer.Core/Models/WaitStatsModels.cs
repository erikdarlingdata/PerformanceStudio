using System;
using System.Collections.Generic;

namespace PlanViewer.Core.Models;

/// <summary>
/// Formats a WaitRatio value using adapted time-based units instead of percentages.
/// WaitRatio is expressed in seconds-of-wait per second-of-wall-clock.
///   - Below 1 s/sec → display as ms/sec  (e.g. "320 ms/sec")
///   - 1 to 60 s/sec → display as s/sec   (e.g. "4.2 s/sec")
///   - Above 60 s/sec → display as min/sec (e.g. "1.5 min/sec")
/// </summary>
public static class WaitRatioFormatter
{
    public static string Format(double waitRatio)
    {
        if (waitRatio < 0) waitRatio = 0;

        /* Each limit is where the number, rounded as it prints, reaches the next unit: 999.5 ms
           prints as "1,000" and 59.95 s as "60.0". */
        var ms = waitRatio * 1000.0;
        if (ms < 999.5)
        {
            return ms < 9.95 ? $"{ms:N1} ms/sec" : $"{ms:N0} ms/sec";
        }
        if (waitRatio < 59.95)
        {
            return $"{waitRatio:N1} s/sec";
        }
        var min = waitRatio / 60.0;
        return $"{min:N1} min/sec";
    }
}

/// <summary>
/// A single wait category aggregated over a time range.
/// WaitRatio is the wait time over the duration of the plan, or over the time of the whole range.
/// </summary>
public class WaitCategoryTotal
{
    public int WaitCategory { get; set; }
    public string WaitCategoryDesc { get; set; } = "";
    public double WaitRatio { get; set; }

    /// <summary>The wait time. Set by the read for the whole range only, which leaves WaitRatio to its caller.</summary>
    public double WaitSeconds { get; set; }
}

/// <summary>
/// One bucket of wait stats for the ribbon chart: an hour, or the interval when that is longer.
/// WaitRatio = SUM(total_query_wait_time_ms) / the bucket's length in ms.
/// </summary>
public class WaitCategoryTimeSlice
{
    public DateTime IntervalStartUtc { get; set; }

    /// <summary>
    /// How far past the start of the bucket's hour its Query Store intervals reach, in minutes: 60 or
    /// less for hourly and shorter ones, more for a daily one. Null when not read.
    /// </summary>
    public int? BucketMinutes { get; set; }

    public int WaitCategory { get; set; }
    public string WaitCategoryDesc { get; set; } = "";
    public double WaitRatio { get; set; }
}

/// <summary>
/// Processed wait profile ready for display.
/// Top 3 categories are named; the rest are consolidated into "Others".
/// </summary>
public class WaitProfile
{
    public List<WaitProfileSegment> Segments { get; set; } = new();
    public double GrandTotalRatio { get; set; }
    /// <summary>The ratio of every category, those folded into "Others" too. Sorting by one reads it.</summary>
    public Dictionary<string, double> CategoryRatios { get; set; } = new();
}

public class WaitProfileSegment
{
    public string Category { get; set; } = "";
    public double WaitRatio { get; set; }
    /// <summary>Fraction of the grand total [0..1].</summary>
    public double Ratio { get; set; }
    /// <summary>True for one of the top-3 named categories, false for "Others".</summary>
    public bool IsNamed { get; set; }
}
