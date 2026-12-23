using Avalonia.Controls;

namespace PlanViewer.App.Dialogs;

internal static class DialogHeight
{
    /// <summary>
    /// Makes a small dialog as tall as its content, so that no empty strip is left under its
    /// buttons and a long message pushes them down instead of out of sight. The height it opens
    /// with is also the least it can be resized to.
    /// </summary>
    public static void FitContent(Window dialog)
    {
        dialog.SizeToContent = SizeToContent.Height;
        dialog.Opened += (_, _) => dialog.MinHeight = dialog.ClientSize.Height;
    }
}
