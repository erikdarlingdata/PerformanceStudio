using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.Core.Output;

namespace PlanViewer.App.Services;

/// <summary>
/// Creates and shows the Human Advice and Robot Advice popup window.
/// Shared between MainWindow (file mode) and QuerySessionControl (query mode).
/// </summary>
internal static class AdviceWindowHelper
{
    private const string WindowClass = "advice";
    private const string ClosedNoteText = "The plan for this advice is closed.";

    /// <summary>
    /// Hands the Advice windows that <paramref name="from"/> owns to <paramref name="to"/>, so that
    /// they outlive <paramref name="from"/>. A window cannot change owner while it is shown.
    /// </summary>
    public static void MoveAdviceWindows(Window from, Window to)
    {
        foreach (var advice in from.OwnedWindows.Where(w => w.Classes.Contains(WindowClass)).ToList())
        {
            try
            {
                advice.Hide();
                advice.ShowActivated = false;
                advice.Show(to);
            }
            catch (Exception ex)
            {
                // Left hidden it would be out of reach. The others still have to move.
                CrashLogger.Write("AdviceWindowHelper.MoveAdviceWindows", ex);
                advice.Close();
            }
        }
    }

    public static void Show(
        Window owner,
        string title,
        string content,
        AnalysisResult? analysis = null,
        PlanViewerControl? sourceViewer = null)
    {
        // No font size of its own: it takes the window's, which is the app's.
        var closedNote = new TextBlock
        {
            Text = ClosedNoteText,
            Margin = new Avalonia.Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        AutomationProperties.SetName(closedNote, ClosedNoteText);
        AutomationProperties.SetLiveSetting(closedNote, AutomationLiveSetting.Polite);

        /* A link needs the analysis to name its statement: without it (the robot JSON) a "Node N"
           would be a bare number, and operator ids restart in every statement.

           The plan is held weakly: this window can stay open long after the plan's tab is closed.
           No lambda here may capture sourceViewer itself. */
        var plan = sourceViewer != null && analysis != null
            ? new WeakReference<PlanViewerControl>(sourceViewer)
            : null;
        StackPanel? styledContent = null;

        // The text stays worth reading after the plan is closed, so the window says why nothing moves.
        void SayPlanIsClosed()
        {
            AdviceContentBuilder.RetireNodeLinks(styledContent!);

            // A link followed on a closed plan has said it before ClosedForGood does.
            if (closedNote.IsVisible)
                return;

            closedNote.IsVisible = true;
            try
            {
                // A screen reader is told of a live region by a name change, not by its showing.
                ControlAutomationPeer.CreatePeerForElement(closedNote)
                    .RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, null, ClosedNoteText);
            }
            catch (Exception ex)
            {
                // This runs while the plan's tab closes, and the close has to go on.
                CrashLogger.Write("AdviceWindowHelper.SayPlanIsClosed", ex);
            }
        }

        Action<AdviceNodeLink>? onNodeClick = plan == null
            ? null
            : link =>
            {
                if (plan.TryGetTarget(out var viewer) && viewer.IsInOpenWindow)
                    viewer.NavigateToNode(link.StatementIndex, link.NodeId);
                else
                    SayPlanIsClosed();
            };
        styledContent = AdviceContentBuilder.Build(content, analysis, onNodeClick);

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
        // A line of its own above the buttons, so that they stay where they are when it shows.
        DockPanel.SetDock(closedNote, Dock.Bottom);
        panel.Children.Add(closedNote);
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

        window.Classes.Add(WindowClass);

        if (plan != null)
        {
            sourceViewer!.ClosedForGood += SayPlanIsClosed;

            // An open plan must not go on holding an Advice window that was closed.
            window.Closed += (_, _) =>
            {
                if (plan.TryGetTarget(out var viewer))
                    viewer.ClosedForGood -= SayPlanIsClosed;
            };
        }

        /* The Copy menu that a right-click on the text opens does not take the focus, so Escape
           would go past it to the Close button. Escape closes the menu first. */
        window.AddHandler(InputElement.KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Escape)
                return;

            var menu = styledContent.GetLogicalDescendants().OfType<Control>()
                .Select(control => control.ContextFlyout)
                .FirstOrDefault(flyout => flyout is { IsOpen: true });
            if (menu == null)
                return;

            menu.Hide();
            args.Handled = true;
        }, RoutingStrategies.Tunnel);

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

            var said = await ClipboardHelper.TrySetTextAsync(window, content)
                ? "Copied!"
                : "Clipboard busy - try again";
            copyBtn.Content = said;
            ScreenReader.Say(copyBtn, said);

            await Task.Delay(1500);

            if (generation == copyGeneration)
            {
                copyBtn.Content = "Copy to Clipboard";
                ScreenReader.Restore(copyBtn);
            }
        };

        closeBtn.Click += (_, _) => window.Close();

        window.Show(owner);
    }
}
