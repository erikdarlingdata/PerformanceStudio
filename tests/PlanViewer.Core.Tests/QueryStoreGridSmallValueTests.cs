using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The Query Store grid's cells: a value that is not zero never reads as zero.</summary>
public class QueryStoreGridSmallValueTests
{
    [Theory]
    [InlineData(0, 0, "0")]
    [InlineData(0, 1, "0.0")]
    [InlineData(0.4, 0, "0.40")]
    [InlineData(0.004, 0, "0.004")]
    [InlineData(0.02, 1, "0.02")]
    [InlineData(0.0078125, 1, "0.008")]
    [InlineData(0.6, 0, "1")]
    [InlineData(12.34, 1, "12.3")]
    [InlineData(1234.6, 0, "1,235")]
    public void ACellKeepsItsDecimalsUnlessTheyWouldReadAsZero(double value, int decimals, string expected) =>
        Assert.Equal(expected, QueryStoreMetricFormat.FormatCell(value, decimals));

    [Fact]
    public void TinyTotalsAndAveragesShowInTheRow()
    {
        var row = new QueryStoreRow(new QueryStorePlan
        {
            TotalCpuTimeUs = 400,
            AvgCpuTimeUs = 40,
            TotalDurationUs = 300,
            AvgDurationUs = 30,
            AvgLogicalIoReads = 0.2,
            AvgLogicalIoWrites = 0.1,
            AvgPhysicalIoReads = 0.05,
            TotalMemoryGrantPages = 1,
            AvgMemoryGrantPages = 0.1,
        }, new ServerUtcOffset());

        Assert.Equal("0.40", row.TotalCpuDisplay);
        Assert.Equal("0.04", row.AvgCpuDisplay);
        Assert.Equal("0.30", row.TotalDurDisplay);
        Assert.Equal("0.03", row.AvgDurDisplay);
        Assert.Equal("0.20", row.AvgReadsDisplay);
        Assert.Equal("0.10", row.AvgWritesDisplay);
        Assert.Equal("0.05", row.AvgPhysReadsDisplay);
        Assert.Equal("0.008", row.TotalMemDisplay);
        Assert.Equal("0.0008", row.AvgMemDisplay);

        // What a sort and a filter read is the value itself.
        Assert.Equal(400, row.TotalCpuSort);
        Assert.Equal(40, row.AvgCpuSort);
    }
}
