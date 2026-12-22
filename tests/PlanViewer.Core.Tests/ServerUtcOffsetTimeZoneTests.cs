using System;
using System.Collections.Generic;
using System.Data;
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
    [InlineData("Pacific\tStandard Time")]
    [InlineData("Pacific_Standard_Time")]
    [InlineData(".")]
    [InlineData(".zone")]
    [InlineData("-zone")]
    [InlineData("(zone)")]
    [InlineData("   ")] // blank
    [InlineData("Pacific\u0001Standard Time")] // a control character that is not whitespace
    public void AnIdWithOtherCharactersIsNotLookedUp(string id)
    {
        var server = new ServerUtcOffset { Minutes = July };
        var asked = new List<string>();

        server.UseTimeZone(id, InJuly, name =>
        {
            asked.Add(name);
            return CustomPacific();
        });

        Assert.Empty(asked);
        Assert.Null(server.TimeZone);
        Assert.Equal(July, server.Minutes);
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void AnIdIsLookedUpToACapOf64Characters(int length, bool lookedUp)
    {
        var asked = new List<string>();

        new ServerUtcOffset().UseTimeZone(new string('a', length), InJuly, name =>
        {
            asked.Add(name);
            return null;
        });

        Assert.Equal(lookedUp ? 1 : 0, asked.Count);
    }

    // The shapes Windows ids take: brackets, dots, plus and minus signs, digits.
    [Theory]
    [InlineData("Pacific Standard Time (Mexico)")]
    [InlineData("W. Central Africa Standard Time")]
    [InlineData("Mid-Atlantic Standard Time")]
    [InlineData("UTC+12")]
    [InlineData("UTC-02")]
    [InlineData("UTC")]
    [InlineData("UTC-11")]
    [InlineData("W. Europe Standard Time")]
    [InlineData("Russia Time Zone 3")]
    [InlineData("Dateline Standard Time")]
    [InlineData("Pacific Standard Time\n")] // Trim takes the newline off before the check
    public void AWindowsZoneIdIsLookedUp(string id)
    {
        var asked = new List<string>();

        new ServerUtcOffset().UseTimeZone(id, InJuly, name =>
        {
            asked.Add(name);
            return null;
        });

        Assert.Equal(new[] { id.Trim() }, asked);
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

        var script = QueryStoreTimeWindowTests.Parse(sql);
        Assert.Equal(function, Collect<FunctionCall>(script)
            .Any(c => c.FunctionName.Value == "CURRENT_TIMEZONE_ID"));
        Assert.Equal(!function, Collect<ExecutableProcedureReference>(script)
            .Any(p => p.ProcedureReference.ProcedureReference?.Name.BaseIdentifier.Value == "xp_regread"));

        // Both batches give the reader the columns it asks for by name.
        Assert.Equal(new[] { "time_zone_id", "dynamic_daylight_time_disabled" },
            ResultColumns(script).Select(c => c.ColumnName.Value));
    }

    /// <summary>
    /// The columns of the batch's one result. It is the last statement, outside every IF and TRY,
    /// and reads no table, so every path returns exactly one row.
    /// </summary>
    private static List<SelectScalarExpression> ResultColumns(TSqlFragment script)
    {
        var select = Assert.Single(Collect<SelectStatement>(script));
        Assert.Same(select, Assert.IsType<TSqlScript>(script).Batches.Single().Statements.Last());

        var query = Assert.IsType<QuerySpecification>(select.QueryExpression);
        Assert.Null(query.FromClause);
        Assert.Null(query.WhereClause);

        return query.SelectElements.Cast<SelectScalarExpression>().ToList();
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

    /// <summary>A login granted xp_regread can be refused a key, and the batch must not fail then.</summary>
    [Fact]
    public void ARefusedRegistryReadDoesNotFailTheBatch()
    {
        var script = QueryStoreTimeWindowTests.Parse(QuerySessionControl.ServerTimeZoneSql(3, "15.00.4000"));
        var guard = Assert.Single(Collect<IfStatement>(script));
        var body = Assert.IsType<BeginEndBlockStatement>(guard.ThenStatement);

        // All the guard holds is one TRY with both reads in it, the zone's name first. A refused
        // name read goes to the CATCH and skips the second.
        var outer = Assert.IsType<TryCatchStatement>(Assert.Single(body.StatementList.Statements));
        Assert.Equal(2, Collect<ExecuteStatement>(outer.TryStatements).Count);
        var name = Assert.IsType<ExecuteStatement>(outer.TryStatements.Statements[0]);

        // The DWORD read has a TRY of its own, so a missing value keeps the name.
        var inner = Assert.Single(Collect<TryCatchStatement>(outer.TryStatements));
        var disabled = Assert.IsType<ExecuteStatement>(Assert.Single(inner.TryStatements.Statements));

        // Neither CATCH raises the error again.
        Assert.Empty(Collect<ThrowStatement>(script));
        Assert.Empty(Collect<RaiseErrorStatement>(script));

        // Each CATCH sets to NULL what its own read writes.
        AssertSetsNull(outer.CatchStatements, Output(name, "TimeZoneKeyName"));
        AssertSetsNull(inner.CatchStatements, Output(disabled, "DynamicDaylightTimeDisabled"));

        // The row gives back what each read wrote.
        Assert.Equal(
            new[] { Output(name, "TimeZoneKeyName"), Output(disabled, "DynamicDaylightTimeDisabled") },
            ResultColumns(script).Select(c => Assert.IsType<VariableReference>(c.Expression).Name));
    }

    /// <summary>The CATCH holds one statement, which sets that variable to NULL.</summary>
    private static void AssertSetsNull(StatementList handler, string variable)
    {
        var set = Assert.IsType<SetVariableStatement>(Assert.Single(handler.Statements));
        Assert.Equal(variable, set.Variable.Name);
        Assert.IsType<NullLiteral>(set.Expression);
    }

    /// <summary>The variable that the read of one registry value writes to.</summary>
    private static string Output(ExecuteStatement read, string value)
    {
        var parameters = read.ExecuteSpecification.ExecutableEntity.Parameters;
        Assert.Equal(value, Assert.IsType<StringLiteral>(parameters[2].ParameterValue).Value);
        Assert.True(parameters[3].IsOutput);
        return Assert.IsType<VariableReference>(parameters[3].ParameterValue).Name;
    }

    [Theory]
    [InlineData(PacificId, null, true)]  // allowed, the second value is missing. Also SQL Server 2022
    [InlineData(PacificId, 0, true)]     // allowed
    [InlineData(PacificId, 1, false)]    // automatic clock changes are turned off
    [InlineData(null, null, false)]      // refused: no name, and the offset stays
    public void TheZoneRowDecidesWhetherTheZoneIsTaken(string? id, int? disabled, bool taken)
    {
        var table = new DataTable();
        table.Columns.Add("time_zone_id", typeof(string));
        table.Columns.Add("dynamic_daylight_time_disabled", typeof(int));
        table.Rows.Add((object?)id ?? DBNull.Value, (object?)disabled ?? DBNull.Value);
        using var row = table.CreateDataReader();
        Assert.True(row.Read());
        var server = new ServerUtcOffset { Minutes = July };

        server.UseTimeZone(QuerySessionControl.ServerTimeZoneId(row), InJuly,
            name => name == PacificId ? CustomPacific() : null);

        Assert.Equal(taken, server.TimeZone != null);
        Assert.Equal(July, server.Minutes);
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
            Assert.Equal("2026-03-08 00:00 → 2026-03-08 05:00 (Server)  (4h)",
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
