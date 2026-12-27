using Avalonia.Controls;

namespace PlanViewer.App.Dialogs;

internal static class DialogHeight
{
    /// <summary>
    /// Makes a small dialog as tall as its content, so that no empty strip is left under its
    /// buttons and a long message pushes them down instead of out of sight. The height it opens
    /// with is also the least it can be resized to.
    /// </summary>
    /// <param name="tallest">The most it opens with, for content that scrolls. It can be resized to more.</param>
    public static void FitContent(Window dialog, double tallest = double.PositiveInfinity)
    {
        dialog.SizeToContent = SizeToContent.Height;
        dialog.MaxHeight = tallest;
        dialog.Opened += (_, _) =>
        {
            var height = dialog.ClientSize.Height;
            dialog.MinHeight = height;
            if (double.IsPositiveInfinity(tallest)) return;
            // Its height is its own from here: without the limit it would grow to all of its content.
            dialog.SizeToContent = SizeToContent.Manual;
            dialog.Height = height;
            dialog.MaxHeight = double.PositiveInfinity;
        };
    }
}
