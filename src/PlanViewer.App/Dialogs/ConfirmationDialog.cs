using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PlanViewer.App.Dialogs;

/// <summary>
/// Modal yes/no confirmation. Shared rather than per-control: this dialog gates
/// executing SQL against a live server, and it is reached from both the query
/// session and a loaded plan file. Two copies would be free to drift, which is
/// exactly how one of those two paths ended up with no confirmation at all.
/// </summary>
public static class ConfirmationDialog
{
    /// <summary>The title and the confirming button of the question both Run Repro buttons ask.</summary>
    public const string RunReproTitle = "Run Repro";

    public const string RunReproButton = "Run Query";

    /// <param name="confirmCaption">What the confirming button says. It names the act ("Replace",
    /// "Run Query"), so the button says what clicking it costs.</param>
    /// <param name="destructive">True when confirming throws something away, such as text in an
    /// editor or in a file. That button stays plain: it is not one to draw the eye to.</param>
    public static async Task<bool> ShowAsync(Window owner, string title, string message, string confirmCaption = "OK",
        bool destructive = false)
    {
        var result = false;

        var messageText = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = (IBrush)owner.FindResource("ForegroundBrush")!,
            Margin = new Avalonia.Thickness(0, 0, 0, 16)
        };

        var okBtn = new Button
        {
            Content = confirmCaption,
            Height = 32,
            // Min rather than fixed: "OK" renders the same, a longer caption ("Replace") isn't clipped.
            MinWidth = 80,
            Padding = new Avalonia.Thickness(16, 0),
            FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)owner.FindResource(destructive ? "AppButton" : "AppPrimaryButton")!
        };

        /* Escape is Cancel. No default button, and Cancel has the first focus: these confirmations
           run SQL or overwrite a file, so a stray Enter must cancel. */
        var cancelBtn = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Height = 32,
            MinWidth = 80,
            Padding = new Avalonia.Thickness(16, 0),
            FontSize = 12,
            Margin = new Avalonia.Thickness(8, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Theme = (Avalonia.Styling.ControlTheme)owner.FindResource("AppButton")!
        };

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttonPanel.Children.Add(okBtn);
        buttonPanel.Children.Add(cancelBtn);

        var content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Children = { messageText, buttonPanel }
        };

        var dialog = new Window
        {
            Title = title,
            Width = 460,
            // Grows with its message, so that the buttons stay in view.
            SizeToContent = SizeToContent.Height,
            MinWidth = 460,
            MinHeight = 260,
            Icon = owner.Icon,
            Background = (IBrush)owner.FindResource("BackgroundBrush")!,
            Foreground = (IBrush)owner.FindResource("ForegroundBrush")!,
            Content = content,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        okBtn.Click += (_, _) => { result = true; dialog.Close(); };
        cancelBtn.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => cancelBtn.Focus();

        await dialog.ShowDialog(owner);
        return result;
    }
}
