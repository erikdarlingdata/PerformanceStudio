using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

// The Query Store queries run against a live server, so these tests parse the generated T-SQL and
// work out, for sample values, which intervals its WHERE clauses keep and which plan its
// ROW_NUMBER puts first (#837).
public class QueryStoreTimeWindowTests
{
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    // The window asked for: 10:00 to Now, as a range and as "the last 2 hours".
    private static readonly DateTime From = Now.AddHours(-2);

    private sealed record Reader(string Sql, Dictionary<string, object> Variables, DateTime From);

    private static Reader Range(string sql, string start = "@rangeStart", string end = "@rangeEnd") =>
        new(sql, new Dictionary<string, object> { [start] = From, [end] = Now }, From);

    private static Reader Open(string sql, string variable, int back, DateTime from) =>
        new(sql, new Dictionary<string, object> { [variable] = back }, from);

    private static Reader ReaderFor(string name) => name switch
    {
        "top plans" => Range(QueryStoreService.BuildTopPlansSql(25, "cpu", 24, null, From, Now).Sql),
        "by query hash" => Range(QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", null, From, Now).Sql),
        "by module" => Range(QueryStoreService.BuildGroupedByModuleSql(25, "cpu", null, From, Now).Sql),
        "history" => Range(QueryStoreService.BuildAggregateHistorySql(
            QueryStoreService.AggregateHistoryTimeFilter(hasRange: true))),
        "wait totals" => Range(QueryStoreService.BuildGlobalWaitStatsSql(), "@start", "@end"),
        "plan waits" => Range(QueryStoreService.BuildPlanWaitStatsSql(filterByPlanIds: false), "@start", "@end"),
        "wait ribbon" => Range(QueryStoreService.BuildWaitRibbonSql(), "@start", "@end"),
        "overview totals" => Range(QueryStoreOverviewService.DatabaseMetricsSql, "@start", "@end"),
        "overview waits" => Range(QueryStoreOverviewService.DatabaseWaitAmountSql, "@start", "@end"),

        "top plans, hours back" => Open(
            QueryStoreService.BuildTopPlansSql(25, "cpu", 2, null, null, null).Sql, "@hoursBack", 2, From),
        "history, hours back" => Open(
            QueryStoreService.BuildAggregateHistorySql(QueryStoreService.AggregateHistoryTimeFilter(hasRange: false)),
            "@hoursBack", 2, From),
        "by query hash, last day" => Open(
            QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", null, null, null).Sql,
            "@unused", 0, Now.AddHours(-24)),
        "by module, last day" => Open(
            QueryStoreService.BuildGroupedByModuleSql(25, "cpu", null, null, null).Sql,
            "@unused", 0, Now.AddHours(-24)),
        "slicer" => Open(QueryStoreService.TimeSliceSql, "@daysBack", 30, Now.AddDays(-30)),
        "overview slicer" => Open(
            QueryStoreOverviewService.DatabaseTimeSlicesSql, "@daysBack", 30, Now.AddDays(-30)),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static TheoryData<string> RangeReaders => new()
    {
        "top plans", "by query hash", "by module", "history", "wait totals", "plan waits",
        "wait ribbon", "overview totals", "overview waits",
    };

    public static TheoryData<string> OpenReaders => new()
    {
        "top plans, hours back", "history, hours back", "by query hash, last day",
        "by module, last day", "slicer", "overview slicer",
    };

    [Theory]
    [MemberData(nameof(RangeReaders))]
    [MemberData(nameof(OpenReaders))]
    public void AnIntervalCountsWhenItOverlapsTheWindow(string name)
    {
        var reader = ReaderFor(name);
        var from = reader.From;

        // Hourly intervals around a window on whole hours: the same ones as before.
        AssertKept(reader, from.AddHours(-2), from.AddHours(-1), false);
        AssertKept(reader, from.AddHours(-1), from, false); // ends exactly at the start
        AssertKept(reader, from, from.AddHours(1), true);

        // Open when the window began, and a day-long interval around its start.
        AssertKept(reader, from.AddMinutes(-30), from.AddMinutes(30), true);
        AssertKept(reader, from.AddHours(-23), from.AddHours(1), true);
        AssertKept(reader, from.AddMinutes(-1439), from.AddMinutes(1), true);
    }

    [Theory]
    [MemberData(nameof(RangeReaders))]
    public void AnIntervalThatStartsAtTheEndOfARangeIsOut(string name)
    {
        var reader = ReaderFor(name);

        AssertKept(reader, Now.AddHours(-1), Now, true);
        AssertKept(reader, Now, Now.AddHours(1), false);
    }

    private static void AssertKept(Reader reader, DateTime start, DateTime end, bool expected)
    {
        var clauses = Collect<WhereClause>(Parse(reader.Sql))
            .Select(where => Collect<BooleanComparisonExpression>(where.SearchCondition)
                .Where(c => IsIntervalTime(c.FirstExpression))
                .ToList())
            .Where(comparisons => comparisons.Count > 0)
            .ToList();

        Assert.NotEmpty(clauses);
        foreach (var comparisons in clauses)
        {
            var kept = comparisons.All(c => Holds(c, reader, start, end));
            Assert.True(kept == expected, $"interval {start:HH:mm} to {end:HH:mm} from {start:yyyy-MM-dd}: kept {kept}");
        }
    }

    // ── The plan that stands for its query ──────────────────────────────────

    [Theory]
    [InlineData("cpu", "total_cpu_us", 1)]
    [InlineData("executions", "total_executions", 1)]
    [InlineData("avg-cpu", "total_cpu_us", 2)]
    [InlineData("avg-duration", "total_duration_us", 2)]
    [InlineData("avg-reads", "total_reads", 2)]
    [InlineData("avg-writes", "total_writes", 2)]
    [InlineData("avg-physical-reads", "total_physical_reads", 2)]
    [InlineData("avg-memory", "total_memory_pages", 2)]
    public void TheOnePlanPerQueryIsPickedByTheMetricThatRanks(string orderBy, string column, long expectedPlan)
    {
        var sql = QueryStoreService.BuildTopPlansSql(25, orderBy, 24, null, null, null).Sql;

        var rowNumber = Assert.Single(Collect<FunctionCall>(Parse(sql)),
            f => string.Equals(f.FunctionName.Value, "ROW_NUMBER", StringComparison.OrdinalIgnoreCase));
        var order = rowNumber.OverClause.OrderByClause.OrderByElements;
        Assert.Equal(SortOrder.Descending, order[0].SortOrder);

        // Plan 1 ran often and has the larger total. Plan 2 ran twice and has the larger average.
        var plans = new[]
        {
            (Id: 1L, Executions: 1000.0, Total: 1_000_000.0),
            (Id: 2L, Executions: 2.0, Total: 100_000.0),
        };
        var first = plans
            .OrderByDescending(p => Number(order[0].Expression, name =>
                name == "total_executions" ? p.Executions
                : name == column ? p.Total
                : 0.0))
            .First();

        Assert.Equal(expectedPlan, first.Id);
    }

    [Theory]
    [InlineData("avg-cpu", "total_cpu_us")]
    [InlineData("avg-duration", "total_duration_us")]
    [InlineData("avg-reads", "total_reads")]
    [InlineData("avg-writes", "total_writes")]
    [InlineData("avg-physical-reads", "total_physical_reads")]
    [InlineData("avg-memory", "total_memory_pages")]
    public void EqualAveragesGoToTheLowerPlanIdAndAPlanThatNeverRanIsLast(string orderBy, string column)
    {
        var sql = QueryStoreService.BuildTopPlansSql(25, orderBy, 24, null, null, null).Sql;

        var rowNumber = Assert.Single(Collect<FunctionCall>(Parse(sql)),
            f => string.Equals(f.FunctionName.Value, "ROW_NUMBER", StringComparison.OrdinalIgnoreCase));

        // Plans 1 and 2 average 100. Plan 3 has no executions: without the NULLIF it would divide
        // by zero, which here puts it first.
        var plans = new[]
        {
            (Id: 3L, Executions: 0.0, Total: 5_000_000.0),
            (Id: 2L, Executions: 20.0, Total: 2_000.0),
            (Id: 1L, Executions: 10.0, Total: 1_000.0),
        };

        var ranked = plans.OrderBy(_ => 0);
        foreach (var element in rowNumber.OverClause.OrderByClause.OrderByElements)
        {
            double? Key((long Id, double Executions, double Total) p) => Number(element.Expression, name =>
                name == "plan_id" ? p.Id
                : name == "total_executions" ? p.Executions
                : name == column ? p.Total
                : 0.0);

            // A null key sorts last going down, as NULL does in SQL Server.
            ranked = element.SortOrder == SortOrder.Descending ? ranked.ThenByDescending(Key) : ranked.ThenBy(Key);
        }

        Assert.Equal(new[] { 1L, 2L, 3L }, ranked.Select(p => p.Id));
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("avg-duration")]
    public void PlanIdSettlesATie(string orderBy)
    {
        var script = Parse(QueryStoreService.BuildTopPlansSql(25, orderBy, 24, null, null, null).Sql);

        var rowNumber = Assert.Single(Collect<FunctionCall>(script),
            f => string.Equals(f.FunctionName.Value, "ROW_NUMBER", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("plan_id", LastName(rowNumber.OverClause.OrderByClause));

        // The TOP that chooses the queries, and the order they come back in.
        var orders = Collect<QuerySpecification>(script)
            .Where(q => q.OrderByClause != null)
            .Select(q => LastName(q.OrderByClause))
            .ToList();
        Assert.Equal(new[] { "plan_id", "plan_id" }, orders);
    }

    // ── The minutes of an hourly bucket ─────────────────────────────────────

    /// <summary>
    /// The queries behind the bars and the wait ribbon give an hour's bucket the minutes from the
    /// start of the hour to where the last of its intervals ends, and a day at most (#989).
    /// </summary>
    [Theory]
    [InlineData("slicer")]
    [InlineData("overview slicer")]
    [InlineData("wait ribbon")]
    public void AnHourReachesToWhereItsLastIntervalEnds(string name)
    {
        var sql = ReaderFor(name).Sql;
        var aggregate = (FunctionCall)Assert.Single(Collect<SelectScalarExpression>(Parse(sql)), IsBucketMinutes).Expression;

        // The intervals of the hour from 14:00, or from 00:00, and what the hour reads.
        AssertMinutes(600, ("14:48", "14:49"), ("14:49", "24:00")); // short ones, then a daily one
        AssertMinutes(60, ("14:49", "15:00"));
        AssertMinutes(900, ("00:00", "15:00")); // a daily one cut short
        AssertMinutes(1440, ("00:00", "24:00"));
        AssertMinutes(1440, ("14:49", "38:49")); // a daily one that started off the grid

        void AssertMinutes(int expected, params (string Start, string End)[] intervals)
        {
            var minutes = intervals.Select(interval => (int)Value(aggregate.Parameters[0], new Reader(sql,
                new Dictionary<string, object> { ["start_time"] = At(interval.Start), ["end_time"] = At(interval.End) },
                From))).ToList();
            var read = aggregate.FunctionName.Value.ToUpperInvariant() switch
            {
                "MAX" => minutes.Max(),
                "MIN" => minutes.Min(),
                var other => throw new NotSupportedException(other),
            };

            Assert.True(read == expected, $"{string.Join(", ", intervals)}: {read}, not {expected}");
        }

        // Hours past 23 are on the next day.
        static DateTime At(string time) => Now.Date
            .AddHours(int.Parse(time[..2], CultureInfo.InvariantCulture))
            .AddMinutes(int.Parse(time[3..], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The ribbon takes an hour's minutes from the interval table, as the bars do. An interval with
    /// no wait rows counts too.
    /// </summary>
    [Fact]
    public void TheWaitRibbonTakesAnHoursMinutesFromAllItsIntervals()
    {
        var script = Parse(QueryStoreService.BuildWaitRibbonSql());

        var join = Assert.Single(Collect<QualifiedJoin>(script),
            j => j.SecondTableReference is QueryDerivedTable);
        var waits = (QuerySpecification)((QueryDerivedTable)join.FirstTableReference).QueryExpression;
        var lengths = (QueryDerivedTable)join.SecondTableReference;
        var hours = (QuerySpecification)lengths.QueryExpression;

        // The lengths are read from the interval table alone.
        var table = Assert.IsType<NamedTableReference>(Assert.Single(hours.FromClause.TableReferences));
        Assert.Equal("query_store_runtime_stats_interval", table.SchemaObject.BaseIdentifier.Value);
        Assert.Single(hours.SelectElements.OfType<SelectScalarExpression>(), IsBucketMinutes);

        // And that is the value the query returns.
        var returned = ((QuerySpecification)Assert.Single(Collect<SelectStatement>(script)).QueryExpression)
            .SelectElements.OfType<SelectScalarExpression>()
            .Select(element => element.Expression).OfType<ColumnReferenceExpression>()
            .Single(column => ColumnName(column) == "bucket_minutes");
        Assert.Equal(lengths.Alias.Value, returned.MultiPartIdentifier.Identifiers[0].Value);

        // One row for each hour, joined to the waits of the same hour.
        var on = Assert.IsType<BooleanComparisonExpression>(join.SearchCondition);
        Assert.Equal(BooleanComparisonType.Equals, on.ComparisonType);
        Assert.Equal("bucket_hour", ColumnName((ColumnReferenceExpression)on.FirstExpression));
        Assert.Equal("bucket_hour", ColumnName((ColumnReferenceExpression)on.SecondExpression));
        var hour = Text(Hour(hours));
        Assert.Equal(hour, Text(Hour(waits)));
        Assert.Equal(hour, Text(Assert.Single(hours.GroupByClause.GroupingSpecifications)));

        static ScalarExpression Hour(QuerySpecification query) => query.SelectElements
            .OfType<SelectScalarExpression>()
            .Single(element => element.ColumnName?.Value == "bucket_hour").Expression;

        static string Text(TSqlFragment fragment) => string.Concat(fragment.ScriptTokenStream
            .Skip(fragment.FirstTokenIndex)
            .Take(fragment.LastTokenIndex - fragment.FirstTokenIndex + 1)
            .Where(token => token.TokenType != TSqlTokenType.WhiteSpace)
            .Select(token => token.Text));
    }

    private static bool IsBucketMinutes(SelectScalarExpression element) =>
        element.ColumnName?.Value == "bucket_minutes" && element.Expression is FunctionCall;

    /// <summary>
    /// The Overview's cards take the part of an interval that is in the range, as the slicer above
    /// them does: a day gives one hour a 24th, and the open day only shares the hours so far (#1054).
    /// The range is 10:00 to 12:00 and the time now is 12:00.
    /// </summary>
    [Theory]
    [InlineData(10, 11, 1.0)]
    [InlineData(10, 12, 1.0)]
    [InlineData(-13, 11, 1.0 / 24)] // yesterday 11:00 to today 11:00
    [InlineData(8, 12, 0.5)]
    [InlineData(9.5, 10.5, 0.5)]
    [InlineData(11, 13, 0.5)]
    [InlineData(0, 24, 2.0 / 13)] // open: 00:00 to the end of the current hour, 13:00
    [InlineData(10, 34, 2.0 / 3)]
    public void TheOverviewCountsThePartOfAnIntervalThatIsInTheRange(double start, double end, double expected) =>
        AssertShare(start, end, expected);

    /// <summary>The open day has nothing in the hours that have not come yet.</summary>
    [Theory]
    [InlineData(15, 16)]
    [InlineData(13, 14)]
    public void TheOverviewCountsNothingInARangeAfterTheCurrentHour(int from, int to) =>
        AssertShare(0, 24, 0, reader =>
        {
            reader.Variables["@start"] = Now.Date.AddHours(from);
            reader.Variables["@end"] = Now.Date.AddHours(to);
        });

    private static void AssertShare(double start, double end, double expected, Action<Reader>? setRange = null)
    {
        var reader = ReaderFor("overview totals");
        setRange?.Invoke(reader);
        var columns = Collect<SelectScalarExpression>(Parse(reader.Sql));
        reader.Variables["start_time"] = Now.Date.AddHours(start);
        reader.Variables["end_time"] = Now.Date.AddHours(end);

        // Each reads the ones before it.
        foreach (var name in new[] { "current_hour_end", "covered_to", "share" })
            reader.Variables[name] = Value(columns.Single(c => c.ColumnName?.Value == name).Expression, reader);

        Assert.Equal(expected, (double)reader.Variables["share"], 9);
    }

    // ── Reading the parsed SQL ──────────────────────────────────────────────

    internal static TSqlFragment Parse(string sql)
    {
        var script = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        Assert.Empty(errors);
        return script;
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

    private static List<T> Collect<T>(TSqlFragment fragment) where T : TSqlFragment
    {
        var collector = new Collector<T>();
        fragment.Accept(collector);
        return collector.Found;
    }

    private static string ColumnName(ColumnReferenceExpression column) =>
        column.MultiPartIdentifier.Identifiers[^1].Value;

    private static string LastName(OrderByClause order) =>
        ColumnName((ColumnReferenceExpression)order.OrderByElements[^1].Expression);

    private static bool IsIntervalTime(ScalarExpression expression) =>
        expression is ColumnReferenceExpression column
        && ColumnName(column) is "start_time" or "end_time" or "first_execution_time";

    private static bool Holds(BooleanComparisonExpression comparison, Reader reader, DateTime start, DateTime end)
    {
        // first_execution_time at its earliest, which is the start of the row's interval.
        var left = ColumnName((ColumnReferenceExpression)comparison.FirstExpression) == "end_time" ? end : start;
        var right = (DateTime)Value(comparison.SecondExpression, reader);

        return comparison.ComparisonType switch
        {
            BooleanComparisonType.GreaterThan => left > right,
            BooleanComparisonType.GreaterThanOrEqualTo => left >= right,
            BooleanComparisonType.LessThan => left < right,
            BooleanComparisonType.LessThanOrEqualTo => left <= right,
            _ => throw new NotSupportedException(comparison.ComparisonType.ToString()),
        };
    }

    /// <summary>A date as SQL Server reads it: 0 is the first day of 1900.</summary>
    private static DateTime Date(object value) =>
        value is int days ? new DateTime(1900, 1, 1).AddDays(days) : (DateTime)value;

    private static bool IsTrue(BooleanExpression expression, Reader reader)
    {
        if (expression is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } both)
            return IsTrue(both.FirstExpression, reader) && IsTrue(both.SecondExpression, reader);

        var test = (BooleanComparisonExpression)expression;
        var order = ((IComparable)Value(test.FirstExpression, reader)).CompareTo(Value(test.SecondExpression, reader));
        return test.ComparisonType switch
        {
            BooleanComparisonType.GreaterThan => order > 0,
            BooleanComparisonType.GreaterThanOrEqualTo => order >= 0,
            BooleanComparisonType.LessThan => order < 0,
            BooleanComparisonType.LessThanOrEqualTo => order <= 0,
            _ => throw new NotSupportedException(test.ComparisonType.ToString()),
        };
    }

    private static object Value(ScalarExpression expression, Reader reader)
    {
        switch (expression)
        {
            case ColumnReferenceExpression column:
                return reader.Variables[ColumnName(column)];
            case SearchedCaseExpression choice:
                var when = choice.WhenClauses.FirstOrDefault(clause => IsTrue(clause.WhenExpression, reader));
                return Value(when?.ThenExpression ?? choice.ElseExpression, reader);
            case FunctionCall call when call.FunctionName.Value.Equals("DATEDIFF", StringComparison.OrdinalIgnoreCase):
                // DATEDIFF counts the boundaries crossed, so both ends are cut to the unit first.
                var unit = ((IdentifierLiteral)call.Parameters[0]).Value.ToUpperInvariant() switch
                {
                    "HOUR" => TimeSpan.TicksPerHour,
                    "MINUTE" => TimeSpan.TicksPerMinute,
                    "SECOND" => TimeSpan.TicksPerSecond,
                    var other => throw new NotSupportedException(other),
                };
                return (int)(Date(Value(call.Parameters[2], reader)).Ticks / unit
                    - Date(Value(call.Parameters[1], reader)).Ticks / unit);
            case VariableReference variable:
                return reader.Variables[variable.Name];
            case IntegerLiteral literal:
                return int.Parse(literal.Value);
            case RealLiteral real:
                return double.Parse(real.Value, CultureInfo.InvariantCulture);
            case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } plus:
                return (int)Value(plus.FirstExpression, reader) + (int)Value(plus.SecondExpression, reader);
            case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Multiply } times:
                return (double)Value(times.FirstExpression, reader) * (int)Value(times.SecondExpression, reader);
            case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Divide } over:
                return (double)Value(over.FirstExpression, reader) / (int)Value(over.SecondExpression, reader);
            case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negative:
                return -(int)Value(negative.Expression, reader);
            case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Subtract } minus:
                return (int)Value(minus.FirstExpression, reader) - (int)Value(minus.SecondExpression, reader);
            case FunctionCall call when call.FunctionName.Value.Equals("GETUTCDATE", StringComparison.OrdinalIgnoreCase):
                return Now;
            case FunctionCall call when call.FunctionName.Value.Equals("DATEADD", StringComparison.OrdinalIgnoreCase):
                var part = ((IdentifierLiteral)call.Parameters[0]).Value.ToUpperInvariant();
                var number = (int)Value(call.Parameters[1], reader);
                var date = Date(Value(call.Parameters[2], reader));
                return part switch
                {
                    "HOUR" => date.AddHours(number),
                    "DAY" => date.AddDays(number),
                    _ => throw new NotSupportedException(part),
                };
            default:
                throw new NotSupportedException(expression.GetType().Name);
        }
    }

    private static double? Number(ScalarExpression expression, Func<string, double> column) => expression switch
    {
        ColumnReferenceExpression reference => column(ColumnName(reference)),
        IntegerLiteral literal => int.Parse(literal.Value),
        NullIfExpression nullIf => Number(nullIf.FirstExpression, column) == Number(nullIf.SecondExpression, column)
            ? null
            : Number(nullIf.FirstExpression, column),
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.Divide } divide =>
            Number(divide.FirstExpression, column) / Number(divide.SecondExpression, column),
        _ => throw new NotSupportedException(expression.GetType().Name),
    };
}
