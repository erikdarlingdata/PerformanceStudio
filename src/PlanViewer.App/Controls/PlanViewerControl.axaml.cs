using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using AvaloniaEdit.TextMate;
using PlanViewer.App.Dialogs;
using PlanViewer.Core.Interfaces;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.App.Mcp;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace PlanViewer.App.Controls;

public class StatementRow
{
    public int Index { get; set; }
    public string QueryText { get; set; } = "";
    public string FullQueryText { get; set; } = "";
    /// <summary>False when the plan records no times for the statement: its CPU and Elapsed cells are empty.</summary>
    public bool HasTimes { get; set; }
    public long CpuMs { get; set; }
    public long ElapsedMs { get; set; }
    public long UdfMs { get; set; }
    public double EstCost { get; set; }
    public int Critical { get; set; }
    public int Warnings { get; set; }
    public PlanStatement Statement { get; set; } = null!;

    // Display helpers. The duration ladder this grid used to carry privately is now
    // MetricFormatter's, so the panels and tooltips scale the same numbers the same way.
    public string CpuDisplay => HasTimes ? MetricFormatter.FormatDuration(CpuMs) : "";
    public string ElapsedDisplay => HasTimes ? MetricFormatter.FormatDuration(ElapsedMs) : "";
    public string UdfDisplay => UdfMs > 0 ? MetricFormatter.FormatDuration(UdfMs) : "";
    public string CostDisplay => EstCost > 0 ? MetricFormatter.FormatCost(EstCost) : "";
    // A count of none is an empty cell, so the statements that have findings stand out. It still sorts as 0.
    public string CriticalDisplay => Critical > 0 ? Critical.ToString() : "";
    public string WarningsDisplay => Warnings > 0 ? Warnings.ToString() : "";
}

public partial class PlanViewerControl : UserControl
{
    private readonly string _mcpSessionId = Guid.NewGuid().ToString();
    private ParsedPlan? _currentPlan;
    private PlanStatement? _currentStatement;
    private string? _queryText;
    private ServerMetadata? _serverMetadata;
    private double _zoomLevel = 1.0;
    private const double ZoomStep = 0.15;
    private const double MinZoom = 0.1;
    private const double MaxZoom = 3.0;
    private string _label = "";

    /// <summary>
    /// Full path on disk when the plan was loaded from a file.
    /// </summary>
    public string? SourceFilePath { get; set; }

    /// <summary>The id a pasted plan is kept under across a restart (#925), or null when it is not kept.</summary>
    internal Guid? PastedPlanId { get; set; }

    /// <summary>The write of the kept copy, for a plan pasted in this run. Null for one a restore opened.</summary>
    internal System.Threading.Tasks.Task<bool>? PastedPlanWrite { get; set; }

    /// <summary>Whether the kept copy is on disk. The session list names the plan only then.</summary>
    internal bool IsPastedPlanOnDisk =>
        PastedPlanWrite is not { } write || (write.IsCompletedSuccessfully && write.Result);

    // Node selection
    private Border? _selectedNodeBorder;
    private IBrush? _selectedNodeOriginalBorder;
    private Thickness _selectedNodeOriginalThickness;

    // Border -> PlanNode mapping (replaces WPF Tag pattern)
    private readonly Dictionary<Border, PlanNode> _nodeBorderMap = new();

    /// <summary>The box drawn for each operator of the statement on screen. For tests.</summary>
    internal IReadOnlyDictionary<Border, PlanNode> NodeBorders => _nodeBorderMap;

    // Brushes
    private static readonly SolidColorBrush SelectionBrush = new(Color.FromRgb(0x4F, 0xA3, 0xFF));
    private static readonly SolidColorBrush TooltipBgBrush = new(Color.FromRgb(0x1A, 0x1D, 0x23));
    private static readonly SolidColorBrush TooltipBorderBrush = new(Color.FromRgb(0x3A, 0x3D, 0x45));
    private static readonly SolidColorBrush TooltipFgBrush = new(Color.FromRgb(0xE4, 0xE6, 0xEB));
    private static readonly SolidColorBrush EdgeBrush = new(Color.FromRgb(0x6B, 0x72, 0x80));
    private static readonly SolidColorBrush SectionHeaderBrush =
        Services.AdviceContentBuilder.FromTheme("SectionHeaderBrush", "#4FA3FF");
    private static readonly SolidColorBrush PropSeparatorBrush =
        Services.AdviceContentBuilder.FromTheme("DividerBrush", "#2A2D35");
    private static readonly SolidColorBrush OrangeRedBrush = new(Colors.OrangeRed);
    private static readonly SolidColorBrush OrangeBrush = new(Colors.Orange);
    private static readonly SolidColorBrush MinimapExpensiveNodeBgBrush = new(Color.FromArgb(0x60, 0xE5, 0x73, 0x73));

    // Link accuracy coloring brushes (Dark theme)
    private static readonly SolidColorBrush LinkFluoBlueBrush = new(Color.FromRgb(0x00, 0xE5, 0xFF));
    private static readonly SolidColorBrush LinkLightBlueBrush = new(Color.FromRgb(0x64, 0xB5, 0xF6));
    private static readonly SolidColorBrush LinkBlueBrush = new(Color.FromRgb(0x42, 0x8B, 0xCA));
    private static readonly SolidColorBrush LinkLightOrangeBrush = new(Color.FromRgb(0xFF, 0xB7, 0x4D));
    private static readonly SolidColorBrush LinkFluoOrangeBrush = new(Color.FromRgb(0xFF, 0x8C, 0x00));
    private static readonly SolidColorBrush LinkFluoRedBrush = new(Color.FromRgb(0xFF, 0x17, 0x44));


    // Track all property section grids for synchronized column resize
    private readonly List<ColumnDefinition> _sectionLabelColumns = new();
    private double _propertyLabelWidth = 140;
    private bool _isSyncingColumnWidth;
    private Grid? _currentSectionGrid;
    private int _currentSectionRowIndex;

    // Non-control named elements that Avalonia codegen doesn't auto-generate fields for
    private readonly ColumnDefinition _statementsColumn;
    private readonly ColumnDefinition _statementsSplitterColumn;
    private readonly ColumnDefinition _canvasColumn;

    // The width the Statements panel asks for: 640 px as it opens, then the width its splitter left it at, from a drag or
    // from the arrow keys. The width it is given can be narrower (FitSidePanels).
    private double _statementsWidth = PlanPanelLayout.DefaultStatementsWidth;
    // Whether that width was set with the splitter. One that was not narrows further beside the Properties panel.
    private bool _statementsWidthChosen;
    // The width the last fit gave the Statements column. A column that is not that wide was moved by its splitter.
    private double _statementsFittedWidth = PlanPanelLayout.DefaultStatementsWidth;
    private bool _fittingSidePanels;
    // Whether the Statements panel was opened after the Properties panel, and the panel a fit closed because the viewer
    // could not hold both. That panel comes back when there is room for it again; a panel the person closed does not.
    private bool _statementsOpenedLast;
    private SidePanel _closedByFit = SidePanel.None;

