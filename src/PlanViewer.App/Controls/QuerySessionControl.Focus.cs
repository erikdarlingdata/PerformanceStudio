using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using PlanViewer.App.Helpers;

namespace PlanViewer.App.Controls;

/* The session's keys are heard on the session, so they go dead when what held the focus leaves it
   and the focus falls to the window (#944). Whatever takes something away from under the user
   asks for the focus to be given to what is shown instead. */
public partial class QuerySessionControl : UserControl
{
    /// <summary>
    /// Gives the focus to what the session shows now, if the change just made left it nowhere.
    /// A focus the user has put somewhere is left there.
    /// </summary>
    /// <param name="held">Whether what the change took away had the focus. Without it the focus
    /// is only taken in the active window: a dialog may have nothing focused of its own.</param>
    private void RefocusAfter(bool held) =>
        // Posted: the content that is shown next is not in the tree until layout has run.
        Dispatcher.UIThread.Post(() => FocusShownContent(held), DispatcherPriority.Loaded);

    private void FocusShownContent(bool held)
    {
        // No top level means another tab of the window is in front.
        if (TopLevel.GetTopLevel(this) is not Window window
            || !(held || window.IsActive)
            || !FocusIsNowhere(window))
            return;

        FocusShown();
    }

    /// <summary>Gives the focus to what the session shows: the editor, or the whole of a tab or
    /// a view.</summary>
    private void FocusShown()
    {
        var shown = _surface switch
        {
            SessionSurface.Documents => SelectedDocument?.Content as Control,
            SessionSurface.Overview => OverviewHost.Content as Control,
            _ => null,
        };

        if (shown == null)
        {
            FocusEditor();
            return;
        }

        /* The whole of it, not a control inside: nothing is selected or scrolled. Code focus draws
           no focus ring, and Tab does not stop here. */
        if (!shown.Focusable)
        {
            shown.Focusable = true;
            KeyboardNavigation.SetIsTabStop(shown, false);
        }

        shown.Focus();
    }

    private static bool FocusIsNowhere(Window window)
    {
        if (window.FocusManager?.GetFocusedElement() is not Visual focused || ReferenceEquals(focused, window))
            return true;

        var home = TopLevel.GetTopLevel(focused);
        return home == null || (ReferenceEquals(home, window) && !focused.IsEffectivelyVisible);
    }

    /// <summary>Ends a run that has no plan to show, in its loading tab.</summary>
    private void EndInPanel(CaptureProgressPanel progress, Action end)
    {
        // The Cancel button goes with the run, and may be what has the focus.
        var held = progress.Root.IsKeyboardFocusWithin;
        end();
        RefocusAfter(held);
    }
}
