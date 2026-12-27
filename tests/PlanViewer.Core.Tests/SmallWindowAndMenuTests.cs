using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>Save Query's state, the connection dialog's empty status line and the plan tab's row at
/// the smallest window width (#944).</summary>
public class SmallWindowAndMenuTests
{
    [Fact]
    public void SaveQueryIsOfferedOnlyWithAQueryTabInFront()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                window.Show();
                var tabs = window.FindControl<TabControl>("MainTabControl")!;
                MenuItem Item(string header) => window.GetLogicalDescendants().OfType<MenuItem>()
                    .Single(item => item.Header as string == header);
                var save = Item("_Save Query");
                var saveAs = Item("Save Query _As...");
                // Start from no tab, whatever the window restored.
                tabs.Items.Clear();
                Assert.False(save.IsEnabled, "no tab is open");
                Assert.False(saveAs.IsEnabled, "no tab is open");

                window.NewQuery_Click(window, new RoutedEventArgs());
                Assert.True(save.IsEnabled, "a query tab is in front");
                Assert.True(saveAs.IsEnabled, "a query tab is in front");
                var query = tabs.SelectedItem;

                window.LoadPlanFile(PlanPath());
                Assert.False(save.IsEnabled, "a plan tab is in front");
                Assert.False(saveAs.IsEnabled, "a plan tab is in front");

                tabs.SelectedItem = query;
                Assert.True(save.IsEnabled, "back on the query tab");
                Assert.True(saveAs.IsEnabled, "back on the query tab");

                tabs.Items.Remove(query);
                Assert.False(save.IsEnabled, "the query tab is gone and a plan tab is in front");
                Assert.False(saveAs.IsEnabled, "the query tab is gone and a plan tab is in front");