    private enum SidePanel
    {
        None,
        Statements,
        Properties,
    }
    private readonly ColumnDefinition _splitterColumn;
    private readonly ColumnDefinition _propertiesColumn;
    private readonly ScaleTransform _zoomTransform;

    // Statement grid data
    /// <summary>
    /// The text to hand the user instead of the plan's copy of its statement, when that copy has been truncated
    /// (#502). Null when the plan's copy is the one to use.
    ///
    /// <para>This is not the query editor's buffer. It is the text handed to <c>LoadPlan</c> at the moment the
    /// plan was captured, which is null for a plan opened from a file and is the stored query for one opened
    /// from Query Store. When it is taken is the reports' rule, <see cref="ResultMapper.RecoveredStatementText"/>,
    /// over every statement of the plan. Rule 39 says on the plan that the text was cut short either way.</para>
    ///
    /// <para>Worked out once per load: the statement menu asks for it each time it opens.</para>
    /// </summary>
    private string? _recoveredStatementText;

    /* Set when that text does not contain the plan's copy. Forced parameterization rewrote the plan's literals
       to @0, @1, so the captured text holds the values with nothing to substitute. */
    private bool _recoveredTextHasLiterals;

    // Pan state
    private bool _isPanning;
    private IPointer? _panPointer;
    private Point _panStart;
    private double _panStartOffsetX;
    private double _panStartOffsetY;

    /// <summary>Whether a press on the empty part of the plan is dragging it about.</summary>
    internal bool IsPanning => _isPanning;

    /* Minimap state. The default is a corner overlay, not a window: at the old 400x400 it
       covered roughly a quarter of the canvas on a laptop and read as something you had to
       dismiss to carry on working, which defeats a navigation aid. Resize still reaches 500
       for anyone who wants the old size, and the chosen size is static so it survives being
       reopened on another plan. */
    private static double _minimapWidth = 220;
    private static double _minimapHeight = 220;
    private const double MinimapMinSize = 160;
    private const double MinimapMaxSize = 500;
    private bool _minimapDragging;
    private Border? _minimapViewportBox;
    private bool _minimapResizing;
    private Point _minimapResizeStart;
    private double _minimapResizeStartW;
    private double _minimapResizeStartH;
    private readonly Dictionary<Border, PlanNode> _minimapNodeMap = new();
    private Border? _minimapSelectedNode;
    private PlanNode? _selectedNode;

    /// <summary>
    /// Pans the plan toolbar when it is wider than the window — the same contract as the
    /// session toolbar's row: wheel up scrolls left, a horizontal wheel wins when the device
    /// sends both, and a fully visible toolbar leaves the wheel to whatever is under it.
    /// </summary>
    private void OnPlanToolbarWheel(object? sender, PointerWheelEventArgs e)
    {
        var max = Math.Max(0, PlanToolbarScroll.Extent.Width - PlanToolbarScroll.Viewport.Width);
        if (max <= 0)
            return;

        var delta = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
        if (delta == 0)
            return;

        PlanToolbarScroll.Offset = new Avalonia.Vector(
            Math.Clamp(PlanToolbarScroll.Offset.X - (delta * 48), 0, max),
            PlanToolbarScroll.Offset.Y);
        e.Handled = true;
    }

    /// <summary>
    /// The toolbar's overflow: which trailing commands have moved into the chevron menu because
    /// the row is wider than the window, and the menu they moved into.
    /// </summary>
    public ToolbarOverflow Overflow { get; }

    private bool _insightsFitPending;
    private bool _insightsSetByUser;
    private bool _applyingInsightsFit;

    /// <summary>
    /// Opens or collapses the insights panel by the viewer's height (<see cref="PlanInsightsLayout.StartsExpanded"/>)
    /// as a plan shows it: in a small window the plan graph keeps most of the height and the panel starts
    /// collapsed. A panel the person has opened or closed themselves stays as they left it. Before the
    /// first layout pass the fit waits for the first real height.
    /// </summary>
    private void FitInsightsToHeight()
    {
        if (_insightsSetByUser)
            return;
        if (Bounds.Height > 0)
            ApplyInsightsFit(Bounds.Height);
        else
            _insightsFitPending = true;
    }

    private void ApplyInsightsFit(double height)
    {
        _insightsFitPending = false;
        _applyingInsightsFit = true;
        InsightsExpander.IsExpanded = PlanInsightsLayout.StartsExpanded(height);
        _applyingInsightsFit = false;
    }

    /// <summary>
    /// Bounds the insights grid's width: the strip's width, so in a wide window the star columns share it
    /// and the Wait Stats rows ellipsize as their column allows; or, when the strip is narrower than that,
    /// the two content-sized columns (Server Context and Runtime Summary, each capped at 360 px) plus the
    /// star columns' minimums, so the grid keeps its minimums and the strip scrolls to the rest. A hidden
    /// card's column has no width and no minimum (ArrangeInsightCards), so only the shown cards count.
    /// </summary>
    private void BoundInsightsGridToStrip()
    {
        var stripWidth = InsightsStrip.Viewport.Width > 0 ? InsightsStrip.Viewport.Width : InsightsStrip.Bounds.Width;
        if (stripWidth <= 0)
            return;

        var columns = InsightsGrid.ColumnDefinitions;
        var contentColumns = columns[0].ActualWidth + columns[1].ActualWidth;
        var starMinimums = columns.Skip(2).Sum(c => c.MinWidth);
        var width = Math.Max(stripWidth, contentColumns + starMinimums);
        /* Compared exactly: a grid wider than its strip by any amount, half a pixel at 200% scaling included,
           shows a horizontal scroll bar. The bound is a function of sizes the pass has already settled, so
           setting it once is the last pass. */
        if (double.IsNaN(InsightsGrid.Width) || InsightsGrid.Width != width)
            InsightsGrid.Width = width;
    }

    /// <summary>What a screen reader calls the plan.</summary>
    internal const string ScreenReaderName = "Query plan";

