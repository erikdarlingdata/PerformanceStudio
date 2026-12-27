using System;
using System.Collections.Generic;

namespace PlanViewer.Core.Models;

/// <summary>
/// Query Store state for a single database.
/// </summary>
public enum QueryStoreState
{
    Off,
    ReadOnly,
    ReadWrite,
    Error,

    /// <summary>READ_CAPTURE_SECONDARY: a secondary replica that captures its own Query Store data.</summary>
    ReadCaptureSecondary,

    /// <summary>A read-only replica whose local state is OFF but which holds the primary's replicated data.</summary>
    ReadOnlyReplica
}

public static class QueryStoreStateExtensions
{
    /// <summary>True when the database has Query Store data to chart: every state but Off and Error.</summary>
    public static bool HasReadableData(this QueryStoreState state) =>
        state is QueryStoreState.ReadWrite or QueryStoreState.ReadOnly
            or QueryStoreState.ReadCaptureSecondary or QueryStoreState.ReadOnlyReplica;
}

/// <summary>
/// Query Store state info for a single database.
/// </summary>
public class DatabaseQueryStoreState
{
    public string DatabaseName { get; set; } = "";
    public QueryStoreState State { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Aggregated metrics for a single database over a time range.
/// </summary>
public class DatabaseMetrics
{
    public string DatabaseName { get; set; } = "";
    public double TotalCpu { get; set; }
    public double TotalDuration { get; set; }

    /// <summary>
    /// A fraction where an interval is only partly in the range. Not rounded here: the averages
    /// divide by it, and a small part would round to none.
    /// </summary>
    public double TotalExecutions { get; set; }
    public double TotalReads { get; set; }
    public double TotalWrites { get; set; }
    public double TotalPhysicalReads { get; set; }
    public double TotalMemory { get; set; }

    public double AvgCpu => TotalExecutions > 0 ? TotalCpu / TotalExecutions : 0;
    public double AvgDuration => TotalExecutions > 0 ? TotalDuration / TotalExecutions : 0;
    public double AvgReads => TotalExecutions > 0 ? TotalReads / TotalExecutions : 0;
    public double AvgWrites => TotalExecutions > 0 ? TotalWrites / TotalExecutions : 0;
    public double AvgPhysicalReads => TotalExecutions > 0 ? TotalPhysicalReads / TotalExecutions : 0;
    public double AvgMemory => TotalExecutions > 0 ? TotalMemory / TotalExecutions : 0;
}

/// <summary>
/// Time slice data tagged with the source database name.
/// </summary>
public class DatabaseTimeSlice
{
    public string DatabaseName { get; set; } = "";
    public DateTime IntervalStartUtc { get; set; }

    /// <summary>
    /// How far past the start of the bucket's hour its Query Store intervals reach, in minutes: 60 or
    /// less for hourly and shorter ones, more for a daily one. Null when not read.
    /// </summary>
    public int? BucketMinutes { get; set; }

    public double TotalCpu { get; set; }
    public double TotalDuration { get; set; }
    public double TotalReads { get; set; }
    public double TotalWrites { get; set; }
    public double TotalPhysicalReads { get; set; }
    public double TotalMemory { get; set; }
    public long TotalExecutions { get; set; }

    /// <summary>A part of a longer bucket's totals, from <see cref="Services.QueryStoreTimeline.Spread"/>.</summary>
    public bool IsShare { get; set; }
}

/// <summary>
/// Wait amount time slice tagged with the source database name.
/// </summary>
public class DatabaseWaitAmountTimeSlice
{
    public string DatabaseName { get; set; } = "";
    public DateTime IntervalStartUtc { get; set; }
	public double WaitAmountHours { get; set; }

    /// <summary>The bucket's minutes, as <see cref="DatabaseTimeSlice.BucketMinutes"/>.</summary>
    public int? BucketMinutes { get; set; }
}



