using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>What a screen reader is told about a copy, which is otherwise only on the screen
/// (#991).</summary>
public class ScreenReaderTests
{
    /// <summary>
    /// The names a live region takes. Avalonia's Windows backend speaks a control when its peer
    /// raises a name change and its live setting is not off, and this listens for the same two.
    /// </summary>
    internal static List<string> Heard(Control control)
    {
        var said = new List<string>();
        var peer = ControlAutomationPeer.CreatePeerForElement(control);
        peer.PropertyChanged += (_, e) =>
        {
            if (e.Property == AutomationElementIdentifiers.NameProperty
                && peer.GetLiveSetting() != AutomationLiveSetting.Off)
                said.Add(peer.GetName());
        };
        return said;
    }

    [Fact]
    public void CopyInTheAdviceWindowIsSaid()
    {
        HeadlessUi.Run(() =>
        {
            var owner = new Window();
            owner.Show();
            AdviceWindowHelper.Show(owner, "Advice for Humans", "text");
            Dispatcher.UIThread.RunJobs();
            var advice = owner.OwnedWindows.Single();
            var copy = advice.GetLogicalDescendants().OfType<Button>()
                .Single(button => button.Content as string == "Copy to Clipboard");
            var said = Heard(copy);

            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessUi.WaitUntil(() => said.Count > 0, "the copy was not said");

            Assert.Equal("Copied!", said[0]);
            // Waited for, so that no timer of this test is left to run in another.
            WaitForItsOwnName(copy);
            advice.Close();
            owner.Close();
        });
    }

    [Fact]
    public void CopyingTheMcpCommandIsSaidOnItsButton()
    {
        WithMcpCopy((window, copy, status) =>
        {
            var said = Heard(copy);

            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessUi.WaitUntil(() => said.Count > 0, "the copy was not said");

            Assert.StartsWith("Copied", said[0]);
            Assert.Equal(status.Text, said[0]);
            WaitForItsOwnName(copy);
        });
    }

    [Fact]
    public void AnMcpCopyThatFailsIsSaidToo()
    {
        WithMcpCopy((window, copy, status) =>
        {
            var said = Heard(copy);
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessUi.WaitUntil(() => said.Count == 1, "the copy was not said");

            window.CopyText = (_, _) => Task.FromResult(false);
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessUi.WaitUntil(() => said.Count == 2, "the failure was not said");

            Assert.StartsWith("Clipboard busy", said[1]);
            Assert.Equal(said[1], status.Text);
            // What a screen reader reads off the line is what the screen shows.
            Assert.Equal(status.Text, ControlAutomationPeer.CreatePeerForElement(status).GetName());
            WaitForItsOwnName(copy);
        });
    }

    /// <summary>Waits for a control that said something to stop being a live region with that for
    /// its name.</summary>
    private static void WaitForItsOwnName(Control control)
    {
        HeadlessUi.WaitUntil(() => AutomationProperties.GetName(control) == null, "the name did not come back");
        Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(control));
    }

    private static void WithMcpCopy(Action<SettingsWindow, Button, TextBlock> body) =>
        HeadlessUi.Run(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            window.Show();
            window.FindControl<ListBox>("SectionList")!.SelectedIndex = 3; // Integrations
            Dispatcher.UIThread.RunJobs();
            var copy = window.GetLogicalDescendants().OfType<Button>()
                .Single(button => button.Content as string == "Copy MCP command");
            var status = ((Panel)copy.Parent!).Children.OfType<TextBlock>().Single();

            body(window, copy, status);
            window.Close();
        });
}
