using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PlanViewer.App;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #744: typing "sys.objects" with the keyword list open (SYSDATETIME on top) committed the
/// highlighted keyword at the ".", giving "SYSDATETIME.objects". A "." starts a qualifier, so it
/// closes the list and leaves the typed text alone.
/// </summary>
public class EditorCompletionDotTests
{
    [Fact]
    public void ADotClosesTheKeywordListWithoutCommittingIt()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.Show();
            window.NewQuery_Click(window, new RoutedEventArgs());
            var session = window.FindControl<TabControl>("MainTabControl")!.Items
                .OfType<TabItem>()
                .Select(tab => tab.Content)
                .OfType<QuerySessionControl>()
                .Last();

            // The editor already holds what the user typed; the list opens on its last letter.
            session.QueryEditor.Text = "sys";
            session.QueryEditor.CaretOffset = 3;
            session.OnTextEntered(session, new TextInputEventArgs { Text = "s" });
            Assert.True(session.IsCompletionOpen, "the keyword list should be open on 'sys'");

            session.OnTextEntering(session, new TextInputEventArgs { Text = "." });

            Assert.False(session.IsCompletionOpen, "a dot dismisses the list");
            Assert.Equal("sys", session.QueryEditor.Text);
        });
    }
}
