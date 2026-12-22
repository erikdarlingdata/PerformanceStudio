using System;
using System.Collections.Generic;
using System.ComponentModel;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Models;

public class QueryStoreHistoryRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Tells a bound cell to read the two time columns again, in the current display mode.</summary>
    public void NotifyTimeDisplayChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IntervalStartLocal)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastExecutionLocal)));
    }

    public long PlanId { get; set; }
    public string QueryPlanHash { get; set; } = "";
    public DateTime IntervalStartUtc { get; set; }
    public long CountExecutions { get; set; }

    public double AvgDurationMs { get; set; }
    public double AvgCpuMs { get; set; }
    public double AvgLogicalReads { get; set; }
    public double AvgLogicalWrites { get; set; }
    public double AvgPhysicalReads { get; set; }
    public double AvgMemoryMb { get; set; }
    public double AvgRowcount { get; set; }

    public double TotalDurationMs { get; set; }
    public double TotalCpuMs { get; set; }
    public double TotalLogicalReads { get; set; }
    public double TotalLogicalWrites { get; set; }
    public double TotalPhysicalReads { get; set; }
    public double TotalMemoryMb { get; set; }
	public int MinDop { get; set; }
    public int MaxDop { get; set; }
    public DateTime? LastExecutionUtc { get; set; }
    public string ExecutionTypeDesc { get; set; } = "";

    // The cells' text, in the grid and in its copy
    public string CountExecutionsDisplay => QueryStoreMetricFormat.Format(nameof(CountExecutions), CountExecutions);
    public string AvgDurationMsDisplay => QueryStoreMetricFormat.Format(nameof(AvgDurationMs), AvgDurationMs);
    public string AvgCpuMsDisplay => QueryStoreMetricFormat.Format(nameof(AvgCpuMs), AvgCpuMs);
    public string AvgLogicalReadsDisplay => QueryStoreMetricFormat.Format(nameof(AvgLogicalReads), AvgLogicalReads);
    public string AvgLogicalWritesDisplay => QueryStoreMetricFormat.Format(nameof(AvgLogicalWrites), AvgLogicalWrites);
    public string AvgPhysicalReadsDisplay => QueryStoreMetricFormat.Format(nameof(AvgPhysicalReads), AvgPhysicalReads);
    public string AvgMemoryMbDisplay => QueryStoreMetricFormat.Format(nameof(AvgMemoryMb), AvgMemoryMb);
    public string AvgRowcountDisplay => QueryStoreMetricFormat.Format(nameof(AvgRowcount), AvgRowcount);
    public string TotalDurationMsDisplay => QueryStoreMetricFormat.Format(nameof(TotalDurationMs), TotalDurationMs);
    public string TotalCpuMsDisplay => QueryStoreMetricFormat.Format(nameof(TotalCpuMs), TotalCpuMs);
    public string TotalLogicalReadsDisplay => QueryStoreMetricFormat.Format(nameof(TotalLogicalReads), TotalLogicalReads);
    public string TotalLogicalWritesDisplay => QueryStoreMetricFormat.Format(nameof(TotalLogicalWrites), TotalLogicalWrites);
    public string TotalPhysicalReadsDisplay => QueryStoreMetricFormat.Format(nameof(TotalPhysicalReads), TotalPhysicalReads);
    public string TotalMemoryMbDisplay => QueryStoreMetricFormat.Format(nameof(TotalMemoryMb), TotalMemoryMb);

    /// <summary>
    /// The offset holder of the connection this row was fetched on. Set by whoever fetched it
    /// (the History control), which keeps this model free of anything from the app. Unset reads
    /// as zero, which is UTC in Server mode.
    /// </summary>
    public ServerUtcOffset? ServerOffset { get; set; }

	public string IntervalStartLocal => TimeDisplayHelper.FormatForDisplay(IntervalStartUtc, ServerOffset);
    public string LastExecutionLocal => LastExecutionUtc.HasValue ? TimeDisplayHelper.FormatForDisplay(LastExecutionUtc.Value, ServerOffset) : "";
}

/// <summary>
/// How Query Store History writes a metric's value: in the grid's cells, in a copy of them, on the
/// chart's average line and in its hover tooltip. A metric is named by its
/// <see cref="QueryStoreHistoryRow"/> property, which is also its tag in the metric selector.
/// </summary>
public static class QueryStoreMetricFormat
{
    /// <summary>The metrics that are whole numbers. An average of one can still have a fraction.</summary>
    private static readonly HashSet<string> WholeNumbers = new(StringComparer.Ordinal)
    {
        nameof(QueryStoreHistoryRow.CountExecutions),
        nameof(QueryStoreHistoryRow.TotalLogicalReads),
        nameof(QueryStoreHistoryRow.TotalLogicalWrites),
        nameof(QueryStoreHistoryRow.TotalPhysicalReads),
    };

    /// <summary>
    /// Two decimals, or none for a whole number of a metric that counts. A value under 0.01 gets one
    /// significant digit instead, so that only zero reads as zero (#910).
    /// <para>So Total Reads, Total Writes and Total Phys Reads read as whole numbers ("1,235"), as
    /// their fixed format wrote them before #910, and one with a real fraction, which the average of
    /// several rows can have, reads with two decimals ("1,234.50").</para>
    /// </summary>
    public static string Format(string metric, double value)
    {
        /* The totals are sums of average times count, so a whole one can be off in the last places. */
        if (WholeNumbers.Contains(metric) && Math.Abs(value - Math.Round(value)) <= Math.Abs(value) * 1e-9)
            return value.ToString("N0");

        return value == 0 ? value.ToString("N2") : FormatNonZero(value);
    }

    /// <summary>
    /// A cell of the Query Store grid: its column's <paramref name="decimals"/>, and a value that
    /// they would write as zero the way <see cref="Format"/> writes it.
    /// </summary>
    public static string FormatCell(double value, int decimals)
    {
        var text = value.ToString("N" + decimals);
        return value == 0 || text.AsSpan().IndexOfAnyInRange('1', '9') >= 0 ? text : FormatNonZero(value);
    }

    private static string FormatNonZero(double value)
    {
        if (Math.Abs(value) >= 0.01)
            return value.ToString("N2");

        var places = -(int)Math.Floor(Math.Log10(Math.Abs(value)));
        return value.ToString("0." + new string('#', places));
    }
}
