using System;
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

    // Display-formatted properties (2 decimal places)
    public string AvgDurationMsDisplay => AvgDurationMs.ToString("N2");
    public string AvgCpuMsDisplay => AvgCpuMs.ToString("N2");
    public string AvgLogicalReadsDisplay => AvgLogicalReads.ToString("N2");
    public string AvgLogicalWritesDisplay => AvgLogicalWrites.ToString("N2");
    public string AvgPhysicalReadsDisplay => AvgPhysicalReads.ToString("N2");
    public string AvgMemoryMbDisplay => AvgMemoryMb.ToString("N2");
    public string AvgRowcountDisplay => AvgRowcount.ToString("N2");
    public string TotalDurationMsDisplay => TotalDurationMs.ToString("N2");
    public string TotalCpuMsDisplay => TotalCpuMs.ToString("N2");
    public string TotalLogicalReadsDisplay => TotalLogicalReads.ToString("N0");
    public string TotalLogicalWritesDisplay => TotalLogicalWrites.ToString("N0");
    public string TotalPhysicalReadsDisplay => TotalPhysicalReads.ToString("N0");
    public string TotalMemoryMbDisplay => TotalMemoryMb.ToString("N2");

    /// <summary>
    /// The offset holder of the connection this row was fetched on. Set by whoever fetched it
    /// (the History control), which keeps this model free of anything from the app. Unset reads
    /// as zero, which is UTC in Server mode.
    /// </summary>
    public ServerUtcOffset? ServerOffset { get; set; }

	public string IntervalStartLocal => TimeDisplayHelper.FormatForDisplay(IntervalStartUtc, ServerOffset?.Minutes ?? 0);
    public string LastExecutionLocal => LastExecutionUtc.HasValue ? TimeDisplayHelper.FormatForDisplay(LastExecutionUtc.Value, ServerOffset?.Minutes ?? 0) : "";
}
