using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The desktop plan viewer faults of #918 and #892: row counts cut on a node, a badge that counted
/// info findings as warnings, an EXEC argument called a local variable, "0ms" and "0 KB" for values
/// a plan does not have, previews that start with ";", a minimap that kept a closed selection, a
/// Wait Stats card that cut its rows, percentages without separators, and a tooltip that set a
/// per-execution estimate beside a total.
///
/// <para>Headless text metrics: a character is FontSize DIP wide (see <see cref="HeadlessUi"/>).</para>
/// </summary>
public class PlanViewerIssue918Tests
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>The text room in an operator box.</summary>
    private const double NodeTextRoom = PlanLayoutEngine.NodeWidth - 16;

    // ---- #892: the operator tooltip -------------------------------------------------------

    [Fact]
    public void NodeTooltip_SetsTheEstimateForAllExecutionsBesideTheActualTotal()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            var join = Node("Nested Loops", actual: 150, estimate: 150);
            var outer = Child(join, Node("Index Scan", actual: 100, estimate: 100));
            var inner = Child(join, Node("Index Seek", actual: 150, estimate: 2, executions: 100));

            var innerRows = TooltipRows(Invoke<Border>(viewer, "BuildNodeTooltipContent", inner, null));
            Assert.Equal("150", innerRows["Actual Rows"]);
            Assert.Equal("200", innerRows["Estimated Rows"]);
            Assert.Equal(MetricFormatter.FormatEstimatedRows(2), innerRows["Estimated Rows Per Execution"]);

            var outerRows = TooltipRows(Invoke<Border>(viewer, "BuildNodeTooltipContent", outer, null));
            Assert.Equal("100", outerRows["Estimated Rows"]);
            Assert.False(outerRows.ContainsKey("Estimated Rows Per Execution"));
        });
    }

    // ---- #892 and item 1: memory rows ------------------------------------------------------

    [Fact]
    public void MemoryGrantInfo_LeavesOutTheValuesThePlanDoesNotHave()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, _) = Load("eager_table_spool_plan.sqlplan");
            var rows = StatementRows(viewer);
            var update = rows[4].Statement;
            Named<DataGrid>(viewer, "StatementsGrid").SelectedIndex = 4;
            Invoke(viewer, "ShowPropertiesPanel", update.RootNode!);

            var memory = Section(viewer, "Memory Grant Info");
            Assert.NotNull(memory);
            Assert.Contains("Serial Desired", memory!.Keys);
            Assert.DoesNotContain("0 KB", memory.Values);
            Assert.DoesNotContain("Desired", memory.Keys);
            Assert.DoesNotContain("Granted", memory.Keys);
            Assert.DoesNotContain("Max Used", memory.Keys);
        });
    }

    [Fact]
    public void MemoryGrantInfo_KeepsAZeroMaxUsedWhenMemoryWasGranted()
    {
        HeadlessUi.Run(() =>
        {
            var memory = MemorySectionFor(new MemoryGrantInfo { GrantedMemoryKB = 1024, HasMaxUsedMemory = true });
            Assert.NotNull(memory);
            Assert.Equal(new[] { "Granted", "Max Used" }, memory!.Keys.ToArray());
            Assert.Equal("0 KB", memory["Max Used"]);

            // A plan that does not report the value is not one that used nothing.
            var unreported = MemorySectionFor(new MemoryGrantInfo { GrantedMemoryKB = 1024 });
            Assert.Equal(new[] { "Granted" }, unreported!.Keys.ToArray());
        });
    }

    [Fact]
    public void MemoryGrantInfo_IsLeftOutWhenEveryValueIsZero()
    {
        HeadlessUi.Run(() => Assert.Null(MemorySectionFor(new MemoryGrantInfo())));
    }

    // ---- item 2 and item 9: the row line on a node ----------------------------------------

    [Theory]
    [InlineData(7_385_957, 8_820_150, "7.39M of 8.82M")]
    [InlineData(2_150_000_000, 1_000_000_000, "2.15B of 1B (215%)")]
    [InlineData(999_999, 999_999, "1M of 1M (100%)")]
    [InlineData(37_332_131, 680.98, "37.3M of 681")]
    public void NodeRowLine_WritesShorterCountsWhenTheFullTextDoesNotFit(double actual, double estimate, string label)
    {
        HeadlessUi.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                var viewer = Render(Statement(Node("Table Scan", actual, estimate)));

                var line = RowLine(viewer);
                Assert.Equal(label, line.Text);
                Assert.Equal(TextTrimming.None, line.TextTrimming);
                Assert.True(line.Text!.Length * line.FontSize <= NodeTextRoom + 0.5,
                    $"\"{line.Text}\" at {line.FontSize} is wider than the box's {NodeTextRoom}");

                var tooltip = TooltipRows((Border)ToolTip.GetTip(NodeBoxes(viewer).Single())!);
                Assert.Equal(((long)actual).ToString("N0", CultureInfo.InvariantCulture), tooltip["Actual Rows"]);
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        });
    }

    [Fact]
    public void NodeRowLine_KeepsFullNumbersWhenTheyFit()
    {
        HeadlessUi.Run(() =>
        {
            var line = RowLine(Render(Statement(Node("Table Scan", actual: 5, estimate: 4))));

            Assert.Equal("5 of 4 (125%)", line.Text);
            Assert.Equal(10, line.FontSize);
        });
    }

    [Fact]
    public void ALargeRowPercentage_HasThousandsSeparators()
    {
        Assert.Equal("37,332,131 of 680.98 (5,482,119%)",
            PlanRowAccuracy.FormatActualOfExpected(37_332_131, 680.98, CultureInfo.InvariantCulture));
    }

    // ---- item 3: the warning badge --------------------------------------------------------

    [Fact]
    public void TheBadge_NamesAnInfoFindingAsSuch()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, _) = Load("key_lookup_plan.sqlplan");
            var row = Assert.Single(StatementRows(viewer));
            Assert.Equal(0, row.Critical + row.Warnings);

            var texts = CanvasTexts(viewer);
            Assert.Contains("1 info", texts.Select(t => t.Text));
            Assert.DoesNotContain("1 warning", texts.Select(t => t.Text));
            Assert.DoesNotContain("\u26A0", texts.Select(t => t.Text));
        });
    }

    [Fact]
    public void TheBadge_CountsTheWarningsTheListCounts_AndItsTooltipListsEveryFinding()
    {
        HeadlessUi.Run(() =>
        {
            var root = Node("SELECT", actual: 1, estimate: 1);
            root.Warnings.Add(Warning("Critical rule", PlanWarningSeverity.Critical));
            root.Warnings.Add(Warning("Info rule", PlanWarningSeverity.Info));
            root.Warnings.Add(Warning("Second info rule", PlanWarningSeverity.Info));
            root.Warnings.Add(Warning("Suppressed rule", PlanWarningSeverity.Warning, suppressed: true));
            var statement = Statement(root);
            statement.PlanWarnings.Add(Warning("Statement rule", PlanWarningSeverity.Warning));

            var viewer = Render(statement);

            Assert.Contains("2 warnings", CanvasTexts(viewer).Select(t => t.Text));
            var tooltip = (Border)ToolTip.GetTip(NodeBoxes(viewer).Single())!;
            var listed = tooltip.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
            Assert.Contains(listed, t => t.Contains("Critical rule"));
            Assert.Contains(listed, t => t.Contains("Info rule"));
            Assert.Contains(listed, t => t.Contains("Statement rule"));
            Assert.DoesNotContain(listed, t => t.Contains("Suppressed rule"));
        });
    }

    // ---- #929: one count on every surface ------------------------------------------------

    [Theory]
    [InlineData("key_lookup_plan.sqlplan")]
    [InlineData("row_goal_plan.sqlplan")]
    [InlineData("param-sniffing-posttypeid2.sqlplan")]
    public void TheListTheReportAndTheMcpSession_CountTheSameWarnings_AndInfoFindingsApart(string plan)
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, _) = Load(plan);
            var rows = StatementRows(viewer);
            var onScreen = rows.Sum(r => r.Critical + r.Warnings);
            var critical = rows.Sum(r => r.Critical);
            var id = (string)Field(viewer, "_mcpSessionId");
            var session = PlanSessionManager.Instance.GetSession(id)!;
            var result = ResultMapper.Map(viewer.CurrentPlan!, plan);
            var info = result.Summary.InfoFindings;

            Assert.Equal(onScreen, session.WarningCount);
            Assert.Equal(onScreen, result.Summary.TotalWarnings);
            Assert.Equal(critical, session.CriticalWarningCount);
            var summaryLine = TextFormatter.Format(result).Split('\n')
                .Single(l => l.StartsWith("Warnings: ", StringComparison.Ordinal)).TrimEnd('\r');
            Assert.Equal($"Warnings: {onScreen} ({critical} critical)" + (info > 0 ? $", {info} info" : ""), summaryLine);

            var operations = new PlanOperations(PlanSessionManager.Instance);
            using var listed = JsonDocument.Parse(McpPlanTools.GetPlanWarnings(PlanSessionManager.Instance, operations, id));
            Assert.Equal(onScreen, listed.RootElement.GetProperty("warning_count").GetInt32());
            Assert.Equal(info, listed.RootElement.GetProperty("info_count").GetInt32());
            Assert.Equal(onScreen + info, listed.RootElement.GetProperty("warnings").GetArrayLength());
        });
    }

    [Fact]
    public void ANodeWithOnlyInfoFindings_HasNoWarningTriangle()
    {
        HeadlessUi.Run(() =>
        {
            var root = Node("Nested Loops", actual: 1, estimate: 1);
            root.Warnings.Add(Warning("Info rule", PlanWarningSeverity.Info));
            var child = Child(root, Node("Table Scan", actual: 1, estimate: 1));
            child.Warnings.Add(Warning("Real rule", PlanWarningSeverity.Warning));

            var viewer = Render(Statement(root));

            var marked = NodeBoxes(viewer)
                .Where(b => b.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "!"))
                .ToList();
            var box = Assert.Single(marked);
            Assert.Contains("Table Scan", box.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
        });
    }

    [Theory]
    [InlineData("Info", false)]
    [InlineData("Warning", true)]
    public void TheHtmlExport_MarksAnOperatorForAWarningAndNotForAnInfoFinding(string severity, bool marked)
    {
        var node = new OperatorResult
        {
            PhysicalOp = "Table Scan",
            Warnings = { new WarningResult { Type = "rule", Severity = severity, Message = "rule" } }
        };
        var result = new AnalysisResult
        {
            Statements = { new StatementResult { StatementText = "SELECT 1", OperatorTree = node } }
        };

        var html = HtmlExporter.Export(result, "report");

        Assert.Equal(marked, html.Contains("class=\"op-warn-icon\"", StringComparison.Ordinal));
        Assert.Equal(marked, html.Contains("op-node has-warnings", StringComparison.Ordinal));
    }

    // ---- #929: the row line's smallest type, and the counts beside its percentage ----------

    [Theory]
    [InlineData(37_000_000, 1, "37M of 1")]
    [InlineData(12_340, 12_350, "12.3K of 12.4K")]
    [InlineData(150, 10_045, "150 of 10,045 (1%)")]
    [InlineData(10_040, 99, "10K of 99 (10,141%)")]
    public void NodeRowLine_IsNeverUnderSevenPoints_NorShortCountsBesideAPercentageTheyDoNotGive(
        double actual, double estimate, string label)
    {
        HeadlessUi.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                var line = RowLine(Render(Statement(Node("Table Scan", actual, estimate))));

                Assert.Equal(label, line.Text);
                Assert.True(line.FontSize >= 7, $"\"{line.Text}\" is set at {line.FontSize}");
                Assert.True(line.Text!.Length * line.FontSize <= NodeTextRoom + 0.5,
                    $"\"{line.Text}\" at {line.FontSize} is wider than the box's {NodeTextRoom}");
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        });
    }

    /// <summary>Each way the line can be written, with set widths: the ones above are the headless font's (#929).</summary>
    [Theory]
    [InlineData(134, 90, "full", 10)]
    [InlineData(135, 134, "compact", 10)]
    [InlineData(250, 191, "compact", 7)]
    [InlineData(190, 192, "full", 7)]
    [InlineData(192, 192, "counts", 10)]
    [InlineData(191, null, "full", 7)]
    [InlineData(192, null, "counts", 10)]
    public void NodeRowLine_TakesTheFirstTextThatFits(int full, int? compact, string text, double size)
    {
        var line = PlanViewerControl.FitNodeRowLine("full", compact == null ? null : "compact", "counts",
            t => t == "full" ? full : t == "compact" ? compact!.Value : 60);

        Assert.Equal((text, size), line);
    }

    [Fact]
    public void AStatementsVariables_AreReadOnce()
    {
        var statement = new PlanStatement { StatementText = "SELECT @a" };
        var read = typeof(PlanViewerControl).GetMethod("UnresolvedVariables", Members)!;

        var first = (List<string>)read.Invoke(null, new object[] { statement })!;
        var second = (List<string>)read.Invoke(null, new object[] { statement })!;

        Assert.Equal("@a", Assert.Single(first));
        Assert.Same(first, second);
    }

    // ---- item 4: EXEC arguments -----------------------------------------------------------

    [Theory]
    [InlineData("EXEC dbo.ReproProc @code = N'123'", "")]
    [InlineData("EXEC p @a = @b", "@b")]
    [InlineData(";\r\nEXECUTE @rc = dbo.p @a= @b OUTPUT, @c =@d", "@b,@d")]
    [InlineData("exec @rc = p @val; SET @y = 1", "@val")]
    [InlineData("SELECT @x = a FROM t", "")]
    public void TheNameInFrontOfEqualsInAnExec_IsNotALocalVariable(string text, string expected)
    {
        var find = typeof(PlanViewerControl).GetMethod("FindUnresolvedVariables", Members)!;
        var names = (List<string>)find.Invoke(null, new object?[] { text, new List<PlanParameter>(), null })!;

        Assert.Equal(expected, string.Join(",", names));
    }

    [Fact]
    public void TheParametersCard_OfAnExec_NamesNoLocalVariable()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, _) = Load("exec_stored_procedure_plan.sqlplan");

            var notes = Named<StackPanel>(viewer, "ParametersContent").Children.OfType<TextBlock>().Select(t => t.Text ?? "");
            Assert.DoesNotContain(notes, t => t.StartsWith("Local variables detected", StringComparison.Ordinal));
        });
    }

    // ---- item 5 and item 6: the statement list --------------------------------------------

    [Fact]
    public void AStatementWithNoTimes_HasEmptyTimeCells_ThatSortLowest()
    {
        HeadlessUi.Run(() =>
        {
            var timed = Statement(Node("SELECT", 1, 1));
            timed.QueryTimeStats = new QueryTimeInfo { CpuTimeMs = 10, ElapsedTimeMs = 20 };
            var untimed = Statement(Node("SELECT", 1, 1));
            var zero = Statement(Node("SELECT", 1, 1));
            zero.QueryTimeStats = new QueryTimeInfo();

            var viewer = new PlanViewerControl();
            Invoke(viewer, "PopulateStatementsGrid", new List<StatementWithContainer>
            {
                new(timed, null), new(untimed, null), new(zero, null)
            });

            var rows = StatementRows(viewer);
            Assert.Equal("", rows[1].CpuDisplay);
            Assert.Equal("", rows[1].ElapsedDisplay);
            Assert.Equal("", rows[1].UdfDisplay);
            Assert.Equal(MetricFormatter.FormatDuration(0L), rows[2].CpuDisplay);
            Assert.Equal(MetricFormatter.FormatDuration(0L), rows[2].ElapsedDisplay);

            var timeColumns = Named<DataGrid>(viewer, "StatementsGrid").Columns
                .Where(c => c.Header is TextBlock { Text: "CPU" or "Elapsed" }).ToList();
            Assert.Equal(2, timeColumns.Count);
            Assert.All(timeColumns, c => Assert.True(c.CustomSortComparer!.Compare(rows[1], rows[2]) < 0));
        });
    }

    [Fact]
    public void ATimeTooLongForItsColumn_EndsInAnEllipsisAndItsTooltipHasAllOfIt()
    {
        HeadlessUi.Run(() =>
        {
            const long longTime = 1119 * 60_000 + 59_000;
            var whole = MetricFormatter.FormatDuration(longTime);
            var timed = Statement(Node("SELECT", 1, 1));
            timed.QueryTimeStats = new QueryTimeInfo { CpuTimeMs = longTime, ElapsedTimeMs = longTime };
            timed.QueryUdfElapsedTimeMs = longTime;

            var (viewer, window) = Load("key_lookup_plan.sqlplan");
            try
            {
                window.FontFamily = new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter");
                Invoke(viewer, "PopulateStatementsGrid", new List<StatementWithContainer>
                {
                    new(timed, null), new(Statement(Node("SELECT", 1, 1)), null)
                });
                Invoke(viewer, "ShowStatementsPanel");
                for (var i = 0; i < 3; i++)
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                }

                var rows = StatementRows(viewer);
                var columns = Named<DataGrid>(viewer, "StatementsGrid").Columns
                    .Where(c => c.Header is TextBlock { Text: "CPU" or "Elapsed" or "UDF" }).ToList();
                Assert.Equal(3, columns.Count);
                foreach (var column in columns)
                {
                    var cell = (TextBlock)column.GetCellContent(rows[0])!;
                    Assert.Equal(whole, cell.Text);
                    Assert.True(cell.TextLayout.TextLines[0].HasCollapsed, "the time is cut without an ellipsis");
                    Assert.Equal(whole, ToolTip.GetTip(cell));

                    // A statement with no times has no empty tooltip.
                    Assert.Null(ToolTip.GetTip((TextBlock)column.GetCellContent(rows[1])!));
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>Measured in the app's own font, not in headless one-em text.</summary>
    [Fact]
    public void TheTimeColumns_HoldAValueSuchAs59m59s_WithNoSidewaysScroll()
    {
        HeadlessUi.Run(() =>
        {
            const long longTime = 59 * 60_000 + 59_000;
            // Enough statements for the grid to need its vertical scroll bar too.
            var statements = Enumerable.Range(0, 60).Select(_ =>
            {
                var statement = Statement(Node("SELECT", 1, 1));
                statement.QueryTimeStats = new QueryTimeInfo { CpuTimeMs = longTime, ElapsedTimeMs = longTime };
                statement.QueryUdfElapsedTimeMs = longTime;
                return new StatementWithContainer(statement, null);
            }).ToList();

            var (viewer, window) = Load("key_lookup_plan.sqlplan");
            try
            {
                window.FontFamily = new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter");
                Invoke(viewer, "PopulateStatementsGrid", statements);
                Invoke(viewer, "ShowStatementsPanel");
                for (var i = 0; i < 3; i++)
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                }

                var grid = Named<DataGrid>(viewer, "StatementsGrid");
                var first = StatementRows(viewer)[0];
                var columns = grid.Columns.Where(c => c.Header is TextBlock { Text: "CPU" or "Elapsed" or "UDF" }).ToList();
                Assert.Equal(3, columns.Count);

                var cut = new List<string>();
                foreach (var column in columns)
                {
                    var cell = (TextBlock)column.GetCellContent(first)!;
                    Assert.Equal("59m 59s", cell.Text);
                    var whole = new TextBlock
                    {
                        Text = cell.Text, FontFamily = cell.FontFamily, FontSize = cell.FontSize, FontWeight = cell.FontWeight
                    };
                    whole.Measure(Size.Infinity);
                    if (cell.Bounds.Width < whole.DesiredSize.Width - 0.5)
                        cut.Add($"{((TextBlock)column.Header).Text}: {cell.Bounds.Width} px of {whole.DesiredSize.Width} px");
                }
                Assert.True(cut.Count == 0, string.Join("; ", cut));

                var bars = grid.GetVisualDescendants().OfType<ScrollBar>().ToList();
                Assert.True(bars.Single(b => b.Name == "PART_VerticalScrollbar").IsVisible);
                Assert.False(bars.Single(b => b.Name == "PART_HorizontalScrollbar").IsVisible,
                    "the widest set of columns has to fit the width the panel opens at");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("exec_stored_procedure_plan.sqlplan")]
    [InlineData("eager_table_spool_plan.sqlplan")]
    public void StatementPreviews_StartAtTheFirstText(string plan)
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, _) = Load(plan);

            foreach (var row in StatementRows(viewer))
            {
                var cut = row.QueryText.IndexOf(" > ", StringComparison.Ordinal);
                var preview = row.QueryText.StartsWith("dbo.", StringComparison.Ordinal) && cut > 0
                    ? row.QueryText[(cut + 3)..]
                    : row.QueryText;
                Assert.False(char.IsWhiteSpace(preview[0]) || preview[0] == ';', $"row {row.Index} starts \"{preview}\"");
                // The tooltip keeps the text as the plan has it.
                Assert.EndsWith(row.Statement.StatementText, row.FullQueryText);
            }
        });
    }

    // ---- item 7: the minimap --------------------------------------------------------------

    [Fact]
    public void ClosingTheProperties_ClearsTheMinimapsSelection()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load("key_lookup_plan.sqlplan");
            Invoke(viewer, "OpenMinimapPanel");
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var box = NodeBoxes(viewer)[1];
            var node = ((Dictionary<Border, PlanNode>)Field(viewer, "_nodeBorderMap"))[box];
            Invoke(viewer, "SelectNode", box, node);
            Assert.Single(MarkedInMinimap(viewer));

            Invoke(viewer, "ClosePropertiesPanel");
            Assert.Empty(MarkedInMinimap(viewer));

            Invoke(viewer, "CloseMinimapPanel");
            Invoke(viewer, "OpenMinimapPanel");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(Named<Canvas>(viewer, "MinimapCanvas").Children);
            Assert.Empty(MarkedInMinimap(viewer));
        });
    }

    /// <summary>The minimap waited for its first size by posting itself again, with no end once the window was closed.</summary>
    [Fact]
    public void AMinimapThatNeverGetsASize_IsNotWaitedFor()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load("key_lookup_plan.sqlplan");
            Invoke(viewer, "OpenMinimapPanel");
            window.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Empty(Named<Canvas>(viewer, "MinimapCanvas").Children);
        });
    }

    [Fact]
    public void AMinimapOpenedBeforeALayoutPass_IsDrawnByIt()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load("key_lookup_plan.sqlplan");
            Invoke(viewer, "OpenMinimapPanel");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.NotEmpty(Named<Canvas>(viewer, "MinimapCanvas").Children);
            window.Close();
        });
    }

    // ---- item 8: the Wait Stats card ------------------------------------------------------

    [Theory]
    [InlineData(1920)]
    [InlineData(700)]
    public void TheWaitStatsCard_DoesNotCutItsRows(double width)
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load("memory_grant_wait_plan.sqlplan", width);
            var statement = Statement(Node("SELECT", 1, 1));
            statement.WaitStats.Add(new WaitStatInfo { WaitType = "SOS_SCHEDULER_YIELD", WaitTimeMs = 123_456_789, WaitCount = 12_345_678 });
            statement.WaitStats.Add(new WaitStatInfo { WaitType = "PAGEIOLATCH_SH", WaitTimeMs = 10, WaitCount = 1 });
            statement.WaitBenefits.Add(new WaitBenefit { WaitType = "SOS_SCHEDULER_YIELD", MaxBenefitPercent = 55 });
            Invoke(viewer, "RenderStatement", statement);
            Named<Expander>(viewer, "InsightsExpander").IsExpanded = true;
            window.UpdateLayout();
            window.UpdateLayout();

            var cells = Named<StackPanel>(viewer, "WaitStatsContent").GetLogicalDescendants().OfType<TextBlock>().ToList();
            Assert.Equal(5, cells.Count);
            Assert.All(cells, c => Assert.True(c.Bounds.Width >= c.Text!.Length * c.FontSize - 0.5,
                $"\"{c.Text}\" has {c.Bounds.Width} px"));
        });
    }

    [Fact]
    public void TheWaitStatsCard_HasALimit_AndGivesItBackForTheNextStatement()
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load("memory_grant_wait_plan.sqlplan", 1920);
            var column = Named<Grid>(viewer, "InsightsGrid").ColumnDefinitions[4];

            var longName = Statement(Node("SELECT", 1, 1));
            longName.WaitStats.Add(new WaitStatInfo { WaitType = new string('W', 200), WaitTimeMs = 10, WaitCount = 1 });
            Invoke(viewer, "RenderStatement", longName);
            window.UpdateLayout();
            Assert.InRange(column.MinWidth, 500, 600);

            var shortName = Statement(Node("SELECT", 1, 1));
            shortName.WaitStats.Add(new WaitStatInfo { WaitType = "W", WaitTimeMs = 10, WaitCount = 1 });
            Invoke(viewer, "RenderStatement", shortName);
            window.UpdateLayout();
            Assert.InRange(column.MinWidth, 280, 350);

            // With no waits to show on an estimated plan the card is hidden, and asks for no width.
            Invoke(viewer, "RenderStatement", Statement(Node("SELECT", 1, 1)));
            window.UpdateLayout();
            Assert.Equal(0, column.MinWidth);
        });
    }

    // ---- #917's rule 8, in the Properties panel -------------------------------------------

    /// <summary>The serial Top at node 5, and the Gather Streams under it, which puts its rows out on one thread.</summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void AThreadBreakdownWithOneWorker_DoesNotSaySkewed(int nodeId, bool parallel)
    {
        HeadlessUi.Run(() =>
        {
            var (viewer, window) = Load("excellent-parallel-spill.sqlplan");
            var op = StatementRows(viewer)
                .SelectMany(r => Operators(r.Statement.RootNode!))
                .First(n => n.NodeId == nodeId);
            Assert.Equal(parallel, op.Parallel);

            Invoke(viewer, "ShowPropertiesPanel", op);
            window.UpdateLayout();

            var texts = viewer.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
            Assert.Contains(texts, t => t.StartsWith("Per-thread breakdown", StringComparison.Ordinal));
            Assert.DoesNotContain(texts, t => t.StartsWith("(skewed", StringComparison.Ordinal));
        });
    }

    // ---- helpers --------------------------------------------------------------------------

    private static IEnumerable<PlanNode> Operators(PlanNode node) =>
        node.Children.SelectMany(Operators).Prepend(node);

    private static PlanNode Node(string op, double actual, double estimate, long executions = 1) => new()
    {
        PhysicalOp = op,
        LogicalOp = op,
        HasActualStats = true,
        ActualRows = (long)actual,
        EstimateRows = estimate,
        ActualExecutions = executions
    };

    private static PlanNode Child(PlanNode parent, PlanNode child)
    {
        child.Parent = parent;
        parent.Children.Add(child);
        return child;
    }

    private static PlanStatement Statement(PlanNode root) => new() { StatementText = "SELECT 1", RootNode = root };

    private static PlanWarning Warning(string type, PlanWarningSeverity severity, bool suppressed = false) =>
        new() { WarningType = type, Message = type, Severity = severity, IsSuppressed = suppressed };

    private static (PlanViewerControl Viewer, Window Window) Load(string plan, double width = 1600)
    {
        var path = Path.Combine("Plans", plan);
        Assert.True(File.Exists(path), $"Test plan not found: {path}");
        var xml = File.ReadAllText(path).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(xml, plan), $"Plan failed to load: {viewer.LastLoadError}");
        var window = new Window { Content = viewer, Width = width, Height = 1000 };
        window.Show();
        window.UpdateLayout();
        return (viewer, window);
    }

    /// <summary>A viewer with one made-up statement on its canvas, in a window.</summary>
    private static PlanViewerControl Render(PlanStatement statement)
    {
        var (viewer, window) = Load("key_lookup_plan.sqlplan");
        Invoke(viewer, "RenderStatement", statement);
        window.UpdateLayout();
        return viewer;
    }

    private static object? Invoke(PlanViewerControl viewer, string name, params object?[] args)
    {
        var method = typeof(PlanViewerControl).GetMethod(name, Members);
        Assert.True(method is not null, $"PlanViewerControl.{name} no longer exists under that name - this test's reflection anchor moved.");
        return method!.Invoke(viewer, args);
    }

    private static T Invoke<T>(PlanViewerControl viewer, string name, params object?[] args) => (T)Invoke(viewer, name, args)!;

    private static object Field(PlanViewerControl viewer, string name) =>
        typeof(PlanViewerControl).GetField(name, Members)!.GetValue(viewer)!;

    private static T Named<T>(Control root, string name) where T : Control =>
        root.GetLogicalDescendants().OfType<T>().First(c => c.Name == name);

    private static List<StatementRow> StatementRows(PlanViewerControl viewer) =>
        ((IEnumerable)Named<DataGrid>(viewer, "StatementsGrid").ItemsSource!).Cast<StatementRow>().ToList();

    private static List<Border> NodeBoxes(PlanViewerControl viewer) =>
        Named<Canvas>(viewer, "PlanCanvas").Children.OfType<Border>().ToList();

    private static List<TextBlock> CanvasTexts(PlanViewerControl viewer) =>
        NodeBoxes(viewer).SelectMany(b => b.GetLogicalDescendants().OfType<TextBlock>()).ToList();

    private static TextBlock RowLine(PlanViewerControl viewer) =>
        Assert.Single(CanvasTexts(viewer), t => t.Text?.Contains(" of ", StringComparison.Ordinal) == true);

    private static List<Border> MarkedInMinimap(PlanViewerControl viewer) =>
        Named<Canvas>(viewer, "MinimapCanvas").Children.OfType<Border>().Where(b => b.BorderThickness.Left == 2).ToList();

    /// <summary>A tooltip's rows by label: a Grid holding a label TextBlock and a value TextBlock.</summary>
    private static Dictionary<string, string> TooltipRows(Border border)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var grid in ((StackPanel)border.Child!).Children.OfType<Grid>())
        {
            var cells = grid.Children.OfType<TextBlock>().OrderBy(Grid.GetColumn).Select(t => t.Text ?? "").ToList();
            if (cells.Count == 2)
                rows[cells[0].TrimEnd().TrimEnd(':')] = cells[1];
        }
        return rows;
    }

    /// <summary>The Properties panel's rows of one section by label, or null when the section is not there.</summary>
    private static Dictionary<string, string>? Section(PlanViewerControl viewer, string title)
    {
        foreach (var section in (IEnumerable)Field(viewer, "_propertySections"))
        {
            if ((string?)section.GetType().GetProperty("Title")!.GetValue(section) != title)
                continue;

            var rows = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in (IEnumerable)section.GetType().GetProperty("Rows")!.GetValue(section)!)
            {
                var label = (string)row.GetType().GetProperty("Label")!.GetValue(row)!;
                rows[label] = (string)row.GetType().GetProperty("Value")!.GetValue(row)!;
            }
            return rows;
        }
        return null;
    }

    private static Dictionary<string, string>? MemorySectionFor(MemoryGrantInfo grant)
    {
        var statement = Statement(Node("SELECT", 1, 1));
        statement.MemoryGrant = grant;
        var viewer = Render(statement);
        Invoke(viewer, "ShowPropertiesPanel", statement.RootNode!);
        return Section(viewer, "Memory Grant Info");
    }
}
