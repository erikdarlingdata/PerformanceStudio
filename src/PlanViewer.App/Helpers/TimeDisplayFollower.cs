using System;
using Avalonia.Controls;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Helpers;

/// <summary>
/// Keeps a view's time labels in the current <see cref="TimeDisplayHelper.Current"/> mode.
/// </summary>
internal static class TimeDisplayFollower
{
    /// <summary>
    /// Calls <paramref name="redraw"/> when the mode changes while <paramref name="view"/> is in the
    /// visual tree, and when it comes back to the tree after a change it missed. The view listens to
    /// the static event only while it is in the tree. A tab switch takes a view out and puts it back,
    /// and a redraw then would cost the user their place, so nothing is redrawn without a change.
    /// </summary>
    public static void Follow(Control view, Action redraw)
    {
        var drawnAt = TimeDisplayHelper.Version;

        void CatchUp()
        {
            if (drawnAt == TimeDisplayHelper.Version)
                return;

            drawnAt = TimeDisplayHelper.Version;
            redraw();
        }

        view.AttachedToVisualTree += (_, _) =>
        {
            TimeDisplayHelper.CurrentChanged += CatchUp;
            CatchUp();
        };
        view.DetachedFromVisualTree += (_, _) => TimeDisplayHelper.CurrentChanged -= CatchUp;
    }
}
