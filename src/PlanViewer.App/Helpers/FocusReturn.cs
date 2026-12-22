using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App.Controls;

namespace PlanViewer.App.Helpers;

/// <summary>
/// Gives a window its focus back when a menu or a dialog has gone and left it nowhere (#952). The
/// keys are heard where the focus is, so until then they do nothing.
///
/// <para>Two things leave it like that. Escape and a click on the menu bar leave the focus on the
/// bar once the menu is closed. And Avalonia clears the keyboard focus when it closes a dialog that
/// had nothing focused of its own, such as one dismissed with Escape as soon as it opened. On
/// Windows the owner is activated, and has restored its focus, before that happens.</para>
/// </summary>
internal static class FocusReturn
{
    /// <param name="window">The window to look after.</param>
    /// <param name="shown">What the window has in front, for when what had the focus is gone.</param>
    /// <param name="menu">The window's menu bar. The focus does not stay on it once it is closed.</param>
    public static void Attach(Window window, Func<Control?> shown, Menu? menu = null)
    {
        // Weak: a closed tab's plan is not to be kept alive for having once had the focus.
        var last = new WeakReference<Control?>(null);

        bool OnTheMenu(Control control) =>
            menu != null && (ReferenceEquals(control, menu) || menu.IsLogicalAncestorOf(control));

        window.AddHandler(InputElement.GotFocusEvent, (_, e) =>
        {
            // A popup is a top level of its own, and what is in one goes with it.
            if (e.Source is Control control
                && !ReferenceEquals(control, window)
                && !OnTheMenu(control)
                && ReferenceEquals(TopLevel.GetTopLevel(control), window))
                last.SetTarget(control);
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        bool Stranded() =>
            window.FocusManager?.GetFocusedElement() is Control focused && OnTheMenu(focused)
                ? menu is { IsOpen: false }
                : IsNowhere(window);

        void GiveBack()
        {
            if (!window.IsActive || DialogUp(window) || !Stranded())
                return;

            if (last.TryGetTarget(out var had)
                && had is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Focusable: true }
                && ReferenceEquals(TopLevel.GetTopLevel(had), window))
                had.Focus();
            else if (shown() is { } content)
                FocusContent(content);
        }

        /* Posted, and behind layout: a dialog is still closing when its owner is activated, and a
           menu command that moves the focus has to have moved it. */
        void Later() => Dispatcher.UIThread.Post(GiveBack, DispatcherPriority.Input);

        window.Activated += (_, _) => Later();

        if (menu != null)
        {
            menu.Closed += (_, e) =>
            {
                if (ReferenceEquals(e.Source, menu))
                    Later();
            };

            /* Tab walks the bar as well, and Avalonia selects each header it lands on. Nothing
               unselects the last one when the focus goes on, so it stayed highlighted. An open
               menu, or an arrow key along the bar, keeps the focus on it. */
            menu.AddHandler(InputElement.LostFocusEvent, (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!menu.IsOpen
                    && !(window.FocusManager?.GetFocusedElement() is Control focused && OnTheMenu(focused)))
                    menu.SelectedIndex = -1;
            }, DispatcherPriority.Input), RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    /// <summary>
    /// Gives a window's content the focus once the window is open. A new window has nothing
    /// focused, and what it was opened from may still have the keyboard, so its keys do nothing
    /// until something in it is clicked.
    /// </summary>
    public static void TakeOnOpen(Window window, Control content)
    {
        // Posted last: the session a tab was taken from first gives the focus to what it shows next.
        window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(TopLevel.GetTopLevel(content), window) && !content.IsKeyboardFocusWithin)
                FocusContent(content);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Whether a dialog of the window's is up. It has the keyboard, whatever it has focused, even
    /// when the window says it is active: a plan sent to a running app activates the window behind
    /// its dialog. The advice, comparison and schema windows are owned as well, but stay open
    /// beside it.
    /// </summary>
    internal static bool DialogUp(Window window) => window.OwnedWindows.Any(owned => owned.IsDialog);

    /// <summary>Whether no key press would reach anything in the window that has the focus.</summary>
    internal static bool IsNowhere(Window window)
    {
        if (window.FocusManager?.GetFocusedElement() is not Visual focused || ReferenceEquals(focused, window))
            return true;

        /* Another window counts too: an activated window gives the focus back to what last had it
           there, which may since have moved to a window of its own. A popup is no Window. */
        var home = TopLevel.GetTopLevel(focused);
        return home == null
            || (ReferenceEquals(home, window) ? !focused.IsEffectivelyVisible : home is Window);
    }

    /// <summary>Whether the user got to the selected tab's header with the keys, and may press the
    /// next arrow. The focus ring is what says it was not a click.</summary>
    internal static bool OnWalkedTab(Window window) =>
        window.FocusManager?.GetFocusedElement() is TabItem { IsSelected: true } tab
        && tab.Classes.Contains(":focus-visible");

    /// <summary>Gives the focus to what a tab holds: a query session, a plan, or anything else
    /// as a whole.</summary>
    internal static void FocusContent(Control content)
    {
        if (content is QuerySessionControl session)
            session.FocusShown();
        else
            FocusWhole((content as Panel)?.Children.OfType<PlanViewerControl>().FirstOrDefault() ?? content);
    }

    /// <summary>
    /// The whole of it, not a control inside: nothing is selected or scrolled. Code focus draws
    /// no focus ring, and Tab does not stop here.
    /// </summary>
    internal static void FocusWhole(Control shown)
    {
        if (!shown.Focusable)
        {
            shown.Focusable = true;
            KeyboardNavigation.SetIsTabStop(shown, false);
        }

        shown.Focus();
    }
}
