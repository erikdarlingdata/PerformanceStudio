using System;
using Avalonia.Controls;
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
            || FocusReturn.DialogUp(window)
            || !FocusReturn.IsNowhere(window))
            return;

        FocusShown();
    }

    /// <summary>
    /// The focus a session takes when it arrives on screen. Not in a window that is not active,
    /// where it would take the keys from the one that is (a plan in its own window can open a
    /// query tab here). Not from a dialog. Not from a user who is walking the window's tabs with
    /// the keys (#954).
    /// </summary>
    private void FocusAttached()
    {
        if (TopLevel.GetTopLevel(this) is Window { IsActive: true } window && !FocusReturn.DialogUp(window)
            && !FocusReturn.OnWalkedTab(window))
            FocusShown();
    }

    /// <summary>Gives the focus to what the session shows: the editor, or the whole of a tab or
    /// a view.</summary>
    internal void FocusShown()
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

        FocusReturn.FocusWhole(shown);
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
