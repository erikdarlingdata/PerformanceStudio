using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using PlanViewer.App.Controls;
using PlanViewer.Core.Output;

namespace PlanViewer.App.Services;

/// <summary>
/// Creates and shows the Advice for Humans / Robots popup window.
/// Shared between MainWindow (file mode) and QuerySessionControl (query mode).
/// </summary>
internal static class AdviceWindowHelper
{
    public static void Show(
        Window owner,
        string title,
        string content,
        AnalysisResult? analysis = null,
        PlanViewerControl? sourceViewer = null)
    {
        var closedNote = new TextBlock
        {
            Text = "The plan for this advice is closed.",
            FontSize = 12,
            Margin = new Avalonia.Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        /* A link needs the analysis to name its statement: without it (the robot JSON) a "Node N"
           would be a bare number, and operator ids restart in every statement. */
        Action<AdviceNodeLink>? onNodeClick = sourceViewer != null && analysis != null
            ? link =>
            {
                // The text stays worth reading after the plan is closed, so the window says why nothing moves.
                if (sourceViewer.IsInOpenWindow)
                    sourceViewer.NavigateToNode(link.StatementIndex, link.NodeId);
                else
                    closedNote.IsVisible = true;
            }
            : null;
        var styledContent = AdviceContentBuilder.Build(content, analysis, onNodeClick);

        var scrollViewer = new ScrollViewer
        {
            Content = styledContent,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };

        var buttonTheme = (Avalonia.Styling.ControlTheme)owner.FindResource("AppButton")!;

        var copyBtn = new Button
        {
            Content = "Copy to Clipboard",
            Height = 32,
            Padding = new Avalonia.Thickness(16, 0),
            FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Theme = buttonTheme
        };

        var closeBtn = new Button
        {
            Content = "Close",
            Height = 32,
            Padding = new Avalonia.Thickness(16, 0),
            FontSize = 12,
            Margin = new Avalonia.Thickness(8, 0, 0, 0),
            IsCancel = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Theme = buttonTheme
        };

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal
        };
        buttonPanel.Children.Add(copyBtn);
        buttonPanel.Children.Add(closeBtn);

        var buttonRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Avalonia.Thickness(0, 8, 0, 0)
        };
        Grid.SetColumn(buttonPanel, 1);
        buttonRow.Children.Add(closedNote);
        buttonRow.Children.Add(buttonPanel);

        // Wrap in LayoutTransformControl for Ctrl+Wheel font scaling
        var scaleTransform = new ScaleTransform(1, 1);
        var layoutTransform = new LayoutTransformControl
        {
            LayoutTransform = scaleTransform,
            Child = scrollViewer
        };

        var panel = new DockPanel { Margin = new Avalonia.Thickness(12) };
        DockPanel.SetDock(buttonRow, Dock.Bottom);
        panel.Children.Add(buttonRow);
        panel.Children.Add(layoutTransform);

        var window = new Window
        {
            Title = $"Performance Studio \u2014 {title}",
            Width = 700,
            Height = 600,
            MinWidth = 400,
            MinHeight = 300,
            Icon = owner.Icon,
            /* Resolved from the owner so the window follows the design tokens; the literals are
               the tokens' own values, kept only as lookup-miss insurance. */
            Background = owner.TryFindResource("BackgroundBrush", out var bg) && bg is IBrush b
                ? b : new SolidColorBrush(Color.Parse("#1A1D23")),
            Foreground = owner.TryFindResource("ForegroundBrush", out var fg) && fg is IBrush f
                ? f : new SolidColorBrush(Color.Parse("#E4E6EB")),
            Content = panel
        };

        // Ctrl+MouseWheel to increase/decrease font size
        double adviceZoom = 1.0;
        window.AddHandler(InputElement.PointerWheelChangedEvent, (_, args) =>
        {
            if (args.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                args.Handled = true;
                adviceZoom += args.Delta.Y > 0 ? 0.1 : -0.1;
                adviceZoom = Math.Max(0.5, Math.Min(3.0, adviceZoom));
                scaleTransform.ScaleX = adviceZoom;
                scaleTransform.ScaleY = adviceZoom;
            }
        }, RoutingStrategies.Tunnel);

        /* The generation counter stops a second click's "Copied!" being wiped by the first
           click's 1.5s timer - mirrored from ComparisonWindow, which fixed the race this
           handler originally shipped with. */
        var copyGeneration = 0;
        copyBtn.Click += async (_, _) =>
        {
            var generation = ++copyGeneration;

            copyBtn.Content = await ClipboardHelper.TrySetTextAsync(window, content)
                ? "Copied!"
                : "Clipboard busy - try again";

            await Task.Delay(1500);

            if (generation == copyGeneration)
                copyBtn.Content = "Copy to Clipboard";
        };

        closeBtn.Click += (_, _) => window.Close();

        window.Show(owner);
    }
}
