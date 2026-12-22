using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #823: the estimated memory grant, actual plans with no QueryTimeStats, jumps to an operator,
/// the keys that accept a suggestion, and the text Copy Query Text hands over. #862: the index
/// script under a comma culture. #869: the empty wait text of a statement that never ran, the menu labels
/// for recovered text, and the guards the first tests did not reach.
/// </summary>
public class ViewerAndEditorIssue823Tests
{
    [Fact]
    public void AnEstimatedPlanThatNeedsAGrantShowsDesiredAndRequired()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("eager_table_spool_plan.sqlplan")), 1400);
            var wanting = PlanStatements.EnumerateAll(viewer.CurrentPlan!)
                .First(s => s.MemoryGrant?.SerialDesiredMemoryKB > 0);
            Select(viewer, wanting);

            var rows = SummaryRows(viewer);
            Assert.Equal(TextFormatter.FormatMemoryGrantKB(wanting.MemoryGrant!.SerialDesiredMemoryKB) + " desired",
                rows["Memory (estimated)"]);
            Assert.Equal(TextFormatter.FormatMemoryGrantKB(wanting.MemoryGrant.SerialRequiredMemoryKB),
                rows["Serial required"]);
            Assert.False(rows.ContainsKey("Memory grant"));

            // The HTML export says the same about the same plan.
            var html = HtmlExporter.Export(ResultMapper.Map(viewer.CurrentPlan!, "test"), "");
            Assert.Contains("Memory (estimated)", html);
        });
    }

    [Fact]
    public void AnEstimatedPlanThatNeedsNoGrantStillSaysSo()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("rid_lookup_plan.sqlplan")), 1400);
            Assert.Equal("No memory grant", SummaryRows(viewer)["Memory grant"]);
        });
    }

    [Fact]
    public void AnActualPlanWithoutQueryTimeStatsIsNotCalledEstimated()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("forced_parameterization_plan.sqlplan")), 1400);
            var statement = PlanStatements.EnumerateAll(viewer.CurrentPlan!).First();
            Assert.Null(statement.QueryTimeStats);
            Assert.True(PlanStatements.HasActualStats(statement));

            Assert.Equal("Runtime Summary", Named<TextBlock>(viewer, "RuntimeSummaryTitle").Text);
            var rows = SummaryRows(viewer);
            Assert.False(rows.ContainsKey("Elapsed"));
            Assert.False(rows.ContainsKey("CPU"));
            if (statement.WaitStats.Count == 0)
                Assert.Equal("No wait stats in this plan", Named<TextBlock>(viewer, "WaitStatsEmpty").Text);

            var analysis = ResultMapper.Map(viewer.CurrentPlan!, "test");
            Assert.True(PlanStatements.HasActualStats(analysis.Statements[0]));
            var html = HtmlExporter.Export(analysis, "");
            Assert.DoesNotContain("Predicted Runtime", html);
            Assert.DoesNotContain("Elapsed</span>", html);
        });
    }

    [Theory]
    [InlineData("forced_parameterization_plan.sqlplan")]
    [InlineData("eager_table_spool_plan.sqlplan")]
    [InlineData("memory_grant_wait_plan.sqlplan")]
    public void TheParsedAndTheMappedStatementAgreeOnActualStats(string fixture)
    {
        var plan = ShowPlanParser.Parse(Xml(fixture));
        var statements = PlanStatements.EnumerateAll(plan).ToList();
        var mapped = ResultMapper.Map(plan, "test").Statements;

        for (var i = 0; i < statements.Count; i++)
            Assert.Equal(PlanStatements.HasActualStats(statements[i]), PlanStatements.HasActualStats(mapped[i]));
    }

    [Fact]
    public void AStatementThatNeverRanInAnActualPlanSaysSoInTheWaitStatsCard()
    {
        var analysis = ResultMapper.Map(ShowPlanParser.Parse(Xml("forced_parameterization_plan.sqlplan")), "test");
        var neverRan = ResultMapper.Map(ShowPlanParser.Parse(Xml("rid_lookup_plan.sqlplan")), "test").Statements[0];
        Assert.True(analysis.Summary.HasActualStats);
        Assert.False(PlanStatements.HasActualStats(neverRan));

        var ranOnly = HtmlExporter.Export(analysis, "");
        Assert.Contains("No wait stats in this plan", ranOnly);
        Assert.DoesNotContain("Estimated plan: no wait stats", ranOnly);

        analysis.Statements.Add(neverRan);
        var both = HtmlExporter.Export(analysis, "");
        Assert.Contains("No wait stats in this plan", both);
        Assert.Contains("This statement did not run", both);
        Assert.DoesNotContain("Estimated plan: no wait stats", both);
    }

    /// <summary>A statement with no query plan has no runtime figures either, and may well have run.</summary>
    [Fact]
    public void AStatementWithNoQueryPlanIsNotSaidToHaveNotRun()
    {
        var analysis = ResultMapper.Map(ShowPlanParser.Parse(ActualPlanWith(Assign)), "test");
        Assert.Contains(analysis.Statements, s => !PlanStatements.HasActualStats(s));

        var html = HtmlExporter.Export(analysis, "");

        Assert.DoesNotContain("This statement did not run", html);
        Assert.DoesNotContain("Estimated plan: no wait stats", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheViewerSaysWhenAStatementInAnActualPlanDidNotRun(bool noQueryPlan)
    {
        var added = noQueryPlan
            ? Assign
            : XDocument.Parse(Xml("rid_lookup_plan.sqlplan")).Descendants()
                .First(e => e.Name.LocalName == "StmtSimple");

        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(ActualPlanWith(added)), 1400);
            var statement = PlanStatements.EnumerateAll(viewer.CurrentPlan!).Last();
            Assert.False(PlanStatements.HasActualStats(statement));

            Select(viewer, statement);

            // One with no query plan may well have run, so its card is hidden and says nothing.
            Assert.Equal(!noQueryPlan, Named<Border>(viewer, "WaitStatsCard").IsVisible);
            if (!noQueryPlan)
                Assert.Equal("This statement did not run", Named<TextBlock>(viewer, "WaitStatsEmpty").Text);
        });
    }

    private static XElement Assign => new(
        XName.Get("StmtSimple", "http://schemas.microsoft.com/sqlserver/2004/07/showplan"),
        new XAttribute("StatementText", "SET @x = 1"),
        new XAttribute("StatementId", "99"),
        new XAttribute("StatementType", "ASSIGN"));

    /// <summary>An actual plan with one more statement, which has no runtime figures, at its end.</summary>
    private static string ActualPlanWith(XElement statement)
    {
        var document = XDocument.Parse(Xml("forced_parameterization_plan.sqlplan"));
        document.Descendants().Last(e => e.Name.LocalName == "Statements").Add(new XElement(statement));
        return document.Declaration + document.ToString(SaveOptions.DisableFormatting);
    }

    [Fact]
    public void TheViewerWordsAnEmptyWaitStatsCardAsTheExportDoes()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("convert_implicit_plan.sqlplan")), 1400);

            Assert.True(Named<Border>(viewer, "WaitStatsCard").IsVisible);
            Assert.Equal("No waits recorded", Named<TextBlock>(viewer, "WaitStatsEmpty").Text);
            Assert.Contains("No waits recorded",
                HtmlExporter.Export(ResultMapper.Map(viewer.CurrentPlan!, "test"), ""));
        });
    }

    [Fact]
    public void TheViewerHidesTheWaitStatsCardOfAnEstimatedPlan()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("rid_lookup_plan.sqlplan")), 1400);

            Assert.False(Named<Border>(viewer, "WaitStatsCard").IsVisible);
        });
    }

    [Fact]
    public void AJumpCentresOnTheViewThatIsLeftOnceThePropertiesPanelOpens()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("serially-parallel.sqlplan")), 1400);
            var scroll = Named<ScrollViewer>(viewer, "PlanScrollViewer");
            var (statement, node) = MiddleNode(viewer);
            Select(viewer, statement);
            var widthBefore = scroll.Viewport.Width;

            viewer.NavigateToNode(node.NodeId);
            Dispatcher.UIThread.RunJobs();

            Assert.True(scroll.Viewport.Width < widthBefore, "the panel should have narrowed the view");
            AssertCentred(viewer, scroll, node);
        });
    }

    [Fact]
    public void TheNewestJumpWinsAndAClearedViewerDoesNotMove()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("serially-parallel.sqlplan")), 1400);
            var scroll = Named<ScrollViewer>(viewer, "PlanScrollViewer");
            var zoomText = Named<TextBlock>(viewer, "ZoomLevelText");
            var (statement, node) = MiddleNode(viewer);
            var root = statement.RootNode!.NodeId;
            Select(viewer, statement);

            viewer.NavigateToNode(root);
            viewer.NavigateToNode(node.NodeId);
            Dispatcher.UIThread.RunJobs();
            AssertCentred(viewer, scroll, node);

            // From far out, a jump by operator id zooms in. The jumps below depend on that.
            Invoke(viewer, "SetZoom", 0.4);
            viewer.NavigateToNode(root);
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual("40%", zoomText.Text);

            // A plain centre asked for after it wins, so the zoom stays and the view moves to its operator.
            // The rightmost operator, because at 40% one in the middle has no room to move.
            var far = Nodes(statement.RootNode!).OrderByDescending(n => n.X).First();
            Invoke(viewer, "SetZoom", 0.4);
            scroll.Offset = default;
            viewer.NavigateToNode(root);
            Invoke(viewer, "TryNavigateToNode", far.NodeId);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("40%", zoomText.Text);
            var wanted = (far.X + PlanLayoutEngine.NodeWidth / 2) * 0.4 - scroll.Viewport.Width / 2;
            var expected = System.Math.Clamp(wanted, 0, System.Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width));
            Assert.True(expected > 10, $"the fixture must leave room to move: {wanted} of {scroll.Extent.Width}");
            Assert.InRange(scroll.Offset.X, expected - 3, expected + 3);

            // A pending jump does nothing once the plan it points into is gone.
            viewer.NavigateToNode(root);
            viewer.Clear();
            var offset = scroll.Offset;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("40%", zoomText.Text);
            Assert.Equal(offset, scroll.Offset);
        });
    }

    [Theory]
    [InlineData(" ")]
    [InlineData(",")]
    [InlineData("(")]
    [InlineData(")")]
    [InlineData("=")]
    [InlineData(".")]
    public void ACharacterThatIsNotPartOfAWordIsTypedAsItIs(string typed)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = TypeInEditor("ord");
            Assert.True(session.IsCompletionOpen, "the keyword list should be open on 'ord'");

            window.KeyTextInput(typed);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("ord" + typed, session.QueryEditor.Text);
            Assert.False(session.IsCompletionOpen);
        });
    }

    // ROW_NUMBER and DATETIME2 still match what is typed, so the list has something to show.
    [Theory]
    [InlineData("row", "_")]
    [InlineData("datetime", "2")]
    public void AnUnderscoreOrADigitKeepsTheListOpen(string word, string typed)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = TypeInEditor(word);

            window.KeyTextInput(typed);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(word + typed, session.QueryEditor.Text);
            Assert.True(session.IsCompletionOpen);
        });
    }

    [Theory]
    [InlineData(Key.Tab, PhysicalKey.Tab)]
    [InlineData(Key.Enter, PhysicalKey.Enter)]
    public void TabAndEnterAcceptTheSuggestion(Key key, PhysicalKey physical)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = TypeInEditor("ord");

            window.KeyPress(key, RawInputModifiers.None, physical, null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("ORDER", session.QueryEditor.Text);
        });
    }

    [Fact]
    public void TabAfterAWordThatMatchesNothingIsTypedAsATab()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = TypeInEditor("ord");
            Assert.True(session.IsCompletionOpen, "the keyword list should be open on 'ord'");
            window.KeyTextInput("x");
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("ordx\t", session.QueryEditor.Text);
            Assert.False(session.IsCompletionOpen);
        });
    }

    [Fact]
    public void ATruncatedStatementIsNotReplacedByAQueryThatDoesNotHoldIt()
    {
        HeadlessUi.Run(() =>
        {
            var xml = Truncated(Xml("isnull_plan.sqlplan"));
            var viewer = Show(Load(xml, "EXEC dbo.SomeProcedure;"), 1400);

            Assert.DoesNotContain("EXEC dbo.SomeProcedure", OpenInEditor(viewer));
        });
    }

    [Fact]
    public void ANameTheCapturedBatchDeclaresKeepsItsName()
    {
        HeadlessUi.Run(() =>
        {
            var xml = Truncated(Xml("forced_parameterization_plan.sqlplan"));
            var parameter = PlanStatements.EnumerateAll(ShowPlanParser.Parse(xml)).First().Parameters[0].Name;
            var shortCopy = PlanStatements.EnumerateAll(ShowPlanParser.Parse(xml)).First().StatementText;
            var captured = "DECLARE " + parameter + " int = 1; " + shortCopy;
            var viewer = Show(Load(xml, captured), 1400);

            Assert.StartsWith("DECLARE " + parameter + " int = 1;", OpenInEditor(viewer));
        });
    }

    [Fact]
    public void ACapturedBatchThatDeclaresSomeNamesIsLabelledWithValuesForTheRest()
    {
        HeadlessUi.Run(() =>
        {
            var xml = Truncated(Xml("forced_parameterization_plan.sqlplan"));
            var statement = PlanStatements.EnumerateAll(ShowPlanParser.Parse(xml)).Single();
            var captured = "DECLARE @0 int = 1; " + statement.StatementText;
            var viewer = Show(Load(xml, captured), 1400);

            var opened = OpenInEditor(viewer);
            Assert.StartsWith("DECLARE @0 int = 1;", opened);
            Assert.Contains("[AuthUserId]=@0", opened);
            Assert.DoesNotContain("@1", opened);
            Assert.Equal("Copy Query Text (with values)", MenuItemNamed(viewer, "CopyStatementTextItem").Header);
            Assert.True(MenuItemNamed(viewer, "CopyParameterizedStatementTextItem").IsVisible);
        });
    }

    [Fact]
    public void WithNoCapturedTextThePlansValuesAreSubstitutedAndLabelled()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = Show(Load(Xml("forced_parameterization_plan.sqlplan")), 1400);

            var opened = OpenInEditor(viewer);
            Assert.Contains("[AuthUserId]='123456'", opened);
            Assert.DoesNotContain("@1", opened);
            Assert.Equal("Copy Query Text (with values)", MenuItemNamed(viewer, "CopyStatementTextItem").Header);
            Assert.Equal("Open in Query Editor (with values)", MenuItemNamed(viewer, "OpenStatementInEditorItem").Header);
            Assert.True(MenuItemNamed(viewer, "CopyParameterizedStatementTextItem").IsVisible);
        });
    }

    [Fact]
    public void ACapturedBatchThatDeclaresEveryNameIsNotLabelledWithValues()
    {
        HeadlessUi.Run(() =>
        {
            var xml = Truncated(Xml("forced_parameterization_plan.sqlplan"));
            var statement = PlanStatements.EnumerateAll(ShowPlanParser.Parse(xml)).Single();
            var captured = "DECLARE " + string.Join(", ", statement.Parameters.Select(p => p.Name + " int = 1"))
                + "; " + statement.StatementText;
            var viewer = Show(Load(xml, captured), 1400);

            Assert.Equal(captured, OpenInEditor(viewer));
            Assert.Equal("Copy Query Text", MenuItemNamed(viewer, "CopyStatementTextItem").Header);
            Assert.Equal("Open in Query Editor", MenuItemNamed(viewer, "OpenStatementInEditorItem").Header);
            Assert.False(MenuItemNamed(viewer, "CopyParameterizedStatementTextItem").IsVisible);
        });
    }

    [Fact]
    public void ACapturedQueryWrittenWithLiteralsIsLabelledWithValues()
    {
        HeadlessUi.Run(() =>
        {
            var xml = Truncated(Xml("forced_parameterization_plan.sqlplan"));
            var statement = PlanStatements.EnumerateAll(ShowPlanParser.Parse(xml)).Single();
            // Forced parameterization rewrote the plan's text, so the captured query does not hold it.
            var captured = "SELECT 1 /* " + new string('y', statement.StatementText.Length) + " */;";
            Assert.False(ResultMapper.ContainsPlanText(captured, statement));
            var viewer = Show(Load(xml, captured), 1400);

            Assert.Equal(captured, OpenInEditor(viewer));
            Assert.Equal("Copy Query Text (with values)", MenuItemNamed(viewer, "CopyStatementTextItem").Header);
            Assert.True(MenuItemNamed(viewer, "CopyParameterizedStatementTextItem").IsVisible);
        });
    }

    [Fact]
    public void TheIndexScriptWritesItsOwnMinusSign()
    {
        /* A culture of its own, so the test needs no ICU data. The bucket count and cells per object are never
           negative on a server: a negative one is the only way to see which culture wrote the number. */
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        IndexInfo Index(string name, string type) => new()
        {
            IndexName = name,
            IndexType = type,
            IsUnique = false,
            IsPrimaryKey = false,
            KeyColumns = "[a]",
            IncludeColumns = "",
            FilterDefinition = null,
            RowCount = 1,
            SizeMB = 1,
            BucketCount = -8,
            SpatialTessellation = "GEOGRAPHY_AUTO_GRID",
            CellsPerObject = -16
        };
        var table = new TableName(null, "dbo", "T");
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            var indexes = DdlScripter.FormatIndexes(
                table, new[] { Index("IX_H", "NONCLUSTERED HASH"), Index("IX_S", "SPATIAL") });

            Assert.Contains("BUCKET_COUNT = -8", indexes);
            Assert.Contains("CELLS_PER_OBJECT = -16", indexes);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void TheIndexScriptDoesNotFollowTheMachinesCulture()
    {
        var index = new IndexInfo
        {
            IndexName = "IX_T",
            IndexType = "NONCLUSTERED",
            IsUnique = false,
            IsPrimaryKey = false,
            KeyColumns = "[a]",
            IncludeColumns = "",
            FilterDefinition = null,
            RowCount = 12345,
            SizeMB = 1.5,
            UserSeeks = 1000
        };
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var sql = DdlScripter.FormatIndexes(new TableName(null, "dbo", "T"), new[] { index });

            Assert.Contains("12,345 rows", sql);
            Assert.Contains("1.5 MB", sql);
            Assert.Contains("Seeks: 1,000", sql);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static string Xml(string fixture) =>
        File.ReadAllText(Path.Combine("Plans", fixture)).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

    private static string Truncated(string xml)
    {
        var start = xml.IndexOf("StatementText=\"", System.StringComparison.Ordinal) + "StatementText=\"".Length;
        var end = xml.IndexOf('"', start);
        return xml[..end] + " " + new string('x', PlanStatement.TruncationLengthThreshold) + xml[end..];
    }

    private static PlanViewerControl Load(string xml, string? queryText = null)
    {
        var viewer = new PlanViewerControl();
        Assert.True(viewer.LoadPlan(xml, "test.sqlplan", queryText), viewer.LastLoadError);
        return viewer;
    }

    private static PlanViewerControl Show(PlanViewerControl viewer, double width)
    {
        var window = new Window { Content = viewer, Width = width, Height = 600 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return viewer;
    }

    private static T Named<T>(PlanViewerControl viewer, string name) where T : Control =>
        viewer.GetLogicalDescendants().OfType<T>().First(c => c.Name == name);

    private static void Select(PlanViewerControl viewer, PlanStatement statement)
    {
        var grid = Named<DataGrid>(viewer, "StatementsGrid");
        grid.SelectedItem = ((IEnumerable<StatementRow>)grid.ItemsSource!)
            .First(r => ReferenceEquals(r.Statement, statement));
        Dispatcher.UIThread.RunJobs();
    }

    private static Dictionary<string, string> SummaryRows(PlanViewerControl viewer)
    {
        var grid = (Grid)Named<StackPanel>(viewer, "RuntimeSummaryContent").Children.Single();
        var texts = grid.Children.OfType<TextBlock>().ToList();
        return texts.Where(t => Grid.GetColumn(t) == 0).ToDictionary(
            t => t.Text!,
            t => texts.First(v => Grid.GetColumn(v) == 1 && Grid.GetRow(v) == Grid.GetRow(t)).Text!);
    }

    /// <summary>The operator nearest the middle of the widest statement, so centring it is not clamped at the left edge.</summary>
    private static (PlanStatement, PlanNode) MiddleNode(PlanViewerControl viewer)
    {
        var (statement, nodes) = PlanStatements.EnumerateAll(viewer.CurrentPlan!)
            .Where(s => s.RootNode != null)
            .Select(s => (Statement: s, Nodes: Nodes(s.RootNode!).ToList()))
            .OrderByDescending(s => s.Nodes.Max(n => n.X))
            .First();
        var middle = nodes.Max(n => n.X) / 2;
        return (statement, nodes.OrderBy(n => System.Math.Abs(n.X - middle)).First());
    }

    private static IEnumerable<PlanNode> Nodes(PlanNode node) =>
        new[] { node }.Concat(node.Children.SelectMany(Nodes));

    private static void AssertCentred(PlanViewerControl viewer, ScrollViewer scroll, PlanNode node)
    {
        // The transform, not the percent text: rounding there misses by several pixels for a node far to the right.
        var zoom = ((ScaleTransform)Named<LayoutTransformControl>(viewer, "PlanLayoutTransform").LayoutTransform!).ScaleX;
        var centre = (node.X + PlanLayoutEngine.NodeWidth / 2) * zoom - scroll.Viewport.Width / 2;
        var max = scroll.Extent.Width - scroll.Viewport.Width;
        Assert.True(centre > 0 && centre < max, $"the fixture must leave room to centre: {centre} of {max}");
        Assert.InRange(scroll.Offset.X, centre - 3, centre + 3);
    }

    /// <summary>Real key input: the text goes to the window, and from there to the focused editor.</summary>
    private static (MainWindow, QuerySessionControl) TypeInEditor(string text)
    {
        var window = new MainWindow();
        window.Show();
        window.NewQuery_Click(window, new RoutedEventArgs());
        Dispatcher.UIThread.RunJobs();
        var session = window.FindControl<TabControl>("MainTabControl")!.Items
            .OfType<TabItem>()
            .Select(tab => tab.Content)
            .OfType<QuerySessionControl>()
            .Last();
        session.QueryEditor.Text = "";
        session.QueryEditor.TextArea.Focus();
        Dispatcher.UIThread.RunJobs();
        foreach (var ch in text)
        {
            window.KeyTextInput(ch.ToString());
            Dispatcher.UIThread.RunJobs();
        }

        Assert.Equal(text, session.QueryEditor.Text);
        return (window, session);
    }

    private static void Invoke(PlanViewerControl viewer, string method, object argument) =>
        typeof(PlanViewerControl).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(viewer, new[] { argument });

    private static MenuItem MenuItemNamed(PlanViewerControl viewer, string name) =>
        Named<DataGrid>(viewer, "StatementsGrid").ContextMenu!.Items.OfType<MenuItem>().First(i => i.Name == name);

    private static string OpenInEditor(PlanViewerControl viewer)
    {
        string? opened = null;
        viewer.OpenInEditorRequested += (_, text) => opened = text;
        var grid = Named<DataGrid>(viewer, "StatementsGrid");
        grid.RaiseEvent(new ContextRequestedEventArgs());
        MenuItemNamed(viewer, "OpenStatementInEditorItem")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        return opened!;
    }
}
