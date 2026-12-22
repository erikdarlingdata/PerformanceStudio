using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

// Server time across clock changes (#837): a holder that knows the server's zone gives each time
// the offset in force then. The holders here carry July's offset (-420), as one connected in July
// would, and the times asked about are in January, where Pacific time is -480.
public class ServerUtcOffsetTimeZoneTests
{
    private const string PacificId = "Pacific Standard Time";
    private const int July = -420;

    private static readonly DateTime InJuly = new(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime InJanuary = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    private static ServerUtcOffset Pacific() => new()
    {
        Minutes = July,
        TimeZone = TimeZoneInfo.FindSystemTimeZoneById(PacificId),
    };

    [Fact]
    public void EachTimeGetsTheOffsetInForceThen()
    {
        var server = Pacific();

        Assert.Equal(new DateTime(2026, 7, 15, 5, 0, 0), server.ToServerTime(InJuly));
        Assert.Equal(new DateTime(2026, 1, 15, 4, 0, 0), server.ToServerTime(InJanuary));
        Assert.Equal(InJuly, server.ToUtc(new DateTime(2026, 7, 15, 5, 0, 0)));
        Assert.Equal(InJanuary, server.ToUtc(new DateTime(2026, 1, 15, 4, 0, 0)));
    }

    [Fact]
    public void WithoutAZoneTheOffsetStandsForEveryTime()
    {
        var server = new ServerUtcOffset { Minutes = July };

        Assert.Equal(new DateTime(2026, 1, 15, 5, 0, 0), server.ToServerTime(InJanuary));
        Assert.Equal(InJanuary, server.ToUtc(new DateTime(2026, 1, 15, 5, 0, 0)));
    }

    /// <summary>
    /// In 2026 Pacific clocks went from 02:00 to 03:00 on 8 March, and from 02:00 back to 01:00 on
    /// 1 November. Both kinds of time read with the standard offset, -480.
    /// </summary>
    [Fact]
    public void ATimeThatHappensTwiceOrNeverReadsWithTheStandardOffset()
    {
        var server = Pacific();

        Assert.Equal(new DateTime(2026, 3, 8, 10, 30, 0), server.ToUtc(new DateTime(2026, 3, 8, 2, 30, 0)));
        Assert.Equal(new DateTime(2026, 11, 1, 9, 30, 0), server.ToUtc(new DateTime(2026, 11, 1, 1, 30, 0)));
    }

    [Theory]
    [InlineData(PacificId, July, true)]
    [InlineData(PacificId + "\0leftovers", July, true)]
    [InlineData(PacificId, -480, false)] // not the offset the server reported
    [InlineData("No Such Standard Time", July, false)]
    [InlineData("", July, false)]
    [InlineData(null, July, false)]
    public void AZoneIsTakenOnlyWhenKnownAndAtTheServersOffset(string? id, int minutes, bool taken)
    {
        var server = new ServerUtcOffset { Minutes = minutes };

        server.UseTimeZone(id, InJuly);

        Assert.Equal(taken, server.TimeZone != null);
        Assert.Equal(minutes, server.Minutes);
    }

    [Theory]
    [InlineData(3, "16.00.1000", true)]
    [InlineData(3, "17.00.1000", true)]
    [InlineData(5, "12.00.2000", true)]  // Azure SQL Database reports version 12
    [InlineData(8, "12.00.2000", true)]  // Managed Instance too
    [InlineData(3, "15.00.4000", false)]
    [InlineData(3, "13.00.6000", false)]
    public void TheVersionChoosesHowTheZoneIsRead(int edition, string version, bool function)
    {
        var sql = QuerySessionControl.ServerTimeZoneSql(edition, version);

        QueryStoreTimeWindowTests.Parse(sql);
        Assert.Equal(function, sql.Contains("CURRENT_TIMEZONE_ID()", StringComparison.Ordinal));
        Assert.Equal(!function, sql.Contains("xp_regread", StringComparison.Ordinal));
    }

    // ---- What shows a time, or reads one, goes through the zone ----------------------------------

    [Fact]
    public void GridAndHistoryRowsShowAWinterTimeAtTheWinterOffset()
    {
        HeadlessUi.Run(() =>
        {
            using var _ = new ServerMode();
            var grid = new QueryStoreRow(new QueryStorePlan { LastExecutedUtc = InJanuary }, Pacific());
            var history = new QueryStoreHistoryRow
            {
                IntervalStartUtc = InJanuary,
                LastExecutionUtc = InJanuary,
                ServerOffset = Pacific(),
            };

            Assert.Equal("2026-01-15 04:00", grid.LastExecutedLocal);
            Assert.Equal("2026-01-15 04:00", history.IntervalStartLocal);
            Assert.Equal("2026-01-15 04:00", history.LastExecutionLocal);
        });
    }

    [Fact]
    public void ARangeTypedInWinterServerTimeIsReadAtTheWinterOffset()
    {
        HeadlessUi.Run(() =>
        {
            using var _ = new ServerMode();
            var slicer = new TimeRangeSlicerControl { ServerOffset = Pacific() };

            Assert.Equal(InJanuary, slicer.ConvertFromDisplay(new DateTime(2026, 1, 15, 4, 0, 0)));
        });
    }

    [Fact]
    public void ARangeAcrossAClockChangeKeepsItsRealLength()
    {
        HeadlessUi.Run(() =>
        {
            using var _ = new ServerMode();
            var slicer = new TimeRangeSlicerControl { ServerOffset = Pacific() };
            var first = new DateTime(2026, 3, 8, 8, 0, 0, DateTimeKind.Utc); // 00:00 Pacific
            var data = Enumerable.Range(0, 4).Select(i => new QueryStoreTimeSlice
            {
                IntervalStartUtc = first.AddHours(i),
                TotalCpu = 100,
                TotalExecutions = 1,
            }).ToList();

            slicer.LoadData(data, "cpu", first, first.AddHours(4));

            // Four hours, though the server's clock moved five.
            Assert.Equal("2026-03-08 00:00 → 2026-03-08 05:00  (4h)",
                slicer.FindControl<TextBlock>("RangeLabel")!.Text);
        });
    }

    [Fact]
    public void AWinterDayStartsAtTheWinterMidnight()
    {
        HeadlessUi.Run(() =>
        {
            using var _ = new ServerMode();
            var first = new DateTime(2026, 1, 15, 6, 0, 0, DateTimeKind.Utc);
            var hours = new List<DateTime> { first, first.AddHours(1), first.AddHours(2) };

            // Midnight Pacific in January is 08:00 UTC. At July's offset it would be 07:00.
            Assert.Equal(new[] { 2 }, DayBoundaries.Indices(hours, Pacific()));
        });
    }

    private sealed class ServerMode : IDisposable
    {
        private readonly TimeDisplayMode _before = TimeDisplayHelper.Current;

        public ServerMode() => TimeDisplayHelper.Current = TimeDisplayMode.Server;

        public void Dispose() => TimeDisplayHelper.Current = _before;
    }
}
