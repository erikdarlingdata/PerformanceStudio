using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1053: "Search server" sends the condition a column filter states, so TOP N cuts only rows that
/// match it, and a number filter reads and matches numbers as the grid writes them.
/// </summary>
public class QueryStoreSearchServerTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    private static readonly FilterOperator[] Comparisons =
    [
        FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.GreaterThan,
        FilterOperator.GreaterThanOrEqual, FilterOperator.LessThan, FilterOperator.LessThanOrEqual,
    ];

    // ---- numbers sent to the server -----------------------------------------------------------

    [Theory]
    [InlineData("AvgCpu", "12.3")]
    [InlineData("AvgCpu", "12.4")]
    [InlineData("AvgCpu", "0.05")]
    [InlineData("AvgCpu", "0.1")]
    [InlineData("AvgCpu", "0.003")]
    [InlineData("AvgCpu", "0")]
    [InlineData("AvgCpu", "12.34")]
    [InlineData("AvgCpu", "-1")]
    [InlineData("AvgDuration", "1234.5")]
    [InlineData("Executions", "5")]
    [InlineData("Executions", "5.5")]
    public void TheServerKeepsTheRowsTheColumnFilterKeeps(string column, string typed)
    {
        double[] microseconds =
        [
            0, 0.4, 2.5, 2.9, 3, 3.4999, 3.5, 44.9, 45, 49.999, 50, 50.1, 54.9, 99, 100, 149.9, 150, 151,
            12250, 12299, 12300, 12340, 12349.99, 12350, 12351, 12400, 12449, 12450, 1234449, 1234500, 1234550,
        ];
        WithGrid(grid =>
        {
            foreach (var op in Comparisons)
            {
                Promote(grid, column, op, typed);
                var filter = ServerFilter(grid)!;
                var sent = column switch
                {
                    "AvgCpu" => filter.AvgCpuMs,
                    "AvgDuration" => filter.AvgDurationMs,
                    _ => filter.Executions,
                };
                Assert.NotNull(sent);
                foreach (var us in microseconds)
                {
                    var plan = new QueryStorePlan { AvgCpuTimeUs = us, AvgDurationUs = us, CountExecutions = (long)us };
                    var value = column == "Executions" ? plan.CountExecutions : us / 1000.0;
                    var shown = (bool)Invoke(grid, "RowMatchesAllFilters", Row(plan))!;
                    Assert.True(shown == Keeps(sent!, value), $"{op} {typed} on {value}: the grid says {shown}");
                }
            }
        });
    }

    /// <summary>A float parameter on the server is 0 or a normal number.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("1e-310")]
    [InlineData("-1e-310")]
    public void NoEndIsOutsideTheServersFloatRange(string typed)
    {
        WithGrid(grid =>
        {
            foreach (var column in new[] { "Executions", "AvgCpu", "AvgDuration" })
            foreach (var op in Comparisons)
            {
                Promote(grid, column, op, typed);
                var filter = ServerFilter(grid)!;
                var sent = (column == "Executions" ? filter.Executions : column == "AvgCpu" ? filter.AvgCpuMs : filter.AvgDurationMs)!;
                foreach (var end in new[] { sent.Low, sent.High })
                    Assert.True(end is null or 0 || double.IsNormal(end.Value), $"{column} {op} {typed} sends {end:R}");

                // The nearest values a row can hold: none, and one microsecond over a long's worth of runs.
                foreach (var value in new[] { 0, 1e-22 })
                {
                    var shown = QueryStoreMetricFormat.FormatCell(value, 1);
                    var number = double.Parse(typed, CultureInfo.InvariantCulture);
                    var cell = double.Parse(shown, CultureInfo.CurrentCulture);
                    if (column == "Executions")
                        continue;
                    Assert.True(Keeps(sent, value) == (op switch
                    {
                        FilterOperator.Equals => cell == number,
                        FilterOperator.NotEquals => cell != number,
                        FilterOperator.GreaterThan => value > number,
                        FilterOperator.GreaterThanOrEqual => value >= number,
                        FilterOperator.LessThan => value < number,
                        _ => value <= number,
                    }), $"{column} {op} {typed} on {value}");
                }
            }
        });
    }

    /// <summary>The whole left side: without the cast or the division by 1000 other rows match.</summary>
    [Theory]
    [InlineData("top", "ps.total_{0}_us / NULLIF(ps.total_executions, 0) / 1000e0")]
    [InlineData("hash", "CAST(CAST(SUM(ps.total_{0}_us) AS bigint) AS float) / NULLIF(SUM(ps.total_executions), 0) / 1000e0")]
    [InlineData("module", "CAST(CAST(SUM(ps.total_{0}_us) AS bigint) AS float) / NULLIF(SUM(ps.total_executions), 0) / 1000e0")]
    public void AnAverageIsWorkedOutAsTheGridDoes(string view, string average)
    {
        WithGrid(grid =>
        {
            Promote(grid, "AvgCpu", FilterOperator.GreaterThan, "0.5");
            Promote(grid, "AvgDuration", FilterOperator.LessThanOrEqual, "7");

            var sql = Build(view, ServerFilter(grid)!).Sql;

            Assert.Contains($"({string.Format(CultureInfo.InvariantCulture, average, "cpu")} > @avgCpuMsLow)", sql);
            Assert.Contains($"({string.Format(CultureInfo.InvariantCulture, average, "duration")} <= @avgDurationMsHigh)", sql);
        });
    }

    private static bool Keeps(QueryStoreNumberFilter f, double value) => f.Outside != (
        (f.Low is not { } low || (f.LowOpen ? value > low : value >= low))
        && (f.High is not { } high || (f.HighOpen ? value < high : value <= high)));

    [Theory]
    [InlineData("top")]
    [InlineData("hash")]
    [InlineData("module")]
    public void AConditionIsInTheRankingStepWithItsValueAsAParameter(string view)
    {
        WithGrid(grid =>
        {
            Promote(grid, "Executions", FilterOperator.GreaterThan, "5");
            Promote(grid, "AvgCpu", FilterOperator.LessThan, "0.5");

            var (sql, parameters) = Build(view, ServerFilter(grid)!);

            var executions = view == "top" ? "ps.total_executions" : "SUM(ps.total_executions)";
            var condition = sql.IndexOf($"({executions} > @executionsLow)", StringComparison.Ordinal);
            Assert.True(condition > 0);
            Assert.True(condition < sql.IndexOf("SELECT TOP (1)", StringComparison.Ordinal));
            Assert.Contains("< @avgCpuMsHigh)", sql);
            Assert.Equal(5.0, parameters.Single(p => p.ParameterName == "@executionsLow").Value);
            Assert.Equal(0.5, parameters.Single(p => p.ParameterName == "@avgCpuMsHigh").Value);
        });
    }

    [Theory]
    [InlineData(FilterOperator.GreaterThan, "5.7", 5)]
    [InlineData(FilterOperator.LessThan, "5", null)]
    public void ApplyKeepsTheExactConditionUntilItsBoxChanges(FilterOperator op, string typed, int? box)
    {
        WithGrid(grid =>
        {
            Promote(grid, "Executions", op, typed);
            var sent = ServerFilter(grid)!.Executions;
            var min = grid.FindControl<NumericUpDown>("MinExecBox")!;
            Assert.Equal((decimal?)box, min.Value);

            Invoke(grid, "ApplyServerFilters_Click", null, new RoutedEventArgs());
            Assert.Equal(sent, ServerFilter(grid)!.Executions);

            min.Value = 9;
            Invoke(grid, "ApplyServerFilters_Click", null, new RoutedEventArgs());
            Assert.Null(ServerFilter(grid)!.Executions);
            Assert.Equal(9, ServerFilter(grid)!.MinExecutions);
        });
    }

    [Fact]
    public void ClosingTheChipOfAConditionTakesItOff()
    {
        WithGrid(grid =>
        {
            Promote(grid, "AvgCpu", FilterOperator.Equals, "0.5");

            Invoke(grid, "ChipRemove_Click", new Button { Tag = ServerFilterKind.MinCpuMs }, new RoutedEventArgs());

            Assert.Null(ServerFilter(grid));
        });
    }

    // ---- Equals on text -----------------------------------------------------------------------

    [Theory]
    [InlineData("top")]
    [InlineData("hash")]
    [InlineData("module")]
    public void EqualsOnTextAndModuleIsEqualsOnTheServer(string view)
    {
        WithGrid(grid =>
        {
            Promote(grid, "QueryText", FilterOperator.Equals, " SELECT 1");
            Promote(grid, "ModuleName", FilterOperator.Equals, "dbo.Sales%2026");
            Invoke(grid, "ApplyServerFilters_Click", null, new RoutedEventArgs());

            var (sql, parameters) = Build(view, ServerFilter(grid)!);

            Assert.Contains("query_sql_text = @filterQueryText", sql);
            // T-SQL's = pads the shorter side with spaces, and the grid's Equals does not.
            Assert.Contains("DATALENGTH(qsqt.query_sql_text) = DATALENGTH(@filterQueryText)", sql);
            Assert.Contains("= @filterModule", sql);
            Assert.DoesNotContain("LIKE", sql);
            Assert.Equal(" SELECT 1", parameters.Single(p => p.ParameterName == "@filterQueryText").Value);
            Assert.Equal("dbo.Sales%2026", parameters.Single(p => p.ParameterName == "@filterModule").Value);
        });
    }

    [Fact]
    public void AModuleTypedInSearchByStillTakesAPercentAsAWildcard()
    {
        var state = new QueryStoreServerFilterState();
        state.SetExactModule("dbo.a%");
        state.SetModule("dbo.a%");

        Assert.Contains("LIKE @filterModule", Build("top", state.BuildFilter()!).Sql);
    }

    // ---- reading a number ---------------------------------------------------------------------

    [Theory]
    [InlineData("de-DE", "1.5", null)]
    [InlineData("de-DE", "1.500", 1500.0)]
    [InlineData("de-DE", "1,5", 1.5)]
    [InlineData("de-DE", "1.500,25", 1500.25)]
    [InlineData("de-DE", "1,500.5", null)]
    [InlineData("en-US", "1,5", null)]
    [InlineData("en-US", "1000,000", null)]
    [InlineData("en-US", ",500", null)]
    [InlineData("en-US", "1,,500", null)]
    [InlineData("en-US", "-1,234,567.5", -1234567.5)]
    [InlineData("en-US", " 1500 ", 1500.0)]
    [InlineData("en-US", "1e3", 1000.0)]
    [InlineData("hi-IN", "12,34,567", 1234567.0)]
    [InlineData("hi-IN", "1,234,567", null)]
    [InlineData("fr-FR", "1 500", 1500.0)]
    [InlineData("fr-FR", "1 5", null)]
    [InlineData("fr-FR", "1\u00A0500", 1500.0)]
    [InlineData("fr-FR", "1\u202F500", 1500.0)]
    [InlineData("nb-NO", "1\u202F500", 1500.0)]
    [InlineData("de-CH", "1'500.5", 1500.5)]
    [InlineData("de-CH", "1\u2019500.5", 1500.5)]
    [InlineData("de-CH", "1'5", null)]
    [InlineData("en-US", "1'500", null)]
    [InlineData("en-US", "1 500", null)]
    public void GroupSeparatorsCountOnlyWhereTheCulturePutsThem(string culture, string typed, double? number)
    {
        InCulture(culture, () =>
        {
            Assert.Equal(number.HasValue, ColumnFilterValue.TryReadNumber(typed, out var read));
            if (number is { } expected)
                Assert.Equal(expected, read);
            Assert.Equal(number is null,
                ColumnFilterValue.Refusal(ColumnFilterKind.Number, FilterOperator.GreaterThan, typed) is not null);
        });
    }

    /// <summary>The Min boxes and Top N read a typed number as the filters do.</summary>
    [Theory]
    [InlineData("MinExecBox")]
    [InlineData("MinCpuBox")]
    [InlineData("MinDurBox")]
    [InlineData("TopNBox")]
    public void ANumberBoxReadsAGroupSeparatorOnlyInItsPlace(string name)
    {
        WithGrid(grid => InCulture("de-DE", () =>
        {
            // The box reads its text only once it is in a window.
            var window = new Window { Content = grid, Width = 1200, Height = 800 };
            window.Show();
            grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = true;
            window.UpdateLayout();
            var box = grid.FindControl<NumericUpDown>(name)!;
            Assert.True(box.IsInitialized);
            box.NumberFormat = CultureInfo.CurrentCulture.NumberFormat;
            box.Maximum = 5000;
            box.Value = 7;

            box.Text = "1.5";
            Assert.Equal(7, box.Value);
            box.Text = "1.500";
            Assert.Equal(1500, box.Value);
            box.Text = "2,5";
            // Top N takes no fraction.
            Assert.Equal(name == "TopNBox" ? 1500 : 2.5m, box.Value);
            box.Text = "";
            Assert.Null(box.Value);
            box.Value = 1234;
            Assert.Equal("1234", box.Text);
            window.Close();
        }));
    }

    /// <summary>Typed a key at a time: the digits before a refused separator are never the number.</summary>
    [Theory]
    [InlineData("de-DE", "1.5", null)]
    [InlineData("de-DE", "1.500", 1500)]
    [InlineData("en-US", "1,5", null)]
    [InlineData("en-US", "1,500", 1500)]
    [InlineData("en-US", "12x", null)]
    [InlineData("en-US", "", null)]
    public void ARefusedTextGivesTheBoxBackWhatItHadAtFocus(string culture, string typed, int? number)
    {
        foreach (var name in new[] { "MinExecBox", "MinCpuBox", "MinDurBox", "TopNBox" })
        foreach (var leave in new[] { "Tab", "Enter", "Click" })
        {
            WithNumberBox(culture, name, (window, grid, box) =>
            {
                var optional = name != "TopNBox";
                var refused = number is null && (typed.Length > 0 || !optional);
                decimal? expected = refused ? 7 : number;

                Type(window, box, typed);
                // F5 and a button's Click read the number before the box is left.
                if (typed.Length > 0)
                    Assert.Equal(expected, box.Value);
                if (!optional)
                    Assert.Equal((int)expected!, Field(grid, "_topN"));

                if (leave == "Click")
                    Assert.True(grid.FindControl<Button>("FetchButton")!.Focus());
                else
                    window.KeyPressQwerty(leave == "Tab" ? PhysicalKey.Tab : PhysicalKey.Enter, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(leave == "Enter", box.IsKeyboardFocusWithin);
                Assert.Equal(expected, box.Value);
                // Enter leaves a number that was taken as it was typed.
                if (refused || leave != "Enter")
                    Assert.Equal(expected?.ToString() ?? "", box.Text ?? "");
                Assert.Equal(refused, ToolTip.GetIsOpen(box));
                Assert.Equal(refused, ToolTip.GetTip(box) is not null);
            });
        }
    }

    /// <summary>The button's Click with the focus still in the box, as a key can raise it.</summary>
    [Theory]
    [InlineData("de-DE", "1.5")]
    [InlineData("en-US", "1,5")]
    [InlineData("en-US", "-5")]
    public void ApplyWithTheFocusInTheBoxNeverSendsTheDigitsBeforeARefusedOne(string culture, string typed)
    {
        WithNumberBox(culture, "MinCpuBox", (window, grid, box) =>
        {
            Type(window, box, typed);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Type(window, box, typed);
            Assert.True(box.IsKeyboardFocusWithin);

            Invoke(grid, "ApplyServerFilters_Click", null, new RoutedEventArgs());

            var state = Field(grid, "_serverFilterState");
            var expected = new QueryStoreServerFilterState();
            expected.SetMinCpuMs(7);
            Assert.Equal(expected.GetActiveChips().Select(c => c.Label),
                ((QueryStoreServerFilterState)state!).GetActiveChips().Select(c => c.Label));
        });
    }

    [Fact]
    public void ClearingTheFiltersClearsWhatABoxGoesBackTo()
    {
        WithNumberBox("en-US", "MinCpuBox", (window, grid, box) =>
        {
            grid.FindControl<Button>("FetchButton")!.Focus();
            Invoke(grid, "ResetServerFilterPanelInputs");

            Type(window, box, "1,5");
            grid.FindControl<Button>("FetchButton")!.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.Null(box.Value);
            Assert.Equal("", box.Text ?? "");
        });
    }

    /// <summary>The box is empty before the refused text and after it, so its value never changes.</summary>
    [Theory]
    [InlineData("clear")]
    [InlineData("chip")]
    [InlineData("focus")]
    public void TheNoteOnARefusedTextGoes(string by)
    {
        WithNumberBox("en-US", "MinCpuBox", (window, grid, box) =>
        {
            box.Value = null;
            Type(window, box, "1,5");
            grid.FindControl<Button>("FetchButton")!.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(box.Value);
            Assert.Same(box.FindResource("ErrorBrush"), box.BorderBrush);

            if (by == "clear")
                Invoke(grid, "ResetServerFilterPanelInputs");
            else if (by == "chip")
                Invoke(grid, "ResetPanelInputForKind", ServerFilterKind.MinCpuMs);
            else
                box.GetVisualDescendants().OfType<TextBox>().Single().Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.NotSame(box.FindResource("ErrorBrush"), box.BorderBrush);
            Assert.Null(ToolTip.GetTip(box));
            Assert.False(ToolTip.GetIsOpen(box));
        });
    }

    /// <summary>A refused text goes back to the last number the box showed, not the one before it.</summary>
    [Theory]
    [InlineData("2000", 200)]
    [InlineData("100", 100)]
    [InlineData("Spin", 8)]
    public void ARefusedTextGoesBackToWhatEnterOrASpinShowed(string how, int expected)
    {
        WithNumberBox("en-US", "TopNBox", (window, grid, box) =>
        {
            if (how != "Spin")
            {
                Type(window, box, how);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            }
            else
            {
                Type(window, box, "7");
                window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expected, box.Value);

            Type(window, box, "1,5");
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(expected, box.Value);
            Assert.Equal(expected, Field(grid, "_topN"));
        }, ownLimits: true);
    }

    /// <summary>The user goes to another window with a refused text in the box, and comes back.</summary>
    [Fact]
    public void TheNoteIsStillThereAfterASwitchOfWindows()
    {
        WithNumberBox("en-US", "TopNBox", (window, _, box) =>
        {
            Raise(window, "Activated");
            Type(window, box, "1,5");

            Raise(window, "Deactivated");
            Raise(window, "LostFocus");
            Assert.False(box.IsKeyboardFocusWithin);
            var floats = ToolTip.GetIsOpen(box);
            Assert.Equal(7, box.Value);

            Raise(window, "Activated");
            Assert.True(box.IsKeyboardFocusWithin);
            Assert.Same(box.FindResource("ErrorBrush"), box.BorderBrush);
            Assert.True(ToolTip.GetIsOpen(box));
            Assert.False(floats, "the note was over the other window");

            // Typing a good number takes it down as before.
            Type(window, box, "9");
            Assert.NotSame(box.FindResource("ErrorBrush"), box.BorderBrush);
        }, ownLimits: true);
    }

    /// <summary>What the platform tells a window: Activated, Deactivated or LostFocus.</summary>
    private static void Raise(Window window, string callback)
    {
        var platform = typeof(TopLevel)
            .GetProperty("PlatformImpl", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetValue(window)!;
        ((Action)platform.GetType().GetProperty(callback)!.GetValue(platform)!)();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The Settings allow 200, so the box does.</summary>
    [Theory]
    [InlineData("150", 150, false)]
    [InlineData("2000", 200, true)]
    [InlineData("0", 1, true)]
    public void TopNStaysInItsLimits(string typed, int expected, bool noted)
    {
        WithNumberBox("en-US", "TopNBox", (window, grid, box) =>
        {
            Type(window, box, typed);
            grid.FindControl<Button>("FetchButton")!.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(expected, box.Value);
            Assert.Equal(expected, Field(grid, "_topN"));
            Assert.Equal(noted, ToolTip.GetIsOpen(box));
        }, ownLimits: true);
    }

    // ---- text matches on a number -------------------------------------------------------------

    [Theory]
    [InlineData("en-US", "Executions", FilterOperator.Contains, "1,000", true)]
    [InlineData("en-US", "Executions", FilterOperator.Contains, "1000", true)]
    [InlineData("en-US", "Executions", FilterOperator.StartsWith, "1,0", true)]
    [InlineData("en-US", "Executions", FilterOperator.EndsWith, ",001", false)]
    [InlineData("en-US", "AvgCpu", FilterOperator.EndsWith, "12.3", true)]
    [InlineData("en-US", "AvgCpu", FilterOperator.Contains, "12.34", false)]
    [InlineData("de-DE", "Executions", FilterOperator.Contains, "1.000", true)]
    [InlineData("fr-FR", "Executions", FilterOperator.Contains, "1 000", true)]
    [InlineData("fr-FR", "Executions", FilterOperator.Contains, "1\u00A0000", true)]
    [InlineData("de-CH", "Executions", FilterOperator.StartsWith, "1'0", true)]
    [InlineData("de-CH", "Executions", FilterOperator.Contains, "1000", true)]
    [InlineData("en-US", "QueryId", FilterOperator.Contains, "234", true)]
    public void ATextMatchReadsTheCell(string culture, string column, FilterOperator op, string typed, bool matches)
    {
        WithGrid(grid => InCulture(culture, () =>
        {
            Invoke(grid, "OnFilterApplied", null, new FilterAppliedEventArgs { FilterState = Typed(column, op, typed) });

            var row = Row(new QueryStorePlan { QueryId = 12345, CountExecutions = 1000, AvgCpuTimeUs = 12345 });
            Assert.Equal(matches, (bool)Invoke(grid, "RowMatchesAllFilters", row)!);
        }), openPopup: true);
    }

    // ---- plumbing -----------------------------------------------------------------------------

    private static (string Sql, List<SqlParameter> Parameters) Build(string view, QueryStoreFilter filter) => view switch
    {
        "hash" => QueryStoreService.BuildGroupedByQueryHashSql(1, "cpu", filter, Start, End),
        "module" => QueryStoreService.BuildGroupedByModuleSql(1, "cpu", filter, Start, End),
        _ => QueryStoreService.BuildTopPlansSql(1, "cpu", 24, filter, Start, End),
    };

    /// <summary>A number box of a shown grid, with 7 in it and the focus.</summary>
    private static void WithNumberBox(string culture, string name, Action<Window, QueryStoreGridControl, NumericUpDown> test,
        bool ownLimits = false)
    {
        WithGrid(grid => InCulture(culture, () =>
        {
            var window = new Window { Content = grid, Width = 1200, Height = 800 };
            window.Show();
            try
            {
                grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = true;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var box = grid.FindControl<NumericUpDown>(name)!;
                box.NumberFormat = CultureInfo.CurrentCulture.NumberFormat;
                if (!ownLimits)
                    box.Maximum = 5000;
                box.Value = 7;
                test(window, grid, box);
            }
            finally { window.Close(); }
        }));
    }

    /// <summary>Types over the box's whole text, a character at a time. No text empties the box.</summary>
    private static void Type(Window window, NumericUpDown box, string text)
    {
        var inner = box.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.True(inner.Focus());
        inner.SelectAll();
        if (text.Length == 0)
            window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        foreach (var c in text)
        {
            window.KeyTextInput(c.ToString());
            Dispatcher.UIThread.RunJobs();
        }
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(text, box.Text ?? "");
    }

    private static object? Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    private static void InCulture(string name, Action test)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(name, useUserOverride: false);
            test();
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    private static void WithGrid(Action<QueryStoreGridControl> test, bool openPopup = false)
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(), new ServerUtcOffset(), initialDatabase: "master",
                databases: new List<string> { "master" });
            grid.GetType().GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(grid, "this is not a connection string");
            try
            {
                if (openPopup)
                    Invoke(grid, "EnsureFilterPopup");
                InCulture("en-US", () => test(grid));
            }
            finally { grid.CancelFetch(); }
        });
    }

    private static QueryStoreRow Row(QueryStorePlan plan) => new(plan, new ServerUtcOffset());

    private static ColumnFilterState Typed(string column, FilterOperator op, string value) =>
        new() { ColumnName = column, Operator = op, Value = value };

    private static void Promote(QueryStoreGridControl grid, string column, FilterOperator op, string value) =>
        Invoke(grid, "PromoteColumnFilterToServer", column, Typed(column, op, value));

    private static QueryStoreFilter? ServerFilter(QueryStoreGridControl grid) =>
        ((QueryStoreServerFilterState)grid.GetType()
            .GetField("_serverFilterState", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(grid)!).BuildFilter();

    private static object? Invoke(object target, string method, params object?[] args) =>
        target.GetType()
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .Invoke(target, args);

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
