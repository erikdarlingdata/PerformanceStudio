using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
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
                var save = window.GetLogicalDescendants().OfType<MenuItem>()
                    .Single(item => item.Header as string == "_Save Query...");
                // Start from no tab, whatever the window restored.
                tabs.Items.Clear();
                Assert.False(save.IsEnabled, "no tab is open");

                window.NewQuery_Click(window, new RoutedEventArgs());
                Assert.True(save.IsEnabled, "a query tab is in front");
                var query = tabs.SelectedItem;

                window.LoadPlanFile(PlanPath());
                Assert.False(save.IsEnabled, "a plan tab is in front");

                tabs.SelectedItem = query;
                Assert.True(save.IsEnabled, "back on the query tab");

                tabs.Items.Remove(query);
                Assert.False(save.IsEnabled, "the query tab is gone and a plan tab is in front");

                tabs.Items.Clear();
                Assert.False(save.IsEnabled, "no tab is left");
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

                window.Width = 640; // the window's own MinWidth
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

                // One plan is open, so Compare is off wherever it is, and on in both places with two.
                var compare = buttons[2];
                Assert.False(compare.IsEnabled);
                var first = ((TabItem)window.FindControl<TabControl>("MainTabControl")!.SelectedItem!);
                window.LoadPlanFile(PlanPath("key_lookup_plan.sqlplan"));
                window.FindControl<TabControl>("MainTabControl")!.SelectedItem = first;
                Settle(window);
                Assert.True(compare.IsEnabled);
                // It is in one place or the other at this width, and on there.
                if (compare.IsVisible)
                    Assert.DoesNotContain(MenuItems(row), item => item.Header as string == "Compare Plans");
                else
                    Assert.True(Assert.Single(MenuItems(row), item => item.Header as string == "Compare Plans").IsEnabled);

                window.Width = 1400;
                Settle(window);
                Assert.Empty(MenuItems(row));
                Assert.Equal(wide, buttons.Select(b => Left(b, window)).ToList());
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
