using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

// Server time across clock changes (#837): a holder that knows the server's zone gives each time
// the offset in force then. The holders here carry July's offset (-420), as one connected in July
// would, and the times asked about are in January, where Pacific time is -480. The zone is built
// here from its rules, so these need no zone data from the OS (#866).
public class ServerUtcOffsetTimeZoneTests
{
    private const string PacificId = "Pacific Standard Time";
    private const int July = -420;

    private static readonly DateTime InJuly = new(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime InJanuary = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    private static ServerUtcOffset Pacific() => new()
    {
        Minutes = July,
        TimeZone = CustomPacific(),
    };

    /// <summary>US Pacific time: -8 hours, and -7 from the second Sunday of March to the first of November.</summary>
    internal static TimeZoneInfo CustomPacific()
    {
        var twoOClock = new DateTime(1, 1, 1, 2, 0, 0);
        var daylight = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(twoOClock, 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(twoOClock, 11, 1, DayOfWeek.Sunday));

        return TimeZoneInfo.CreateCustomTimeZone(PacificId, TimeSpan.FromHours(-8),
            PacificId, PacificId, "Pacific Daylight Time", new[] { daylight });
    }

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

        server.UseTimeZone(id, InJuly, name => name == PacificId ? CustomPacific() : null);

        Assert.Equal(taken, server.TimeZone != null);
        Assert.Equal(minutes, server.Minutes);
    }

    // ---- Which ids are looked up at all (#866) ---------------------------------------------------

    [Theory]
    [InlineData("../zone")]
    [InlineData("..\\zone")]
    [InlineData("/etc/localtime")]
    [InlineData("\\zone")]
    [InlineData("America/Los_Angeles")]
    [InlineData("zone..name")]
    [InlineData("C:zone")]
    [InlineData("Pacific Standard Time\n")]
    [InlineData("Pacific\tStandard Time")]
    [InlineData("Pacific_Standard_Time")]
    public void AnIdWithOtherCharactersIsNotLookedUp(string id)
    {
        var server = new ServerUtcOffset { Minutes = July };
        var asked = new List<string>();

        // Trim takes the trailing newline off, and what is left is an ordinary id.
        server.UseTimeZone(id, InJuly, name =>
        {
            asked.Add(name);
            return CustomPacific();
        });

        var ordinary = id.Trim() == PacificId;
        Assert.Equal(ordinary ? new[] { PacificId } : Array.Empty<string>(), asked);
        Assert.Equal(ordinary, server.TimeZone != null);
        Assert.Equal(July, server.Minutes);
    }

    // The shapes Windows ids take: brackets, dots, plus and minus signs, digits.
    [Theory]
    [InlineData("Pacific Standard Time (Mexico)")]
    [InlineData("W. Central Africa Standard Time")]
    [InlineData("Mid-Atlantic Standard Time")]
    [InlineData("UTC+12")]
    [InlineData("UTC-02")]
    public void AWindowsZoneIdIsLookedUp(string id)
    {
        var asked = new List<string>();

        new ServerUtcOffset().UseTimeZone(id, InJuly, name =>
        {
            asked.Add(name);
            return null;
        });

        Assert.Equal(new[] { id }, asked);
    }

    [Fact]
    public void EveryIdWindowsListsIsLookedUp()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows lists Windows zone ids.");

        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
        {
            var asked = new List<string>();
            new ServerUtcOffset().UseTimeZone(zone.Id, InJuly, name =>
            {
                asked.Add(name);
                return null;
            });

            Assert.Equal(new[] { zone.Id }, asked);
        }
    }

    /// <summary>The lookup by id that a connect uses. It needs a machine that knows the id.</summary>
    [Fact]
    public void AZoneTheMachineKnowsIsTakenByItsId()
    {
        Assert.SkipUnless(TimeZoneInfo.TryFindSystemTimeZoneById(PacificId, out _),
            "This machine has no zone data for the id.");
        var server = new ServerUtcOffset { Minutes = July };

        server.UseTimeZone(PacificId, InJuly);

        Assert.Equal(new DateTime(2026, 1, 15, 4, 0, 0), server.ToServerTime(InJanuary));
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

    // ---- The registry read on versions before SQL Server 2022 (#866) -----------------------------

    [Fact]
    public void TheRegistryIsReadOnlyByALoginThatMayReadIt()
    {
        var script = QueryStoreTimeWindowTests.Parse(QuerySessionControl.ServerTimeZoneSql(3, "15.00.4000"));
        var guard = Assert.Single(Collect<IfStatement>(script));

        var test = Assert.IsType<BooleanComparisonExpression>(guard.Predicate);
        Assert.Equal(BooleanComparisonType.Equals, test.ComparisonType);
        Assert.Equal("1", Assert.IsType<IntegerLiteral>(test.SecondExpression).Value);
        var permission = Assert.IsType<FunctionCall>(test.FirstExpression);
        Assert.Equal("HAS_PERMS_BY_NAME", permission.FunctionName.Value);
        Assert.Equal(new[] { "master.dbo.xp_regread", "OBJECT", "EXECUTE" },
            permission.Parameters.Cast<StringLiteral>().Select(p => p.Value));

        // Every call is inside the guard, so a login without the permission makes none.
        Assert.Equal(2, Collect<ExecuteStatement>(script).Count);
        Assert.Equal(2, Collect<ExecuteStatement>(guard.ThenStatement).Count);
        Assert.Null(guard.ElseStatement);
    }

    [Theory]
    [InlineData(null, true)] // the value is missing, or the read failed
    [InlineData(0, true)]
    [InlineData(1, false)]   // automatic clock changes are turned off
    public void AServerWithAutomaticClockChangesOffNamesNoZone(int? disabled, bool named)
    {
        var script = QueryStoreTimeWindowTests.Parse(QuerySessionControl.ServerTimeZoneSql(3, "15.00.4000"));

        // The read that can fail is the DWORD's, inside a TRY of its own, after the zone is read.
        var guarded = Assert.Single(Collect<TryCatchStatement>(script));
        var read = Assert.Single(Collect<ExecuteStatement>(guarded.TryStatements.Statements[0]));
        var parameters = read.ExecuteSpecification.ExecutableEntity.Parameters;
        Assert.Equal("DynamicDaylightTimeDisabled", ((StringLiteral)parameters[2].ParameterValue).Value);
        Assert.True(parameters[3].IsOutput);
        var variable = ((VariableReference)parameters[3].ParameterValue).Name;

        var choice = Assert.Single(Collect<SearchedCaseExpression>(script));
        var when = Assert.Single(choice.WhenClauses);
        var test = Assert.IsType<BooleanComparisonExpression>(when.WhenExpression);
        Assert.Equal(variable, Assert.IsType<VariableReference>(test.FirstExpression).Name);
        Assert.Equal(BooleanComparisonType.Equals, test.ComparisonType);
        var off = int.Parse(Assert.IsType<IntegerLiteral>(test.SecondExpression).Value);
        Assert.IsType<NullLiteral>(when.ThenExpression);
        Assert.Equal("@time_zone_id", Assert.IsType<VariableReference>(choice.ElseExpression).Name);

        Assert.Equal(named, disabled != off);
    }

    private static List<T> Collect<T>(TSqlFragment fragment) where T : TSqlFragment
    {
        var collector = new Collector<T>();
        fragment.Accept(collector);
        return collector.Found;
    }

    private sealed class Collector<T> : TSqlFragmentVisitor where T : TSqlFragment
    {
        public readonly List<T> Found = new();

        public override void Visit(TSqlFragment fragment)
        {
            if (fragment is T found)
                Found.Add(found);
        }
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
