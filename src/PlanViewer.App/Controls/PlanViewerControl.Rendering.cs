using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace PlanViewer.App.Controls;

public partial class PlanViewerControl : UserControl
{
    private static void CountNodeWarnings(PlanNode node, ref int total, ref int critical)
    {
        /* Suppressed findings (#651) stay visible but do not count, and info findings are not warnings (#929), matching
           the analysis summary. */
        total += node.Warnings.Count(w => !w.IsSuppressed && w.Severity != PlanWarningSeverity.Info);
        critical += node.Warnings.Count(w => !w.IsSuppressed && w.Severity == PlanWarningSeverity.Critical);
        foreach (var child in node.Children)
            CountNodeWarnings(child, ref total, ref critical);
    }

    private void RenderStatement(PlanStatement statement)
    {
        _currentStatement = statement;
        UpdatePlanButtons();
        PlanCanvas.Children.Clear();
        _nodeBorderMap.Clear();
        _selectedNodeBorder = null;
        _selectedNode = null;

        /* The Properties panel shows an operator of the statement that was on screen. Left open it
           would keep showing it, its warning links would resolve their node ids against this
           statement's operators, and a panel hidden for lack of width would come back with it. */
        ClosePropertiesPanel();

        DrawOperatorTree(statement);

        /* The rest runs for a statement with no operator tree too, so nothing of the previous statement stays. */
        ShowMissingIndexes(statement.MissingIndexes);
        ShowParameters(statement);
        ShowWaitStats(statement);
        ShowRuntimeSummary(statement);
        ShowInsightsPanel();

        // Scroll to top-left so the plan root is immediately visible
        PlanScrollViewer.Offset = new Avalonia.Vector(0, 0);

        // Canvas-level context menu (zoom, advice, repro, save)
        // Set on ScrollViewer, not Canvas — Canvas has no background so it's not hit-testable
        PlanScrollViewer.ContextMenu = BuildCanvasContextMenu();

        CostText.Text = "";

        // Update minimap if visible
        if (MinimapPanel.IsVisible)
            Avalonia.Threading.Dispatcher.UIThread.Post(RenderMinimap, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Lays the statement's operators out on the canvas. A statement with no operator tree leaves the canvas
    /// empty and without a size.</summary>
    private void DrawOperatorTree(PlanStatement statement)
    {
        if (statement.RootNode == null)
        {
            PlanCanvas.Width = 0;
            PlanCanvas.Height = 0;
            return;
        }

        // Layout
        PlanLayoutEngine.Layout(statement);
        var (width, height) = PlanLayoutEngine.GetExtents(statement.RootNode);
        PlanCanvas.Width = width;
        PlanCanvas.Height = height;

        // Render edges first (behind nodes)
        var divergenceLimit = Math.Max(2.0, AppSettingsService.Load().AccuracyRatioDivergenceLimit);
        RenderEdges(statement.RootNode, divergenceLimit);

        /* Render nodes. The root carries the badge, so it takes the findings the statement list counts for this
           statement: its own and every operator's, without the suppressed ones. */
        var findings = statement.PlanWarnings.ToList();
        CollectWarnings(statement.RootNode, findings);
        findings.RemoveAll(w => w.IsSuppressed);
        RenderNodes(statement.RootNode, divergenceLimit, findings);
    }

    private void RenderNodes(PlanNode node, double divergenceLimit, List<PlanWarning>? statementFindings = null)
    {
        var visual = CreateNodeVisual(node, divergenceLimit, statementFindings);
        Canvas.SetLeft(visual, node.X);
        Canvas.SetTop(visual, node.Y);
        PlanCanvas.Children.Add(visual);

        foreach (var child in node.Children)
            RenderNodes(child, divergenceLimit);
    }

    private Border CreateNodeVisual(PlanNode node, double divergenceLimit, List<PlanWarning>? statementFindings = null)
    {
        var isExpensive = node.IsExpensive;

        var bgBrush = isExpensive
            ? new SolidColorBrush(Color.FromArgb(0x30, 0xE5, 0x73, 0x73))
            : FindBrushResource("BackgroundLightBrush");

        var borderBrush = isExpensive
            ? OrangeRedBrush
            : FindBrushResource("BorderBrush");

        var border = new Border
        {
            Width = PlanLayoutEngine.NodeWidth,
            MinHeight = PlanLayoutEngine.NodeHeightMin,
            Background = bgBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(isExpensive ? 2 : 1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 4, 6, 4),
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        // Map border to node (replaces WPF Tag)
        _nodeBorderMap[border] = node;

        // Tooltip: the root lists every finding of the statement, the info ones too
        ToolTip.SetTip(border, statementFindings is { Count: > 0 }
            ? BuildNodeTooltipContent(node, statementFindings)
            : BuildNodeTooltipContent(node));

        // Click to select + show properties
        border.PointerPressed += Node_Click;

        // Right-click context menu
        border.ContextMenu = BuildNodeContextMenu(node);

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

        // Icon row: icon + optional warning/parallel indicators
        var iconRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var iconBitmap = IconHelper.LoadIcon(node.IconName);
        if (iconBitmap != null)
        {
            iconRow.Children.Add(new Image
            {
                Source = iconBitmap,
                Width = 32,
                Height = 32,
                Margin = new Thickness(0, 0, 0, 2)
            });
        }

        // Warning indicator badge (orange triangle with !). A node with only info findings, or only suppressed ones
        // (#651), shows none.
        if (node.Warnings.Any(w => !w.IsSuppressed && w.Severity != PlanWarningSeverity.Info))
        {
            var warnBadge = new Grid
            {
                Width = 20, Height = 20,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            warnBadge.Children.Add(new AvaloniaPath
            {
                Data = StreamGeometry.Parse("M 10,0 L 20,18 L 0,18 Z"),
                Fill = OrangeBrush
            });
            warnBadge.Children.Add(new TextBlock
            {
                Text = "!",
                FontSize = 12,
                FontWeight = FontWeight.ExtraBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            });
            iconRow.Children.Add(warnBadge);
        }

        // Parallel indicator badge (amber circle with arrows)
        if (node.Parallel)
        {
            var parBadge = new Grid
            {
                Width = 20, Height = 20,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            parBadge.Children.Add(new Ellipse
            {
                Width = 20, Height = 20,
                Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07))
            });
            parBadge.Children.Add(new TextBlock
            {
                Text = "\u21C6",
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            iconRow.Children.Add(parBadge);
        }

        // Nonclustered index count badge (modification operators maintaining multiple NC indexes)
        if (node.NonClusteredIndexCount > 0)
        {
            var ncBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x6C, 0x75, 0x7D)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 1),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"+{node.NonClusteredIndexCount} NC",
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White
                }
            };
            iconRow.Children.Add(ncBadge);
        }

        stack.Children.Add(iconRow);

        // Operator name
        var fgBrush = FindBrushResource("ForegroundBrush");

        // Operator name — for exchanges, show "Parallelism" + "(Gather Streams)" etc.
        var opLabel = node.PhysicalOp;
        if (node.PhysicalOp == "Parallelism" && !string.IsNullOrEmpty(node.LogicalOp)
            && node.LogicalOp != "Parallelism")
        {
            opLabel = $"Parallelism\n({node.LogicalOp})";
        }
        stack.Children.Add(new TextBlock
        {
            Text = opLabel,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = fgBrush,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = PlanLayoutEngine.NodeWidth - 16,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        // Cost percentage — only highlight in estimated plans; actual plans use duration/CPU colors
        // A node whose own cost is unknown (#741) reads "Cost: unknown" and is never highlighted.
        IBrush costColor = !node.HasActualStats && node.CostPercent >= 50 ? OrangeRedBrush
            : !node.HasActualStats && node.CostPercent >= 25 ? OrangeBrush
            : fgBrush;

        stack.Children.Add(new TextBlock
        {
            Text = node.OperatorCostUnknown ? $"Cost: {OperatorCostNote.Unknown}" : $"Cost: {node.CostPercent}%",
            FontSize = 10,
            Foreground = costColor,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        // Actual plan stats: elapsed time, CPU time, and row counts
        if (node.HasActualStats)
        {
            // Compute own time (subtract children in row mode)
            var ownElapsedMs = NodeTimeAttribution.GetOwnElapsedMs(node);
            var ownCpuMs = NodeTimeAttribution.GetOwnCpuMs(node);

            // Elapsed time -- color based on own time, not cumulative
            var ownElapsedSec = ownElapsedMs / 1000.0;
            IBrush elapsedBrush = ownElapsedSec >= 1.0 ? OrangeRedBrush
                : ownElapsedSec >= 0.1 ? OrangeBrush : fgBrush;
            stack.Children.Add(new TextBlock
            {
                Text = $"{ownElapsedSec:F3}s",
                FontSize = 10,
                Foreground = elapsedBrush,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            // CPU time -- color based on own time
            var ownCpuSec = ownCpuMs / 1000.0;
            IBrush cpuBrush = ownCpuSec >= 1.0 ? OrangeRedBrush
                : ownCpuSec >= 0.1 ? OrangeBrush : fgBrush;
            stack.Children.Add(new TextBlock
            {
                Text = $"CPU: {ownCpuSec:F3}s",
                FontSize = 10,
                Foreground = cpuBrush,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            // Actual rows of Estimated rows (accuracy %) -- red if off by divergence limit
            // #594: EstimateRows is per execution. On the inner side of a Nested Loops join,
            // ActualExecutions is a real per-execution count, so the estimate has to scale by it
            // to compare fairly against the summed ActualRows. Everywhere else — including a
            // parallel zone, where ActualExecutions just counts threads — the estimate stays
            // per-execution. RowEstimateHelper is the one place that decides which applies.
            // #611: PlanRowAccuracy adds decimals where N0 would print numbers that contradict
            // the percentage ("1 of 1 (89%)").
            var accuracyRatio = RowEstimateHelper.GetRowAccuracyRatio(node);
            IBrush rowBrush = (accuracyRatio < 1.0 / divergenceLimit || accuracyRatio > divergenceLimit) ? OrangeRedBrush : fgBrush;
            stack.Children.Add(RowEstimateHelper.DidNotRun(node)
                ? new TextBlock
                {
                    Text = PlanRowAccuracy.DidNotRunText,
                    FontSize = NodeRowLineFontSize,
                    Foreground = fgBrush,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
                : BuildNodeRowLine(node.ActualRows, RowEstimateHelper.GetExpectedRows(node), rowBrush));
        }

        // Object name -- show full object name, wrap if needed
        if (!string.IsNullOrEmpty(node.ObjectName))
        {
            var objBlock = new TextBlock
            {
                Text = node.FullObjectName ?? node.ObjectName,
                FontSize = 10,
                Foreground = fgBrush,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = PlanLayoutEngine.NodeWidth - 16,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            stack.Children.Add(objBlock);
        }

        // Findings badge on the root node: warnings as the statement list counts them, else the info findings
        var warningCount = statementFindings?.Count(w => w.Severity != PlanWarningSeverity.Info) ?? 0;
        if (warningCount > 0)
        {
            var badgeRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            };
            badgeRow.Children.Add(new TextBlock
            {
                Text = "\u26A0",
                FontSize = 13,
                Foreground = OrangeBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            });
            badgeRow.Children.Add(new TextBlock
            {
                Text = $"{warningCount} warning{(warningCount == 1 ? "" : "s")}",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = OrangeBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            stack.Children.Add(badgeRow);
        }
        else if (statementFindings is { Count: > 0 })
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"{statementFindings.Count} info",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = WarningSeverityBrush(PlanWarningSeverity.Info),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        border.Child = stack;
        return border;
    }

    private const double NodeRowLineFontSize = 10;

    /// <summary>The smallest type the row line is set in to keep its percentage. A line that needs less drops it.</summary>
    private const double NodeRowLineMinFontSize = 7;

    /// <summary>The text room in an operator box.</summary>
    private const double NodeTextRoom = PlanLayoutEngine.NodeWidth - 16;

    /// <summary>
    /// The "actual of estimated (percent)" line of an operator box. It is never trimmed, because a cut percentage reads
    /// as another number: when the full counts do not fit the box they are written short, unless the short counts do not
    /// give the percentage beside them, and when the line does not fit that way either it is set in smaller type. A line
    /// that would need type under <see cref="NodeRowLineMinFontSize"/> is the short counts alone. The tooltip has the
    /// full counts.
    /// </summary>
    private static TextBlock BuildNodeRowLine(double actualRows, double expectedRows, IBrush brush)
    {
        var (actual, expected, percent) = PlanRowAccuracy.PrintActualOfExpected(actualRows, expectedRows);
        var (shortActual, shortActualValue) = CompactRowCount(actualRows, actual);
        var (shortExpected, shortExpectedValue) = CompactRowCount(expectedRows, expected);
        var suffix = percent == null ? "" : $" ({percent}%)";
        var full = $"{actual} of {expected}{suffix}";
        var counts = $"{shortActual} of {shortExpected}";
        var compact = percent == null
            || GivesPercent(shortActualValue, shortExpectedValue, actualRows / expectedRows * 100, percent)
                ? counts + suffix
                : null;

        var line = new TextBlock
        {
            FontSize = NodeRowLineFontSize,
            Foreground = brush,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        /* A plan can load before the viewer is in a window, and the text takes the window's font when it is, so the line
           is fitted now and again when it is attached. */
        void Fit() => (line.Text, line.FontSize) = FitNodeRowLine(full, compact, counts, text =>
        {
            line.FontSize = NodeRowLineFontSize;
            line.Text = text;
            line.Measure(Size.Infinity);
            return line.DesiredSize.Width;
        });
        Fit();
        line.AttachedToVisualTree += (_, _) => Fit();
        return line;
    }

    /// <summary>
    /// Whether short counts can stand beside the percentage: they give the same whole percentage, or, from 1,000% on,
    /// where three digits of a count cannot give every digit of it, one within a hundredth of it.
    /// </summary>
    private static bool GivesPercent(double shownActual, double shownExpected, double exactPercent, string percent)
    {
        var shown = shownActual / shownExpected * 100;
        return shown.ToString("N0") == percent
            || (exactPercent >= 1000 && Math.Abs(shown - exactPercent) <= exactPercent / 100);
    }

    /// <summary>
    /// The text of the row line and its size. <paramref name="widthOf"/> gives the width of a text at
    /// <see cref="NodeRowLineFontSize"/>.
    /// </summary>
    internal static (string Text, double FontSize) FitNodeRowLine(
        string full, string? compact, string counts, Func<string, double> widthOf)
    {
        /* The size at which a text fits the box. */
        double SizeFor(string text)
        {
            var width = widthOf(text);
            return width <= NodeTextRoom
                ? NodeRowLineFontSize
                : Math.Floor(NodeRowLineFontSize * NodeTextRoom / width * 10) / 10;
        }

        var size = SizeFor(full);
        if (size >= NodeRowLineFontSize)
            return (full, size);

        if (compact != null && SizeFor(compact) is var compactSize && compactSize >= NodeRowLineMinFontSize)
            return (compact, compactSize);

        return size >= NodeRowLineMinFontSize ? (full, size) : (counts, SizeFor(counts));
    }

    /// <summary>
    /// A row count in few characters, "681", "12.3K", "7.39M" or "2.15B", and the number those characters say. Under 100
    /// the printed text stays, since its decimals are what make it agree with the percentage, and under 10,000 a suffix
    /// would save nothing.
    /// </summary>
    private static (string Text, double Value) CompactRowCount(double value, string printed)
    {
        static double Read(string text) => double.Parse(text, NumberStyles.Number, CultureInfo.CurrentCulture);

        if (value < 100)
            return (printed, Read(printed));
        if (value < 10_000)
        {
            var whole = value.ToString("N0");
            return (whole, Read(whole));
        }

        ReadOnlySpan<char> units = "KMBT";
        var scaled = value / 1000;
        var multiplier = 1000.0;
        var unit = 0;
        // 999.5 and up rounds to 1,000, which is one of the next unit.
        while (scaled >= 999.5 && unit < units.Length - 1)
        {
            scaled /= 1000;
            multiplier *= 1000;
            unit++;
        }

        var format = scaled >= 100 ? "N0" : scaled >= 10 ? "0.#" : "0.##";
        var digits = scaled.ToString(format);
        return (digits + units[unit], Read(digits) * multiplier);
    }

    private void RenderEdges(PlanNode node, double divergenceLimit)
    {
        foreach (var child in node.Children)
        {
            var path = CreateElbowConnector(node, child, divergenceLimit);
            PlanCanvas.Children.Add(path);

            RenderEdges(child, divergenceLimit);
        }
    }

    /// <summary>
    /// Returns a color brush for a link based on the accuracy ratio of the child node.
    /// Only applies to actual plans; estimated plans use the default edge brush.
    /// </summary>
    private static IBrush GetLinkColorBrush(PlanNode child, double divergenceLimit)
    {
        if (!child.HasActualStats)
            return EdgeBrush;

        divergenceLimit = Math.Max(2.0, divergenceLimit);
        // #594: same per-execution-vs-total comparison as the node label, via the shared helper.
        var accuracyRatio = RowEstimateHelper.GetRowAccuracyRatio(child);

        // Within the neutral band — keep default color
        if (accuracyRatio >= 1.0 / divergenceLimit && accuracyRatio <= divergenceLimit)
            return EdgeBrush;

        // Underestimated bands (accuracyRatio > 1 means more actual rows than estimated)
        if (accuracyRatio > divergenceLimit)
        {
            if (accuracyRatio >= divergenceLimit * 100)
                return LinkFluoRedBrush;
            if (accuracyRatio >= divergenceLimit * 10)
                return LinkFluoOrangeBrush;
            return LinkLightOrangeBrush;
        }

        // Overestimated bands (accuracyRatio < 1 means fewer actual rows than estimated)
        if (accuracyRatio < 1.0 / (divergenceLimit * 100))
            return LinkFluoBlueBrush;
        if (accuracyRatio < 1.0 / (divergenceLimit * 10))
            return LinkLightBlueBrush;
        return LinkBlueBrush;
    }

    private AvaloniaPath CreateElbowConnector(PlanNode parent, PlanNode child, double divergenceLimit)
    {
        var parentRight = parent.X + PlanLayoutEngine.NodeWidth;
        var parentCenterY = parent.Y + PlanLayoutEngine.GetNodeHeight(parent) / 2;
        var childLeft = child.X;
        var childCenterY = child.Y + PlanLayoutEngine.GetNodeHeight(child) / 2;

        // Arrow thickness based on row estimate (logarithmic)
        var rows = child.HasActualStats ? child.ActualRows : child.EstimateRows;
        var thickness = Math.Max(2, Math.Min(Math.Floor(Math.Log(Math.Max(1, rows))), 12));

        var midX = (parentRight + childLeft) / 2;

        var geometry = new PathGeometry();
        var figure = new PathFigure
        {
            StartPoint = new Point(parentRight, parentCenterY),
            IsClosed = false
        };
        figure.Segments!.Add(new LineSegment { Point = new Point(midX, parentCenterY) });
        figure.Segments.Add(new LineSegment { Point = new Point(midX, childCenterY) });
        figure.Segments.Add(new LineSegment { Point = new Point(childLeft, childCenterY) });
        geometry.Figures!.Add(figure);

        var linkBrush = GetLinkColorBrush(child, divergenceLimit);

        var path = new AvaloniaPath
        {
            Data = geometry,
            Stroke = linkBrush,
            StrokeThickness = thickness,
            StrokeJoin = PenLineJoin.Round
        };
        ToolTip.SetTip(path, BuildEdgeTooltipContent(child));
        return path;
    }

    private object BuildEdgeTooltipContent(PlanNode child)
    {
        var panel = new StackPanel { MinWidth = 240 };

        void AddRow(string label, string value)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            var lbl = new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)),
                FontSize = 12,
                Margin = new Thickness(0, 1, 12, 1)
            };
            var val = new TextBlock
            {
                Text = value,
                Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                Margin = new Thickness(0, 1, 0, 1)
            };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(val, 1);
            row.Children.Add(lbl);
            row.Children.Add(val);
            panel.Children.Add(row);
        }

        if (child.HasActualStats)
            AddRow("Actual Number of Rows for All Executions",
                RowEstimateHelper.DidNotRun(child) ? PlanRowAccuracy.DidNotRunText : $"{child.ActualRows:N0}");

        AddRow("Estimated Number of Rows Per Execution", MetricFormatter.FormatEstimatedRows(child.EstimateRows));

        var estimatedRowsAllExec = RowEstimateHelper.GetEstimatedRowsAllExecutions(child);
        AddRow("Estimated Number of Rows for All Executions", MetricFormatter.FormatEstimatedRows(estimatedRowsAllExec));

        if (child.EstimatedRowSize > 0)
        {
            AddRow("Estimated Row Size", FormatBytes(child.EstimatedRowSize));
            var dataSize = estimatedRowsAllExec * child.EstimatedRowSize;
            AddRow("Estimated Data Size", FormatBytes(dataSize));
        }

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x5A)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6),
            CornerRadius = new CornerRadius(4),
            Child = panel
        };
    }

    internal static string FormatBytes(double bytes)
    {
        // Each limit is where the number, rounded as it prints, reaches 1,024 of its unit.
        if (bytes < 1023.5) return $"{bytes:N0} B";
        if (bytes < 1023.5 * 1024) return $"{bytes / 1024:N0} KB";
        if (bytes < 1023.5 * 1024 * 1024) return $"{bytes / (1024 * 1024):N0} MB";
        return $"{bytes / (1024L * 1024 * 1024):N1} GB";
    }

    private static string FormatBenefitPercent(double pct) =>
        pct >= 100 ? $"{pct:N0}" : $"{pct:N1}";

    /// <summary>
    /// How an operator is named in the aggregated warning index (#440) — enough to recognise it
    /// before clicking, matching what the operator's own panel puts in its header.
    /// </summary>
    private static string OperatorOriginLabel(PlanNode node) =>
        string.IsNullOrEmpty(node.FullObjectName)
            ? $"Node {node.NodeId}: {node.PhysicalOp}"
            : $"Node {node.NodeId}: {node.PhysicalOp} on {node.FullObjectName}";

    /// <summary>
    /// Turns a warning header into a link to the operator it came from (#440).
    ///
    /// <para>Only when the warning actually knows. Findings with no operator origin — "High Compile
    /// CPU" happened before a row was read — are left as plain text rather than given a link that
    /// goes somewhere arbitrary, because a reader would believe it.</para>
    ///
    /// <para>Where a warning came from several operators, the first is the navigation target and the
    /// rest are named in the tooltip, so the count is visible rather than silently dropped.</para>
    /// </summary>
    private void AttachOriginNavigation(TextBlock header, string headerText, List<int> originNodeIds)
    {
        if (originNodeIds.Count == 0)
            return;

        header.Text = headerText + "  \u2192";
        header.Cursor = new Cursor(StandardCursorType.Hand);
        /* Text with no background only hit-tests the pixels its glyphs drew, so both the hand
           cursor and the click below would die in the gaps between words. This is a navigation
           target; it needs the whole line to be clickable. */
        header.Background = Brushes.Transparent;
        ToolTip.SetTip(header, originNodeIds.Count == 1
            ? $"Go to operator (Node {originNodeIds[0]})"
            : $"Go to Node {originNodeIds[0]}, also from {string.Join(", ", originNodeIds.Skip(1).Select(id => "Node " + id))}");

        header.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed)
                return;

            if (TryNavigateToNode(originNodeIds[0]))
                e.Handled = true;
        };
    }

    /// <summary>
    /// #436: marks the warnings SQL Server itself wrote into the plan, so they are not read as one of
    /// our inferences. Only the engine's are tagged — they are the minority, and a badge on every
    /// warning would carry no information.
    /// </summary>
    private static string WarningSourceTag(PlanWarning warning) =>
        warning.Source == PlanWarningSource.SqlServer ? " [SQL Server]" : "";

    private static string SuppressedWarningTag(PlanWarning warning) =>
        !warning.IsSuppressed ? ""
        : string.IsNullOrWhiteSpace(warning.SuppressionReason) ? " [suppressed]"
        : $" [suppressed: {warning.SuppressionReason}]";

    private static bool HasSpillInPlanTree(PlanNode node)
    {
        foreach (var w in node.Warnings)
            // "Sort Spill", "Hash Spill", "Exchange Spill", "Spill to TempDb" and "Spill Occurred";
            // the same test the HTML export uses.
            if (w.WarningType.Contains("Spill", StringComparison.Ordinal)) return true;
        foreach (var child in node.Children)
            if (HasSpillInPlanTree(child)) return true;
        return false;
    }

    private static void CollectWarnings(PlanNode node, List<PlanWarning> warnings)
    {
        warnings.AddRange(node.Warnings);
        foreach (var child in node.Children)
            CollectWarnings(child, warnings);
    }

    private IBrush FindBrushResource(string key)
    {
        if (this.TryFindResource(key, out var resource) && resource is IBrush brush)
            return brush;

        // Fallback brushes in case resources are not found
        return key switch
        {
            "BackgroundLightBrush" => new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2E)),
            "BorderBrush" => new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x45)),
            "ForegroundBrush" => new SolidColorBrush(Color.FromRgb(0xE4, 0xE6, 0xEB)),
            "ForegroundMutedBrush" => new SolidColorBrush(Color.FromRgb(0xB0, 0xB6, 0xC0)),
            "AccentBrush" => new SolidColorBrush(Color.FromRgb(0x2E, 0xAE, 0xF1)),
            "ErrorBrush" => new SolidColorBrush(Color.FromRgb(0xE5, 0x73, 0x73)),
            "WarningBrush" => new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x47)),
            "SuccessBrush" => new SolidColorBrush(Color.FromRgb(0x58, 0xB3, 0x68)),
            "InsightServerBrush" => new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xFF)),
            "InsightIndexBrush" => new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x47)),
            "InsightParamsBrush" => new SolidColorBrush(Color.FromRgb(0x7B, 0xCF, 0x7B)),
            "InsightWaitsBrush" => new SolidColorBrush(Color.FromRgb(0x4F, 0xA3, 0xFF)),
            _ => Brushes.White
        };
    }

    /// <summary>
    /// The token brush a warning of this severity is drawn in, everywhere one is drawn: the
    /// properties panel, the node tooltips and the plan-level warning list.
    /// </summary>
    private IBrush WarningSeverityBrush(PlanWarningSeverity severity) => FindBrushResource(
        severity == PlanWarningSeverity.Critical ? "ErrorBrush"
        : severity == PlanWarningSeverity.Warning ? "WarningBrush"
        : "AccentBrush");

    /// <summary>
    /// Mutes the header of a Plan Insights card that is shown with nothing to report, so it does not shout in the
    /// card's colour.
    /// </summary>
    private static void SetInsightQuiet(TextBlock header, bool isQuiet) => header.Classes.Set("empty", isQuiet);
}
