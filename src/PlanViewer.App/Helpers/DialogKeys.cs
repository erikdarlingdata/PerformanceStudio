using Avalonia.Controls;
using Avalonia.Input;

namespace PlanViewer.App.Helpers;

internal static class DialogKeys
{
    /// <summary>For a message window with no buttons: Enter and Escape close it.</summary>
    public static void CloseOnEnterOrEscape(Window dialog)
    {
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            dialog.Close();
        };
    }
}
