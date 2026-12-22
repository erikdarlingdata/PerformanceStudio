using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;

namespace PlanViewer.App.Helpers;

internal static class DialogKeys
{
    /// <summary>
    /// Fills a message window: <paramref name="message"/>, which scrolls when it is longer than the
    /// window, over an OK button that has the focus. Enter and Escape press it.
    /// </summary>
    /// <param name="owner">Where the app's button theme is looked up.</param>
    public static void SetMessage(Window dialog, Control owner, Control message)
    {
        var ok = new Button
        {
            Content = "OK",
            Width = 80,
            Height = 32,
            IsDefault = true,
            IsCancel = true,
            Margin = new Thickness(0, 10, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Theme = (ControlTheme)owner.FindResource("AppButton")!
        };
        ok.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => ok.Focus();

        DockPanel.SetDock(ok, Dock.Bottom);
        dialog.Content = new DockPanel
        {
            Margin = new Thickness(20),
            Children = { ok, new ScrollViewer { Content = message } }
        };
    }
}
