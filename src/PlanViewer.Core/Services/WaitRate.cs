using System;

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
}