    public PlanViewerControl()
    {
        InitializeComponent();

        /* A plan shown before the first layout pass fits its insights panel on the first real height. A
           toggle of the expander that is not this fit is the person's choice, and the fit then leaves the
           panel alone. */
        SizeChanged += (_, e) =>
        {
            if (_insightsFitPending && e.NewSize.Height > 0)
                ApplyInsightsFit(e.NewSize.Height);
        };
        // The minimap is drawn to its canvas's size: when it first gets one, and as a drag resizes it.
        MinimapCanvas.SizeChanged += (_, _) => RenderMinimap();
        InsightsExpander.PropertyChanged += (_, e) =>
        {
            if (e.Property == Expander.IsExpandedProperty && !_applyingInsightsFit)
                _insightsSetByUser = true;
        };

        /* The insights strip scrolls sideways, so it measures its grid with no width limit, and a star
           column measured that way sizes to its content: the Wait Stats card would take its longest row
           and its rows would never ellipsize. The grid's width is set instead (BoundInsightsGridToStrip),
           after each layout pass, since the content-sized columns change with the statement and the
           server metadata, and only when the bound has moved, so the pass that applies it is the last. */
        InsightsGrid.LayoutUpdated += (_, _) => BoundInsightsGridToStrip();

        /* Icon adoption for the XAML-declared toolbar buttons. Set here rather than in the
           XAML because a bare PathIcon does not inherit the button's foreground (its stock
           theme sets one); AppIcons.MakeContent installs the corrected theme. */
        PlanConnectButton.Content = AppIcons.MakeContent(AppIcons.Connect, "Connect");
        SavePlanButton.Content = AppIcons.MakeContent(AppIcons.Save, "Save .sqlplan");
        StatementsButton.Content = AppIcons.MakeContent(AppIcons.Statements, "Statements");
        PlanToolbarOverflowButton.Content = AppIcons.MakeIcon(AppIcons.More);

        /* The minimap toggle used to be the literal word "minimap" at 9px, which read as a label
           rather than a control. AppIcons.Minimap was drawn for this button and left unwired. */
        MinimapToggleButton.Content = AppIcons.MakeIcon(AppIcons.Minimap);

        /* Same contract as the session toolbar's overflow, in the order these leave the row:
           Statements first, then Save. Zoom, Fit and the zoom readout stay — they are what this
           toolbar is for, and Fit in particular is the recovery from a zoom that went wrong.

           Statements is the interesting one: its visibility already belongs to the plan (a plan
           with no statement list has no button), so the overflow observes that intent rather than
           overwriting it — see ToolbarOverflow. Its divider is registered with it for the same
           reason the session toolbar's group dividers are, and moves with it either way. */
        var collapsible = new List<ToolbarOverflow.Item>
        {
            new(StatementsButton, AppIcons.Statements, "Statements", StatementsButtonSeparator),
            new(SavePlanButton, AppIcons.Save, "Save .sqlplan", SavePlanSeparator)
        };

        Overflow = ToolbarOverflow.Attach(
            PlanToolbarScroll, PlanToolbarOverflowButton, new MenuFlyout(), collapsible);

        // Same wheel contract as the session toolbar's scrolling row (see OnPlanToolbarWheel).
        PlanToolbarScroll.AddHandler(PointerWheelChangedEvent, OnPlanToolbarWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        /* A click anywhere on the plan leaves the focus in it, so the keys reach what holds it
           (#952). Tab does not stop on the plan itself. */
        Focusable = true;
        AutomationProperties.SetName(this, ScreenReaderName);
        KeyboardNavigation.SetIsTabStop(this, false);

        // Use Tunnel routing so Ctrl+wheel zoom fires before ScrollViewer consumes the event
        PlanScrollViewer.AddHandler(PointerWheelChangedEvent, PlanScrollViewer_PointerWheelChanged, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Use Tunnel routing so pan handlers fire before ScrollViewer consumes the events
        PlanScrollViewer.AddHandler(PointerPressedEvent, PlanScrollViewer_PointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        PlanScrollViewer.AddHandler(PointerMovedEvent, PlanScrollViewer_PointerMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        PlanScrollViewer.AddHandler(PointerReleasedEvent, PlanScrollViewer_PointerReleased, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Capture can go away without a release (alt-tab mid-drag, a touch cancel), as for the minimap below.
        PlanScrollViewer.PointerCaptureLost += (_, e) =>
        {
            if (_isPanning && e.Pointer == _panPointer) EndPan();
        };
        PlanScrollViewer.ScrollChanged += (_, _) => UpdateMinimapViewportBox();

        // Resolve ColumnDefinitions from the named 5-column layout Grid.
        // (x:Name works on Grid but not on ColumnDefinition, so we index into the definitions.)
        //   [0]=Statements(0), [1]=StmtSplitter(0), [2]=Canvas(*), [3]=PropsSplitter(0), [4]=Props(0)
        _statementsColumn = PlanGrid.ColumnDefinitions[0];
        _statementsSplitterColumn = PlanGrid.ColumnDefinitions[1];
        _canvasColumn = PlanGrid.ColumnDefinitions[2];
        _splitterColumn = PlanGrid.ColumnDefinitions[3];
        _propertiesColumn = PlanGrid.ColumnDefinitions[4];

        /* The two side panels share the viewer's width with the canvas, so their widths are fitted again whenever that
           width changes, wider or narrower. The width is the control's own, which its columns cannot hold up. A splitter
           writes the width it leaves its column at, from a drag or from the arrow keys, and the fit reads the Statements
           column's width from there (FitSidePanels): the end of a drag carries where the pointer is inside the splitter,
           not how far it moved, so it says nothing about a width. A fit follows the end of a drag and a key on either
           splitter, so the other panel takes at once what the moved one gave up. */
        SizeChanged += (_, e) => { if (e.WidthChanged) FitSidePanels(); };
        StatementsSplitter.DragCompleted += (_, _) => FitSidePanels();
        PropertiesSplitter.DragCompleted += (_, _) => FitSidePanels();
        StatementsSplitter.KeyUp += (_, _) => FitSidePanels();
        PropertiesSplitter.KeyUp += (_, _) => FitSidePanels();

        // ScaleTransform is the LayoutTransform of the wrapper around PlanCanvas
        var layoutTransform = this.FindControl<Avalonia.Controls.LayoutTransformControl>("PlanLayoutTransform")!;
        _zoomTransform = (ScaleTransform)layoutTransform.LayoutTransform!;

        Helpers.DataGridBehaviors.Attach(StatementsGrid);
        // Same text the Copy Query Text menu entry produces (#467) — Ctrl+C is that entry's
        // unlabelled twin, and handing the two of them different statements is its own bug report.
        Helpers.DataGridBehaviors.AttachCopyGuard(StatementsGrid,
            item => item is StatementRow row ? RunnableStatement(row.Statement).Text : null);

        /* Wire minimap resize grip (defined in AXAML, not in canvas).

           PointerCaptureLost matters as much as PointerReleased. Capture can go away without a
           release — alt-tab mid-drag, a touch cancel, another control taking it — and the "am I
           dragging?" flag is the only thing the move handlers check. Left set, a later plain
           hover over the grip resizes the panel against a start point from minutes ago. */
        MinimapResizeGrip.PointerPressed += MinimapResizeGrip_PointerPressed;
        MinimapResizeGrip.PointerMoved += MinimapResizeGrip_PointerMoved;
        MinimapResizeGrip.PointerReleased += MinimapResizeGrip_PointerReleased;
        MinimapResizeGrip.PointerCaptureLost += (_, _) => _minimapResizing = false;

        // Wire minimap canvas interaction handlers once
        MinimapCanvas.PointerPressed += MinimapCanvas_PointerPressed;
        MinimapCanvas.PointerMoved += MinimapCanvas_PointerMoved;
        MinimapCanvas.PointerReleased += MinimapCanvas_PointerReleased;
        MinimapCanvas.PointerCaptureLost += (_, _) => _minimapDragging = false;

        UpdatePlanButtons();
    }

    /// <summary>
    /// The zoom, Fit and minimap buttons act on the operators on the canvas, and Save writes the plan behind them, so they
    /// are enabled only while a statement is drawn: not before a plan loads, and not after XML that is blank or does not
    /// parse, or a plan with no statement to draw. Save is also enabled for a plan the viewer holds but does not draw:
    /// one over the parser's size limit, one the parser refused for its depth or failed on, or one with no statement to
    /// draw. Saving is what takes such a plan to a tool that can open it. Text that is not XML, and XML that is not a
    /// ShowPlan document, is not a plan, and is not saved as one. The overflow menu's Save entry follows the button.
    /// </summary>
    private void UpdatePlanButtons()
    {
        var drawn = PlanScrollViewer.IsVisible && _currentStatement?.RootNode != null;
        ZoomInButton.IsEnabled = drawn;
        ZoomOutButton.IsEnabled = drawn;
        ZoomFitButton.IsEnabled = drawn;
        var heldUndrawn = _currentPlan is { } plan && !string.IsNullOrEmpty(plan.RawXml)
            && (plan.IsShowPlanXml || plan.RawXml.Length > PlanXml.MaxCharacters);
        SavePlanButton.IsEnabled = drawn || heldUndrawn;
        MinimapToggleButton.IsEnabled = drawn;
        PlanShown?.Invoke();
    }

    /// <summary>
    /// Gives the open side panels the widths <see cref="PlanPanelLayout.Fit"/> works out for the viewer's width, and the
    /// canvas column the minimum that goes with them, so neither a panel opening nor a splitter move leaves the canvas less
    /// than that. The width the Statements panel asks for is read from its column first: a column that is not as wide as
    /// the last fit left it was moved by its splitter, by a drag or by the arrow keys, and that width is the one asked for
    /// from then on. A click on the splitter, a drag against the canvas minimum and a cancelled drag leave the column as
    /// it was, so they change nothing. A viewer too narrow for both panels at their minimums shows one, the one opened
    /// last, and closes the other; the panel closed that way comes back when the viewer is wide enough for both again, or
    /// when the other panel closes. A panel still at the width it opened with also narrows beside the Properties panel, to
    /// leave the canvas <see cref="PlanPanelLayout.CanvasWidthBesideProperties"/> px. Before the first layout pass there is no width to fit to; the pass that gives one fits
    /// the panels.
    /// </summary>
    private void FitSidePanels()
    {
        var viewerWidth = Bounds.Width;
        if (viewerWidth <= 0)
            return;

        var statementsOpen = StatementsPanel.IsVisible;
        var propertiesOpen = PropertiesPanel.IsVisible;

        // Less than a pixel of difference is the layout's rounding of the fitted width, not a move of the splitter.
        if (statementsOpen && _statementsColumn.Width.IsAbsolute && Math.Abs(_statementsColumn.Width.Value - _statementsFittedWidth) >= 1)
        {
            _statementsWidth = _statementsColumn.Width.Value;
            _statementsWidthChosen = true;
        }

        var propertiesWidth = Math.Clamp(_propertiesPanelWidth, MinPropertiesWidth, MaxPropertiesWidth);
        var holdsBoth = PlanPanelLayout.HoldsBoth(viewerWidth, _statementsWidth, propertiesWidth, MinPropertiesWidth, PropertiesSplitterWidth);
        if (statementsOpen && propertiesOpen && !holdsBoth)
        {
            if (_statementsOpenedLast)
            {
                HidePropertiesPanel();
                _closedByFit = SidePanel.Properties;
                propertiesOpen = false;
            }
            else
            {
                HideStatementsPanel();
                _closedByFit = SidePanel.Statements;
                statementsOpen = false;
            }
        }
        else if (_closedByFit == SidePanel.Statements && !statementsOpen && (!propertiesOpen || holdsBoth))
        {
            _closedByFit = SidePanel.None;
            RevealStatementsPanel();
            statementsOpen = true;
        }
        else if (_closedByFit == SidePanel.Properties && !propertiesOpen && (!statementsOpen || holdsBoth))
        {
            _closedByFit = SidePanel.None;
            RevealPropertiesPanel();
            propertiesOpen = true;
        }

        var fit = PlanPanelLayout.Fit(
            viewerWidth,
            statementsOpen ? _statementsWidth : null,
            propertiesOpen ? propertiesWidth : null,
            MinPropertiesWidth,
            PropertiesSplitterWidth,
            propertiesOpen && !_statementsWidthChosen ? PlanPanelLayout.CanvasWidthBesideProperties : PlanPanelLayout.MinCanvasWidth);

        _fittingSidePanels = true;
        try
        {
            if (statementsOpen)
            {
                _statementsColumn.Width = new GridLength(fit.Statements);
                _statementsFittedWidth = fit.Statements;
            }

            if (propertiesOpen)
                _propertiesColumn.Width = new GridLength(fit.Properties);
            _canvasColumn.MinWidth = fit.CanvasMinimum;
        }
        finally
        {
            _fittingSidePanels = false;
        }
    }

    /// <summary>
    /// Exposes the raw XML so MainWindow can implement Save functionality.
    /// </summary>
    public string? RawXml => _currentPlan?.RawXml;

    /// <summary>
    /// Exposes the parsed and analyzed plan for advice generation.
    /// </summary>
    public ParsedPlan? CurrentPlan => _currentPlan;

    /// <summary>
    /// Reason the most recent <see cref="LoadPlan"/> failed (blank XML, parse error,
    /// or no renderable statements), or null when it succeeded. Lets callers surface
    /// why a plan didn't load instead of silently showing the empty state.
    /// </summary>
    public string? LastLoadError { get; private set; }

    /// <summary>What a request for advice on a plan that did not load is told.</summary>
    internal const string NoAdviceText = "This plan could not be loaded, so there is no advice for it.";

    /// <summary>
    /// <see cref="CurrentPlan"/> when the last load succeeded. A failed load keeps its XML in
    /// <see cref="RawXml"/>, but its empty plan is nothing to advise on or compare.
    /// </summary>
    public ParsedPlan? LoadedPlan => LastLoadError == null ? _currentPlan : null;

    /// <summary>
    /// Exposes the query text associated with this plan (if any).
    /// </summary>
    public string? QueryText => _queryText;

    /// <summary>
    /// The text that a Run Repro sent for this plan, with its note and values, set before <see cref="LoadPlan"/>.
    /// Null for a plan that came another way.
    /// </summary>
    internal PlanQueryText? RunText { get; set; }

    /// <summary>
    /// Server metadata for advice generation and Plan Insights display.
    /// </summary>
    public ServerMetadata? Metadata
    {
        get => _serverMetadata;
        set
        {
            _serverMetadata = value;
            if (_currentStatement != null)
                ShowServerContext();
        }
    }

    /// <summary>
    /// Connection string for schema lookups. Set when the plan was loaded from a connected session.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// The database this plan came from, when that is a Query Store grid's own database picker
    /// (or a History control opened from one) rather than the session's toolbar — null for every
    /// other plan tab, whose database is in <see cref="Origin"/>. A grid's picker is
    /// independent of the toolbar's, so a plan pulled from one can be sitting on a different
    /// database than DatabaseBox shows (E1). Copy Repro names this database first; Run Repro
    /// runs on <see cref="Origin"/>, and reads this only for a tab without one. Set once, in
    /// QuerySessionControl.AddPlanTab, from the grid's <c>Database</c> at the moment the plan was
    /// opened — not kept in sync with the grid afterward, the same way <see cref="ConnectionString"/>
    /// is a snapshot rather than a live link back to the session.
    /// </summary>
    public string? SourceDatabase { get; set; }

    /// <summary>
    /// Where this tab's plan came from, as list_plans says it: file, pasted, estimated, executed
    /// or query-store (#941). Set before <see cref="LoadPlan"/>.
    /// </summary>
    internal string PlanSource { get; set; } = "file";

    /// <summary>
    /// The database a run from a plan tab of its own ran in. Such a tab has no <see cref="Origin"/>.
    /// </summary>
    internal string? RunDatabase { get; set; }

    /// <summary>The database this plan is known to have been captured in, or null, as for a file.</summary>
    internal string? CapturedDatabase => SourceDatabase ?? Origin?.Database ?? RunDatabase;

    /// <summary>
    /// The server a plan was captured on by a run with no session, which has no
    /// <see cref="Origin"/>. It stays when the tab's toolbar moves to another server.
    /// </summary>
    internal string? RunServer { get; set; }

    /// <summary>The id this tab's plan has for the MCP tools.</summary>
    internal string McpSessionId => _mcpSessionId;

    /// <summary>
    /// Whether the server this plan was captured on cannot <c>USE</c> another database. False for
    /// a plan from no server.
    /// </summary>
    internal bool CapturedOnAzureSqlDatabase =>
        (Origin?.Connection.ServerName ?? RunServer) is { } server
        && AzureSql.IsAzureSqlDatabase(Metadata?.EngineEdition, server);

    /// <summary>
    /// The name the Compare Plans picker shows for this tab. The tabs belong to the UI thread and MCP
    /// calls arrive on others, so the read is made there. A UI thread that does not answer, a failed
    /// read and a viewer that is in no tab all give the name last read, or null when none was.
    /// </summary>
    private string? CurrentPickerLabel() =>
        UiThreadRead.TryRead(ReadPickerLabel, out var label) ? label : _keptPickerLabel;

    /// <summary>Reads the name on the UI thread and keeps it. Never throws.</summary>
    private string? ReadPickerLabel()
    {
        try
        {
            if (PickerLabelReader(this) is { } label)
                _keptPickerLabel = label;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading a plan tab's name failed: {ex.Message}");
        }

        return _keptPickerLabel;
    }

    private volatile string? _keptPickerLabel;

    /// <summary>Reads this viewer's Compare Plans name. A test can set it to fail or to watch the reads.</summary>
    internal Func<PlanViewerControl, string?> PickerLabelReader { get; set; } = MainWindow.PickerLabelFor;

    /* A new plan tab loads before it goes into the strip, so this is where the name is first known. */
    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        ReadPickerLabel();
    }

    /// <summary>
    /// Whether this viewer is living as a sub-tab inside a query session, rather than as a
    /// top-level tab of its own.
    ///
    /// <para>Hosted, it drops the connection half of its toolbar — Reconnect, the server label
    /// and the Database picker — because the session's toolbar is one row above showing the same
    /// connection, and its own picker was permanently disabled there anyway: a plan inside a
    /// session inherits <see cref="ConnectionString"/> from the session (see
    /// QuerySessionControl.AddPlanTab), and never populates a database list of its own. Two
    /// stacked toolbars, three of the controls duplicated, one of them dead.</para>
    ///
    /// <para>Everything plan-scoped stays: zoom, Fit, the zoom readout, Save .sqlplan and
    /// Statements. And schema lookups keep working, since they read ConnectionString rather than
    /// the controls.</para>
    /// </summary>
    public bool HostedInSession
    {
        get => _hostedInSession;
        set
        {
            _hostedInSession = value;
            PlanConnectionControls.IsVisible = !value;
        }
    }

    private bool _hostedInSession;

    // Connection state for plans that connect via the toolbar
    private ServerConnection? _planConnection;
    private ICredentialService? _planCredentialService;
    private ConnectionStore? _planConnectionStore;
    private string? _planSelectedDatabase;

    /// <summary>
    /// Provide credential service and connection store so the plan viewer can show a connection dialog.
    /// </summary>
    public void SetConnectionServices(ICredentialService credentialService, ConnectionStore connectionStore)
    {
        _planCredentialService = credentialService;
        _planConnectionStore = connectionStore;
    }

    /// <summary>
    /// Update the connection UI to reflect an active connection (used when connection is
    /// inherited). Label and button only — the session-hosted viewers that call this hide the
    /// whole connection toolbar, so there is no picker to feed. A standalone tab with a live
    /// toolbar wants <see cref="AdoptConnection"/> instead.
    /// </summary>
    public void SetConnectionStatus(string serverName, string? database)
    {
        PlanServerLabel.Text = serverName;
        PlanServerLabel.BindBrush(TextBlock.ForegroundProperty, "SuccessBrush");
        PlanConnectButton.Content = AppIcons.MakeContent(AppIcons.Connect, "Reconnect");
        if (database != null)
            _planSelectedDatabase = database;
    }

    /// <summary>The connection the toolbar is on, or null when the tab has none.</summary>
    internal ServerConnection? PlanConnection => _planConnection;

    /// <summary>The login service that goes with <see cref="PlanConnection"/>.</summary>
    internal ICredentialService? PlanCredentials => _planCredentialService;

    /// <summary>
    /// Takes over a connection the ConnectionDialog just validated, for a standalone tab whose
    /// toolbar is visible: paints the status AND fills, enables and pre-selects the database
    /// picker, with <see cref="_planConnection"/> set so changing the picker actually switches
    /// <see cref="ConnectionString"/>. Status alone left a green label over a disabled, empty
    /// picker — the same lie the connect handlers used to tell (#540 follow-up).
    ///
    /// <para>Call <see cref="SetConnectionServices"/> first: the picker's SelectionChanged
    /// rebuilds the connection string through the credential service.</para>
    /// </summary>
    public void AdoptConnection(ServerConnection connection, string? database,
        IReadOnlyList<string> databases)
    {
        _planConnection = connection;
        SetConnectionStatus(connection.ServerName, database);

        ShowPlanDatabases(databases);
    }

    /// <summary>
    /// Fills the toolbar's database picker for a new connection and puts it on
    /// <see cref="_planSelectedDatabase"/>. The picker keeps its old selection over a new list
    /// that holds it, and says so as if the user had picked it, so the list and the cleared
    /// selection do not count as a pick (#888).
    /// </summary>
    private void ShowPlanDatabases(IReadOnlyList<string> databases)
    {
        _writingDatabaseList = true;
        try
        {
            PlanDatabaseBox.ItemsSource = databases;
            PlanDatabaseBox.IsEnabled = true;
            PlanDatabaseBox.SelectedIndex = -1;
        }
        finally
        {
            _writingDatabaseList = false;
        }
        SelectPlanDatabase();
    }

    private bool _writingDatabaseList;

    // Events for MainWindow to wire up advice/repro actions
    public event EventHandler? HumanAdviceRequested;
    public event EventHandler? RobotAdviceRequested;
    public event EventHandler? CopyReproRequested;
    public event EventHandler<string>? OpenInEditorRequested;

    /// <summary>
    /// Navigates to operator <paramref name="nodeId"/> of one statement of the plan. Operator ids
    /// restart at 0 in every statement, so a bare number names a different operator in each; this
    /// switches the viewer to the statement first when it is not the one on screen, then selects
    /// the operator there.
    /// </summary>
    /// <param name="statementIndex">Zero-based position of the statement in the plan's
    /// <see cref="PlanStatements.EnumerateAll(ParsedPlan)"/> order, which is also the order of the
    /// analysis' statements. A negative value means "the statement on screen".</param>
    /// <param name="nodeId">The operator id within that statement.</param>
    public void NavigateToNode(int statementIndex, int nodeId)
    {
        if (statementIndex >= 0)
        {
            if (_currentPlan == null)
                return;

            var target = PlanStatements.EnumerateAll(_currentPlan).ElementAtOrDefault(statementIndex);
            if (target == null)
                return;

            if (!ReferenceEquals(target, _currentStatement))
            {
                // A statement with no operators is not in the grid and cannot be shown.
                var row = (StatementsGrid.ItemsSource as IEnumerable<StatementRow>)
                    ?.FirstOrDefault(r => ReferenceEquals(r.Statement, target));
                if (row == null)
                    return;

                StatementsGrid.SelectedItem = row;

                // The grid renders on selection; render directly if it did not (it would not for a selection that did not change).
                if (!ReferenceEquals(target, _currentStatement))
                    RenderStatement(target);
            }
        }

        NavigateToNode(nodeId);
    }

    /// <summary>
    /// Whether the viewer is in a window that is open. A viewer in a tab that is not selected is,
    /// because it keeps its logical parents. One whose tab or detached window was closed is not.
    /// </summary>
    internal bool IsInOpenWindow => this.FindLogicalAncestorOfType<Window>() is { IsVisible: true };

    /// <summary>Raised when the tab or detached window that holds the plan has been closed.</summary>
    internal event Action? ClosedForGood;

    /// <summary>Raised when another plan or statement is shown, or none.</summary>
    internal event Action? PlanShown;

    /// <summary>Raised when the viewer is given a plan, so also when a changed file is loaded over the one it had.</summary>
    internal event Action? PlanLoaded;

    /// <summary>
    /// <see cref="Clear"/> for a plan whose tab is closing, and word of it to what is still open
    /// about the plan. Clear alone is also the first half of a reload, where the tab stays.
    /// </summary>
    internal void ReleaseOnClose()
    {
        Clear();
        ClosedForGood?.Invoke();
    }

    /// <summary>
    /// Selects each tab that holds the viewer, the window's and a query session's inside it, and
    /// activates the window, out of the taskbar if it is minimized (#932). The logical tree,
    /// because an unselected tab's content has no visual parent.
    /// </summary>
    private void BringForward()
    {
        foreach (var tab in this.GetLogicalAncestors().OfType<TabItem>().Reverse().ToList())
        {
            if (tab.Parent is TabControl strip)
                strip.SelectedItem = tab;
        }

        if (this.FindLogicalAncestorOfType<Window>() is { } window)
            Helpers.DetachedWindowHelper.BringForward(window);
    }

    /// <summary>
    /// Navigates to a specific plan node by ID in the statement on screen: brings the viewer
    /// forward, selects the node, zooms to show it, and scrolls to center it in the viewport.
    /// </summary>
    public void NavigateToNode(int nodeId)
    {
        // Find the Border for this node
        Border? targetBorder = null;
        PlanNode? targetNode = null;
        foreach (var (border, node) in _nodeBorderMap)
        {
            if (node.NodeId == nodeId)
            {
                targetBorder = border;
                targetNode = node;
                break;
            }
        }

        if (targetBorder == null || targetNode == null)
            return;

        // The plan may be behind another tab or window.
        BringForward();

        // Select the node (highlights it and shows properties)
        SelectNode(targetBorder, targetNode);

        // If the node is too small at the current zoom, zoom in so it's ~1/4 of the viewport
        var nodeW = PlanLayoutEngine.NodeWidth;
        var nodeH = PlanLayoutEngine.GetNodeHeight(targetNode);
        ScrollToNodeAfterLayout(targetNode, (viewWidth, viewHeight) =>
        {
            var minVisibleZoom = Math.Min(viewWidth / (nodeW * 4), viewHeight / (nodeH * 4));
            return _zoomLevel < minVisibleZoom ? Math.Min(minVisibleZoom, 1.0) : _zoomLevel;
        });
    }

    /// <summary>
    /// Parses and renders a plan. Returns true when a plan was rendered; false when the
    /// XML was blank, failed to parse, or contained no renderable statements (in which case
    /// the empty state explains why and <see cref="LastLoadError"/> holds the reason).
    /// </summary>
    public bool LoadPlan(string planXml, string label, string? queryText = null)
    {
        _label = label;
        _queryText = queryText;
        LastLoadError = null;
        RunMessageBanner.IsVisible = false;
        // Before the plan is read: one that turns out empty has replaced the old one as well.
        PlanLoaded?.Invoke();

        // Query text stored for copy/repro but no longer shown in a
        // separate expander — it's already visible in the Statements grid.

        // A Query Store row can have a NULL/empty query_plan; don't treat that
        // (or a parse failure) as a silent "No Plan Loaded".
        if (string.IsNullOrWhiteSpace(planXml))
        {
            LastLoadError = "The plan is empty: this source has no stored query plan XML.";
            ShowEmptyState("Couldn't Load Plan", LastLoadError);
            return false;
        }

        _currentPlan = ShowPlanParser.Parse(planXml);

        // ShowPlanParser never throws; it records failures in ParseError and returns an
        // empty plan. Surface that instead of rendering a blank "No Plan Loaded" panel.
        if (!string.IsNullOrEmpty(_currentPlan.ParseError))
        {
            LastLoadError = _currentPlan.ParseError;
            ShowEmptyState("Couldn't Load Plan", $"Parse error: {_currentPlan.ParseError}");
            return false;
        }

        /* A .planview.json that cannot be used (a bad suppression, malformed JSON) must not stop a
           plan from opening. Analyze with the defaults and say so in the toolbar; the message
           names the file at fault. */
        AnalyzerConfig analyzerConfig;
        try
        {
            analyzerConfig = ConfigLoader.Load();
            ConfigNoticeText.IsVisible = false;
            ConfigNoticeText.Text = "";
            ToolTip.SetTip(ConfigNoticeText, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
        {
            analyzerConfig = AnalyzerConfig.Default;
            ConfigNoticeText.Text = "Config ignored: " + ex.Message;
            ConfigNoticeText.Foreground = FindBrushResource("WarningBrush");
            ConfigNoticeText.IsVisible = true;
            ToolTip.SetTip(ConfigNoticeText, ex.Message);
        }
        PlanAnalysisPipeline.AnalyzeParsed(_currentPlan, analyzerConfig, _serverMetadata);

        /* #456 gave the analysis pipeline and Human/Robot Advice (ResultMapper) the shared
           PlanStatements.EnumerateAll traversal, which descends into stored procedure and UDF
           bodies. The grid and the MCP registration below kept walking batch.Statements, so an
           EXEC <procedure> plan showed one grid row — the EXEC itself — and registered near-zero
           counts, while the advice discussed dozens of warnings the UI could neither display nor
           navigate to. Same traversal here so what the grid shows, what the session reports, and
           what the advice says are the same plan. */
        var everyStatement = PlanStatements.EnumerateAllWithContainer(_currentPlan).ToList();
        _recoveredStatementText = ResultMapper.RecoveredStatementText(
            everyStatement.Select(e => e.Statement).ToList(), queryText);
        _recoveredTextHasLiterals = _recoveredStatementText != null
            && !ResultMapper.ContainsPlanText(_recoveredStatementText, everyStatement[0].Statement);

        /* Only statements with a root node can render on the canvas. The same filter has always
           applied to the outer batch (where the parser's synthetic statement roots mean it
           rarely excludes anything); it now applies across the whole traversal. */
        var allStatements = everyStatement
            .Where(e => e.Statement.RootNode != null)
            .ToList();

        if (allStatements.Count == 0)
        {
            LastLoadError = "The plan parsed but contains no statements to display.";
            ShowEmptyState("Couldn't Load Plan", LastLoadError);
            return false;
        }

        EmptyState.IsVisible = false;
        PlanScrollViewer.IsVisible = true;

        // Always show statement grid — useful summary even for single-statement plans
        PopulateStatementsGrid(allStatements);
        ShowStatementsPanel();
        StatementsGrid.SelectedIndex = 0;

        /* Register with MCP session manager for AI tool access. Counts run over EVERY statement,
           renderable or not, because that is what the advice an MCP client reads was built from:
           statement-level PlanWarnings plus all node warnings, proc/UDF bodies included.
           StatementCount likewise matches the analysis output's total_statements rather than the
           grid's renderable subset. */
        int warningCount = 0, criticalCount = 0;
        foreach (var entry in everyStatement)
        {
            var s = entry.Statement;
            // Suppressed findings (#651) and info findings (#929) do not count, matching the analysis summary.
            warningCount += s.PlanWarnings.Count(w => !w.IsSuppressed && w.Severity != PlanWarningSeverity.Info);
            criticalCount += s.PlanWarnings.Count(w => !w.IsSuppressed && w.Severity == PlanWarningSeverity.Critical);
            if (s.RootNode != null)
                CountNodeWarnings(s.RootNode, ref warningCount, ref criticalCount);
        }

        /* #941: a plan from a file or a paste came from no server this app knows of, whatever
           the toolbar is later connected to, so only the other sources name one. */
        var fromServer = PlanSource is not ("file" or "pasted");
        /* For a viewer that is in its tab already. */
        ReadPickerLabel();
        PlanSessionManager.Instance.Register(new PlanViewer.Core.Models.PlanSession
        {
            SessionId = _mcpSessionId,
            Label = label,
            LabelSource = CurrentPickerLabel,
            KeptLabelSource = () => _keptPickerLabel,
            Source = PlanSource,
            ConnectionInfo = fromServer ? Origin?.Connection.ServerName ?? PlanConnection?.ServerName : null,
            OriginDatabase = fromServer ? Origin?.Database ?? RunDatabase : null,
            CapturedOnAzureSqlDatabase = fromServer ? () => CapturedOnAzureSqlDatabase : null,
            ServerFacts = () => Metadata,
            Plan = _currentPlan,
            QueryText = queryText,
            RunText = RunText,
            DatabaseName = SourceDatabase,
            StatementCount = everyStatement.Count,
            HasActualStats = PlanStatements.HasActualStats(everyStatement.Select(e => e.Statement)),
            WarningCount = warningCount,
            CriticalWarningCount = criticalCount,
            MissingIndexCount = _currentPlan.AllMissingIndexes.Count
        });

        return true;
    }

    /// <summary>
    /// Shows the empty-state panel with a title and, optionally, an error detail line.
    /// When <paramref name="error"/> is null the normal "open a file" hint is shown instead.
    /// </summary>
    private void ShowEmptyState(string title, string? error)
    {
        EmptyStateTitle.Text = title;
        if (string.IsNullOrEmpty(error))
        {
            EmptyStateError.IsVisible = false;
            EmptyStateHint.IsVisible = true;
        }
        else
        {
            EmptyStateError.Text = error;
            EmptyStateError.IsVisible = true;
            EmptyStateHint.IsVisible = false;
        }
        EmptyState.IsVisible = true;
        PlanScrollViewer.IsVisible = false;
        UpdatePlanButtons();
    }

    /// <summary>
    /// Shows a message over the plan about the run that captured it: a failure after some plans
    /// came back (red), or a transaction the script left open.
    /// </summary>
    internal void ShowRunMessage(string message, bool isError)
    {
        RunMessageText.Text = message;
        RunMessageText[!TextBlock.ForegroundProperty] =
            new DynamicResourceExtension(isError ? "ErrorBrush" : "ForegroundBrush");
        RunMessageBanner.IsVisible = true;
    }

    public void Clear()
    {
        PlanSessionManager.Instance.Unregister(_mcpSessionId);
        PlanCanvas.Children.Clear();
        _nodeBorderMap.Clear();
        _currentPlan = null;
        _currentStatement = null;
        _queryText = null;
        _recoveredStatementText = null;
        _recoveredTextHasLiterals = false;
        _selectedNodeBorder = null;
        _selectedNode = null;
        LastLoadError = null;
        ShowEmptyState("No Plan Loaded", null);
        InsightsPanel.IsVisible = false;
        RunMessageBanner.IsVisible = false;
        CostText.Text = "";
        ToolTip.SetTip(CostText, null);
        ConfigNoticeText.IsVisible = false;
        // The panel a fit closed belonged to the plan that is going, so it does not come back for the next one.
        _closedByFit = SidePanel.None;
        CloseStatementsPanel();
        // Button and divider both belong to the overflow — see ShowStatementsPanel.
        Overflow.SetAvailable(StatementsButton, false);
        ClosePropertiesPanel();
        CloseMinimapPanel();
    }


    #region Minimap


    private static readonly Color[] MinimapBranchColors =
    {
        Color.FromArgb(0x30, 0x4F, 0xA3, 0xFF), // blue
        Color.FromArgb(0x30, 0x7B, 0xCF, 0x7B), // green
        Color.FromArgb(0x30, 0xFF, 0xB3, 0x47), // orange
        Color.FromArgb(0x30, 0xE5, 0x73, 0x73), // red
        Color.FromArgb(0x30, 0xCF, 0x7B, 0xCF), // purple
        Color.FromArgb(0x30, 0x7B, 0xCF, 0xCF), // teal
        Color.FromArgb(0x30, 0xFF, 0xE0, 0x4F), // yellow
        Color.FromArgb(0x30, 0xFF, 0x7B, 0xA5), // pink
    };


    // Cached per render cycle in RenderMinimap() to avoid per-node brush creation
    private IBrush _minimapNodeBorderBrushCache = Brushes.Gray;


    #endregion


    #region Plan Viewer Connection

    private async void PlanConnect_Click(object? sender, RoutedEventArgs e)
    {
        if (_planCredentialService == null || _planConnectionStore == null) return;

        // Pass the current database so a reconnect comes back to it rather than master.
        var dialog = new ConnectionDialog(_planCredentialService, _planConnectionStore, _planSelectedDatabase,
            _planConnection?.ServerName, _planConnection);
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not Window parentWindow) return;

        var result = await dialog.ShowDialog<bool?>(parentWindow);
        if (result != true || dialog.ResultConnection == null) return;

        UsePlanConnection(dialog.ResultConnection, dialog.ResultDatabase, dialog.ResultDatabases,
            dialog.ResultCredentials!);
    }

    /// <summary>
    /// Moves the toolbar to a connection the dialog has just opened. Internal so a test can do it
    /// without a dialog.
    /// </summary>
    internal void UsePlanConnection(ServerConnection connection, string? database,
        IReadOnlyList<string> databases, ICredentialService credentials)
    {
        // A failed reconnect leaves the connection before it in place and working.
        var stillOn = ConnectionString != null ? _planConnection : null;
        var connectionString = TryBuildPlanConnectionString(connection, database, credentials, stillOn);
        if (connectionString == null) return;

        // The toolbar keeps the login this connection opened with, paired with its server.
        _planCredentialService = credentials;
        _planConnection = connection;
        _planSelectedDatabase = database;
        ConnectionString = connectionString;
        PlanConnectButton.Content = AppIcons.MakeContent(AppIcons.Connect, "Reconnect");

        /* The dialog only closes with true after it opened this connection and enumerated
           these databases — through the database the user named, which is the one some
           logins (Azure SQL DB, JIT access) can open when master is off limits. Asking
           again here through a second, hardcoded-master connection was a wasted round trip
           whose swallowed failure left a green toolbar over a dead database picker. Same
           hand-over QuerySessionControl's connect block takes. */
        ShowPlanDatabases(databases);
    }

    /// <summary>
    /// The connection string for <paramref name="database"/>, with the toolbar's label showing
    /// the server, or null with the label showing why the stored login cannot be read. When
    /// <paramref name="stillOn"/> is a connection the tab keeps despite the failure, the label
    /// goes on naming it and the reason is in the tooltip. Otherwise the tab has no connection
    /// string, and the label says so in the error colour. The callers are event handlers, where
    /// an exception that escapes ends the app.
    /// </summary>
    private string? TryBuildPlanConnectionString(ServerConnection connection, string? database,
        ICredentialService credentials, ServerConnection? stillOn)
    {
        try
        {
            var connectionString = connection.GetConnectionString(credentials, database);
            PlanServerLabel.Text = connection.ServerName;
            PlanServerLabel.BindBrush(TextBlock.ForegroundProperty, "SuccessBrush");
            ToolTip.SetTip(PlanServerLabel, null);
            return connectionString;
        }
        catch (Exception ex)
        {
            if (stillOn != null)
            {
                PlanServerLabel.Text = $"{stillOn.ServerName} (reconnect failed)";
            }
            else
            {
                PlanServerLabel.Text = $"{connection.ServerName}: {ex.Message}";
                PlanServerLabel.BindBrush(TextBlock.ForegroundProperty, "ErrorBrush");
            }

            ToolTip.SetTip(PlanServerLabel, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Points the picker at <see cref="_planSelectedDatabase"/> when the list holds it. The
    /// selection this raises recomputes the same ConnectionString the caller already set, which
    /// is idempotent on purpose — the handler is the one place the string is derived.
    /// </summary>
    private void SelectPlanDatabase()
    {
        if (_planSelectedDatabase == null) return;

        for (int i = 0; i < PlanDatabaseBox.Items.Count; i++)
        {
            if (PlanDatabaseBox.Items[i]?.ToString() == _planSelectedDatabase)
            {
                PlanDatabaseBox.SelectedIndex = i;
                break;
            }
        }
    }

    private void PlanDatabase_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_writingDatabaseList) return;
        if (_planConnection == null || _planCredentialService == null || PlanDatabaseBox.SelectedItem == null) return;

        _planSelectedDatabase = PlanDatabaseBox.SelectedItem.ToString();
        ConnectionString = TryBuildPlanConnectionString(
            _planConnection, _planSelectedDatabase, _planCredentialService, stillOn: null);
    }

    #endregion

    #region Schema Lookup


    // --- Formatters (same logic as QuerySessionControl) ---


    #endregion
}

/// <summary>Sort DataGrid column by a long property on StatementRow.</summary>
public class LongComparer : System.Collections.IComparer
{
    private readonly Func<StatementRow, long> _selector;
    public LongComparer(Func<StatementRow, long> selector) => _selector = selector;
    public int Compare(object? x, object? y)
    {
        if (x is StatementRow a && y is StatementRow b)
            return _selector(a).CompareTo(_selector(b));
        return 0;
    }
}

/// <summary>Sort DataGrid column by a double property on StatementRow.</summary>
public class DoubleComparer : System.Collections.IComparer
{
    private readonly Func<StatementRow, double> _selector;
    public DoubleComparer(Func<StatementRow, double> selector) => _selector = selector;
    public int Compare(object? x, object? y)
    {
        if (x is StatementRow a && y is StatementRow b)
            return _selector(a).CompareTo(_selector(b));
        return 0;
    }
}