                tabs.Items.Clear();
                Assert.False(save.IsEnabled, "no tab is left");
                Assert.False(saveAs.IsEnabled, "no tab is left");
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    [Fact]
    public void TabPassesTheEmptyStatusLineOfTheConnectionDialog()
    {
        HeadlessUi.Run(() =>
        {
            var dialog = new ConnectionDialog(new InMemoryCredentialService(), new ConnectionStore());
            try
            {
                dialog.Show();
                Dispatcher.UIThread.RunJobs();
                var status = dialog.FindControl<SelectableTextBlock>("StatusText")!;

                Assert.DoesNotContain(status, TabStops(dialog));

                status.Text = "Connected (3 databases)";
                Dispatcher.UIThread.RunJobs();

                Assert.Contains(status, TabStops(dialog));
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void ThePlanTabsFirstRowPutsWhatDoesNotFitInAMenu()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow { Width = 1400, Height = 800 };
            try
            {
                window.Show();
                window.LoadPlanFile(PlanPath());
                Settle(window);

                var content = (DockPanel)((TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!).Content!;
                var row = content.Children.First(child => child is not PlanViewerControl);
                var buttons = Commands.Select(label => CommandButton(row, label)).ToList();
                var wide = buttons.Select(b => Left(b, window)).ToList();
                Assert.All(buttons, b => Assert.True(b.IsVisible));
                Assert.Empty(MenuItems(row));

                // Narrower than a user can make it: headless text is wide, and this puts Compare
                // and Copy Repro in the menu whatever the exact widths are.
                window.MinWidth = 0;
                window.Width = 400;
                Settle(window);

                var menu = MenuItems(row);
                Assert.Contains(menu, item => item.Header as string == "Query Store");
                foreach (var (label, button) in Commands.Zip(buttons))
                {
                    if (button.IsVisible)
                    {
                        var right = Left(button, window) + button.Bounds.Width;
                        Assert.True(right <= window.Bounds.Width, $"{label} ends at {right} of {window.Bounds.Width}");
                        Assert.DoesNotContain(menu, item => item.Header as string == label);
                    }
                    else
                    {
                        var item = Assert.Single(menu, item => item.Header as string == label);
                        Assert.Equal(button.IsEnabled, item.IsEnabled);
                    }
                }

                // One plan is open, so Compare is off, and it is in the menu at this width.
                var compare = buttons[2];
                Assert.False(compare.IsVisible);
                Assert.False(compare.IsEnabled);
                Assert.False(Assert.Single(menu, item => item.Header as string == "Compare Plans").IsEnabled);
                var first = ((TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!);
                window.LoadPlanFile(PlanPath("key_lookup_plan.sqlplan"));
                window.FindControl<TabControl>("MainTabControl")!.SelectedItem = first;
                Settle(window);
                Assert.True(compare.IsEnabled);
                Assert.False(compare.IsVisible);
                Assert.True(Assert.Single(MenuItems(row), item => item.Header as string == "Compare Plans").IsEnabled);

                // The menu reads like the row.
                Assert.Equal(Commands.Where((_, i) => !buttons[i].IsVisible),
                    MenuItems(row).Select(item => item.Header as string));

                window.Width = 1400;
                Settle(window);
                Assert.Empty(MenuItems(row));
                Assert.Equal(wide, buttons.Select(b => Left(b, window)).ToList());

                window.Width = 400;
                Settle(window);

                // Copy Repro from the menu says so, where it can be seen once the menu is gone.
                Assert.False(buttons[3].IsVisible);
                var said = row.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.Popup>()
                    .Single(popup => popup.Child is Border { Child: TextBlock });
                Assert.False(said.IsOpen);
                // The word stays for as long as the test looks: no real timer to race.
                var shown = new TaskCompletionSource();
                window.CopiedShown = () => shown.Task;
                var chevron = (Button)said.PlacementTarget!;
                var heard = ScreenReaderTests.Heard(chevron);
                MenuItems(row).Single(item => item.Header as string == "Copy Repro")
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                HeadlessUi.WaitUntil(() => said.IsOpen, "the copy did not say so");
                Assert.Equal("Copied!", ((TextBlock)((Border)said.Child!).Child!).Text);
                Assert.Equal(["Copied!"], heard);

                shown.SetResult();
                Dispatcher.UIThread.RunJobs();
                Assert.False(said.IsOpen);
                Assert.Equal("More commands", ControlAutomationPeer.CreatePeerForElement(chevron).GetName());
                Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(chevron));

                // With the button on the row, it says the word itself.
                window.Width = 1400;
                Settle(window);
                shown = new TaskCompletionSource();
                var fromButton = ScreenReaderTests.Heard(buttons[3]);
                buttons[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.WaitUntil(() => fromButton.Count > 0, "the button did not say so");
                Assert.False(said.IsOpen);
                shown.SetResult();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["Copied!"], fromButton);
                Assert.Null(AutomationProperties.GetName(buttons[3]));
                Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(buttons[3]));
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    private static readonly string[] Commands =
        ["Human Advice", "Robot Advice", "Compare Plans", "Copy Repro", "Run Repro", "Query Store"];

    private static string PlanPath(string name = "row_goal_plan.sqlplan") =>
        Path.Combine(AppContext.BaseDirectory, "Plans", name);

    private static void Settle(Window window)
    {
        for (var round = 0; round < 12; round++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static Button CommandButton(Control row, string label) =>
        row.GetLogicalDescendants().OfType<Button>().Single(button =>
            button.Content is StackPanel content && content.Children.OfType<TextBlock>().Any(t => t.Text == label));

    private static List<MenuItem> MenuItems(Control row)
    {
        var chevron = row.GetLogicalDescendants().OfType<Button>()
            .SingleOrDefault(b => AutomationProperties.GetName(b) == "More commands");
        return (chevron?.Flyout as MenuFlyout)?.Items.OfType<MenuItem>().ToList() ?? [];
    }

    private static double Left(Visual control, Visual window) => control.TranslatePoint(default, window)!.Value.X;

    private static HashSet<object> TabStops(Window window)
    {
        var stops = new HashSet<object>();
        for (var i = 0; i < 30; i++)
        {
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            if (window.FocusManager!.GetFocusedElement() is { } focused)
                stops.Add(focused);
        }

        return stops;
    }
}
