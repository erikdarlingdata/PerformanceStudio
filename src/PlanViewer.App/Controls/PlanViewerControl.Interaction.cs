using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class PlanViewerControl : UserControl
{
    private void Node_Click(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border border
            && e.GetCurrentPoint(border).Properties.IsLeftButtonPressed
            && _nodeBorderMap.TryGetValue(border, out var node))
        {
            SelectNode(border, node);
            e.Handled = true;
        }
    }

    private void SelectNode(Border border, PlanNode node)
    {
        // Deselect previous
        if (_selectedNodeBorder != null)
        {
            _selectedNodeBorder.BorderBrush = _selectedNodeOriginalBorder;
            _selectedNodeBorder.BorderThickness = _selectedNodeOriginalThickness;
        }

        // Select new
        _selectedNodeOriginalBorder = border.BorderBrush;
        _selectedNodeOriginalThickness = border.BorderThickness;
        _selectedNodeBorder = border;
        border.BorderBrush = SelectionBrush;
        border.BorderThickness = new Thickness(2);

        _selectedNode = node;
        ShowPropertiesPanel(node);
        UpdateMinimapSelection(node);
    }

    /// <summary>
    /// Selects the operator with <paramref name="nodeId"/> and scrolls it into view, so a warning
    /// can take you to where it came from (#440). Returns false when the plan has no such operator,
    /// which is what keeps a stale or wrong origin from silently scrolling somewhere arbitrary.
    /// </summary>
    private bool TryNavigateToNode(int nodeId)
    {
        foreach (var child in PlanCanvas.Children)
        {
            if (child is not Border border ||
                !_nodeBorderMap.TryGetValue(border, out var node) ||
                node.NodeId != nodeId)
            {
                continue;
            }

            SelectNode(border, node);
            ScrollToNodeAfterLayout(node);
            return true;
        }

        return false;
    }

    /// <summary>How many jumps to an operator have been asked for. Only the newest one scrolls.</summary>
    private int _jumpCount;

    /// <summary>
    /// Centres the operator in the viewport once layout has caught up. A jump usually opens the
    /// Properties panel first, which narrows the view, so a position worked out before that pass is
    /// off by half the panel. Node coordinates are unscaled layout positions, so they are multiplied
    /// by the zoom level to get canvas pixels.
    /// </summary>
    /// <param name="node">The operator to centre.</param>
    /// <param name="zoomFor">The zoom level the jump wants for a view of this width and height, or null to keep the zoom.</param>
    private void ScrollToNodeAfterLayout(PlanNode node, Func<double, double, double>? zoomFor = null)
    {
        var jump = ++_jumpCount;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // A newer jump wins. A node that is off the canvas belongs to a statement or a plan that is gone.
            if (jump != _jumpCount || !_nodeBorderMap.ContainsValue(node))
                return;

            PlanScrollViewer.UpdateLayout();
            var view = PlanScrollViewer.Viewport;
            if (view.Width <= 0 || view.Height <= 0)
                return;

            if (zoomFor != null)
            {
                SetZoom(zoomFor(view.Width, view.Height));
                PlanScrollViewer.UpdateLayout();
                view = PlanScrollViewer.Viewport;
            }

            var targetX = (node.X + PlanLayoutEngine.NodeWidth / 2) * _zoomLevel - view.Width / 2;
            var targetY = (node.Y + PlanLayoutEngine.GetNodeHeight(node) / 2) * _zoomLevel - view.Height / 2;
            var maxX = Math.Max(0, PlanScrollViewer.Extent.Width - view.Width);
            var maxY = Math.Max(0, PlanScrollViewer.Extent.Height - view.Height);

            PlanScrollViewer.Offset = new Vector(
                Math.Clamp(targetX, 0, maxX),
                Math.Clamp(targetY, 0, maxY));
            UpdateMinimapViewportBox();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private ContextMenu BuildNodeContextMenu(PlanNode node)
    {
        var menu = new ContextMenu();

        var propsItem = new MenuItem { Header = "Properties" };
        propsItem.Click += (_, _) =>
        {
            foreach (var child in PlanCanvas.Children)
            {
                if (child is Border b && _nodeBorderMap.TryGetValue(b, out var n) && n == node)
                {
                    SelectNode(b, node);
                    break;
                }
            }
        };
        menu.Items.Add(propsItem);

        menu.Items.Add(new Separator());

        var copyOpItem = new MenuItem { Header = "Copy Operator Name" };
        copyOpItem.Click += async (_, _) => await SetClipboardTextAsync(node.PhysicalOp);
        menu.Items.Add(copyOpItem);

        if (!string.IsNullOrEmpty(node.FullObjectName))
        {
            var copyObjItem = new MenuItem { Header = "Copy Object Name" };
            copyObjItem.Click += async (_, _) => await SetClipboardTextAsync(node.FullObjectName!);
            menu.Items.Add(copyObjItem);
        }

        if (!string.IsNullOrEmpty(node.Predicate))
        {
            var copyPredItem = new MenuItem { Header = "Copy Predicate" };
            copyPredItem.Click += async (_, _) => await SetClipboardTextAsync(node.Predicate!);
            menu.Items.Add(copyPredItem);
        }

        if (!string.IsNullOrEmpty(node.SeekPredicates))
        {
            var copySeekItem = new MenuItem { Header = "Copy Seek Predicate" };
            copySeekItem.Click += async (_, _) => await SetClipboardTextAsync(node.SeekPredicates!);
            menu.Items.Add(copySeekItem);
        }

        // Schema lookup items (Show Indexes, Show Table Definition)
        AddSchemaMenuItems(menu, node);

        return menu;
    }

    private ContextMenu BuildCanvasContextMenu()
    {
        var menu = new ContextMenu();

        // Zoom
        var zoomInItem = new MenuItem { Header = "Zoom In" };
        zoomInItem.Click += (_, _) => SetZoom(_zoomLevel + ZoomStep);
        menu.Items.Add(zoomInItem);

        var zoomOutItem = new MenuItem { Header = "Zoom Out" };
        zoomOutItem.Click += (_, _) => SetZoom(_zoomLevel - ZoomStep);
        menu.Items.Add(zoomOutItem);

        var fitItem = new MenuItem { Header = "Zoom to Fit" };
        fitItem.Click += ZoomFit_Click;
        menu.Items.Add(fitItem);

        menu.Items.Add(new Separator());

        // Advice
        var humanAdviceItem = new MenuItem { Header = "Human Advice" };
        humanAdviceItem.Click += (_, _) => HumanAdviceRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(humanAdviceItem);

        var robotAdviceItem = new MenuItem { Header = "Robot Advice" };
        robotAdviceItem.Click += (_, _) => RobotAdviceRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(robotAdviceItem);

        menu.Items.Add(new Separator());

        // Repro & Save
        var copyReproItem = new MenuItem { Header = "Copy Repro Script" };
        copyReproItem.Click += (_, _) => CopyReproRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(copyReproItem);

        var saveItem = new MenuItem { Header = "Save .sqlplan" };
        saveItem.Click += SavePlan_Click;
        menu.Items.Add(saveItem);

        return menu;
    }

    private System.Threading.Tasks.Task SetClipboardTextAsync(string text)
        => ClipboardHelper.TrySetTextAsync(this, text);

    private void ZoomIn_Click(object? sender, RoutedEventArgs e) => SetZoom(_zoomLevel + ZoomStep);

    private void ZoomOut_Click(object? sender, RoutedEventArgs e) => SetZoom(_zoomLevel - ZoomStep);

    private void ZoomFit_Click(object? sender, RoutedEventArgs e)
    {
        if (PlanCanvas.Width <= 0 || PlanCanvas.Height <= 0) return;

        var viewWidth = PlanScrollViewer.Bounds.Width;
        var viewHeight = PlanScrollViewer.Bounds.Height;
        if (viewWidth <= 0 || viewHeight <= 0) return;

        var fitZoom = Math.Min(viewWidth / PlanCanvas.Width, viewHeight / PlanCanvas.Height);
        SetZoom(Math.Min(fitZoom, 1.0));
        PlanScrollViewer.Offset = new Avalonia.Vector(0, 0);
    }

    private void SetZoom(double level)
    {
        _zoomLevel = Math.Max(MinZoom, Math.Min(MaxZoom, level));
        _zoomTransform.ScaleX = _zoomLevel;
        _zoomTransform.ScaleY = _zoomLevel;
        ZoomLevelText.Text = $"{Math.Round(_zoomLevel * 100, MidpointRounding.AwayFromZero)}%";
        UpdateMinimapViewportBox();
    }

    /// <summary>
    /// Sets the zoom level and adjusts the scroll offset so that the content point
    /// under <paramref name="viewportAnchor"/> stays fixed in the viewport.
    /// </summary>
    private void SetZoomAtPoint(double level, Point viewportAnchor)
    {
        var newZoom = Math.Max(MinZoom, Math.Min(MaxZoom, level));
        if (Math.Abs(newZoom - _zoomLevel) < 0.001)
            return;

        // Content point under the anchor at the current zoom level
        var contentX = (PlanScrollViewer.Offset.X + viewportAnchor.X) / _zoomLevel;
        var contentY = (PlanScrollViewer.Offset.Y + viewportAnchor.Y) / _zoomLevel;

        // Apply the new zoom
        SetZoom(newZoom);

        // Adjust offset so the same content point stays under the anchor
        var newOffsetX = Math.Max(0, contentX * _zoomLevel - viewportAnchor.X);
        var newOffsetY = Math.Max(0, contentY * _zoomLevel - viewportAnchor.Y);

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            PlanScrollViewer.Offset = new Vector(newOffsetX, newOffsetY);
            UpdateMinimapViewportBox();
        });
    }

    private void PlanScrollViewer_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            var newLevel = _zoomLevel + (e.Delta.Y > 0 ? ZoomStep : -ZoomStep);
            SetZoomAtPoint(newLevel, e.GetPosition(PlanScrollViewer));
        }
    }

    private void PlanScrollViewer_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Don't intercept scrollbar interactions
        if (IsScrollBarAtPoint(e))
            return;

        var point = e.GetCurrentPoint(PlanScrollViewer);
        var isMiddle = point.Properties.IsMiddleButtonPressed;
        var isLeft = point.Properties.IsLeftButtonPressed;

        // Middle mouse always pans; left-click pans only on empty canvas (not on nodes)
        if (isMiddle || (isLeft && !IsNodeAtPoint(e)))
        {
            // Handling the press keeps Avalonia from moving the focus itself. No focus ring for a pointer.
            Focus(NavigationMethod.Pointer);
            _isPanning = true;
            _panPointer = e.Pointer;
            _panStart = point.Position;
            _panStartOffsetX = PlanScrollViewer.Offset.X;
            _panStartOffsetY = PlanScrollViewer.Offset.Y;
            PlanScrollViewer.Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Pointer.Capture(PlanScrollViewer);
            e.Handled = true;
        }
    }

    private void PlanScrollViewer_PointerMoved(object? sender, PointerEventArgs e)
    {
        // A pan belongs to the pointer that started it: a mouse that moves while a pen drags is not part of it.
        if (!_isPanning || e.Pointer != _panPointer) return;

        /* The release can be missed, such as one outside the window, so a move with neither pan button down ends
           the pan. */
        var point = e.GetCurrentPoint(PlanScrollViewer);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed)
        {
            EndPan();
            e.Pointer.Capture(null);
            return;
        }

        var current = point.Position;
        var dx = current.X - _panStart.X;
        var dy = current.Y - _panStart.Y;

        var newX = Math.Max(0, _panStartOffsetX - dx);
        var newY = Math.Max(0, _panStartOffsetY - dy);

        // Defer offset change so the ScrollViewer doesn't overwrite it during layout
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            PlanScrollViewer.Offset = new Vector(newX, newY);
            UpdateMinimapViewportBox();
        });

        e.Handled = true;
    }

    private void PlanScrollViewer_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPanning || e.Pointer != _panPointer) return;
        EndPan();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void EndPan()
    {
        _isPanning = false;
        _panPointer = null;
        PlanScrollViewer.Cursor = Cursor.Default;
    }

    /// <summary>Check if the pointer event originated from a node Border.</summary>
    private bool IsNodeAtPoint(PointerPressedEventArgs e)
    {
        // Walk up the visual tree from the source to see if we hit a node border
        var source = e.Source as Control;
        while (source != null && source != PlanCanvas)
        {
            if (source is Border b && _nodeBorderMap.ContainsKey(b))
                return true;
            source = source.Parent as Control;
        }
        return false;
    }

    /// <summary>Check if the pointer event originated from a ScrollBar.</summary>
    private bool IsScrollBarAtPoint(PointerPressedEventArgs e)
    {
        var source = e.Source as Control;
        while (source != null && source != PlanScrollViewer)
        {
            if (source is ScrollBar)
                return true;
            source = source.Parent as Control;
        }
        return false;
    }

    /// <summary>
    /// A note about the plan's file, in the toolbar where a failed save reports. It stays until
    /// a statement is drawn again.
    /// </summary>
    internal void ShowFileNotice(string text, string detail)
    {
        CostText.Text = text;
        ToolTip.SetTip(CostText, detail);
    }

    /// <summary>What the save picker chose: a path, or only a stream when the storage has no local path.</summary>
    internal sealed record SaveTarget(string? LocalPath, Func<Task<Stream>> OpenWriteAsync);

    /// <summary>Asks where to save the plan, null for a cancel. Tests put an answer here.</summary>
    internal Func<IStorageProvider, FilePickerSaveOptions, Task<SaveTarget?>> PickSaveTarget { get; set; } =
        async (picker, options) => await picker.SaveFilePickerAsync(options) is { } file
            ? new SaveTarget(file.TryGetLocalPath(), file.OpenWriteAsync)
            : null;

    /// <summary>Writes the plan to a local file, on a thread of the pool. Tests can put their own here.</summary>
    internal Action<string, string> WritePlanFile { get; set; } = (path, xml) => AtomicFile.WriteAllText(path, xml);

    private async void SavePlan_Click(object? sender, RoutedEventArgs e)
    {
        // Taken at the click: the tab can load a newer plan while the picker is open.
        if (_currentPlan?.RawXml is not { Length: > 0 } xml) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var target = await PickSaveTarget(topLevel.StorageProvider, new FilePickerSaveOptions
        {
            Title = "Save Plan",
            DefaultExtension = "sqlplan",
            SuggestedFileName = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"plan_{DateTime.Now:yyyyMMdd_HHmmss}.sqlplan"),
            FileTypeChoices = new[]
            {
                new FilePickerFileType("SQL Plan Files") { Patterns = new[] { "*.sqlplan" } },
                new FilePickerFileType("XML Files") { Patterns = new[] { "*.xml" } },
                new FilePickerFileType("All Files") { Patterns = new[] { "*.*" } }
            }
        });

        if (target != null)
        {
            try
            {
                if (target.LocalPath is { } path)
                {
                    // A failed write leaves the file that was there as it was. A slow share must
                    // not freeze the window.
                    await Task.Run(() => WritePlanFile(path, xml));
                }
                else
                {
                    await using var stream = await target.OpenWriteAsync();
                    await using var writer = new StreamWriter(stream);
                    await writer.WriteAsync(xml);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SavePlan failed: {ex.Message}");
                /* #452's mirror, the sixth site (spotted during the review sweep): pre-cutting to
                   60 characters threw away exactly the part of an I/O error that says what to fix.
                   Full message out; the tooltip carries whatever the label clips. */
                CostText.Text = $"Save failed: {ex.Message}";
                ToolTip.SetTip(CostText, ex.Message);
            }
        }
    }
}
