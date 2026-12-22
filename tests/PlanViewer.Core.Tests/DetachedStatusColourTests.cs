using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A colour that the code gives a control to say a state stays when the control moves to a window
/// of its own, and when it moves back (#962). The XAML gives each of these controls a colour from
/// a resource, which is read again on every move.
/// </summary>
public class DetachedStatusColourTests
{
    [Fact]
    public void TheQueryTabKeepsTheConnectedColourOfItsServerName()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                Connect(session);
                var label = session.FindControl<TextBlock>("ServerLabel")!;

                DetachAndRedock(window, () => AssertColour(label, "SuccessBrush", label.Foreground));
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    [Theory]
    [InlineData(false, "SuccessBrush")]
    [InlineData(true, "ErrorBrush")]
    public void APlanTabKeepsTheColourOfItsServerName(bool loginMissing, string key)
    {
        HeadlessUi.Run(() =>
        {
            var (window, viewer) = PlanTab();
            try
            {
                var server = new ServerConnection { Id = "beta", ServerName = "beta", DisplayName = "beta" };
                if (loginMissing)
                    server.AuthenticationType = AuthenticationTypes.SqlServer;
                viewer.UsePlanConnection(server, "master", ["master"], new InMemoryCredentialService());
                var label = viewer.FindControl<TextBlock>("PlanServerLabel")!;

                DetachAndRedock(window, () => AssertColour(label, key, label.Foreground));
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    [Fact]
    public void APlanTabThatConnectsAfterAnErrorKeepsTheConnectedColour()
    {
        HeadlessUi.Run(() =>
        {
            var (window, viewer) = PlanTab();
            try
            {
                var credentials = new InMemoryCredentialService();
                var noLogin = new ServerConnection
                {
                    Id = "beta", ServerName = "beta", DisplayName = "beta",
                    AuthenticationType = AuthenticationTypes.SqlServer,
                };
                viewer.UsePlanConnection(noLogin, "master", ["master"], credentials);
                var label = viewer.FindControl<TextBlock>("PlanServerLabel")!;
                AssertColour(label, "ErrorBrush", label.Foreground);

                var server = new ServerConnection { Id = "gamma", ServerName = "gamma", DisplayName = "gamma" };
                viewer.UsePlanConnection(server, "master", ["master"], credentials);

                DetachAndRedock(window, () => AssertColour(label, "SuccessBrush", label.Foreground));
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    /// <summary>The time range bar is in the Query Store tab, which moves with its session.</summary>
    [Fact]
    public void TheTimeRangeBarKeepsTheMarkOnItsActiveQuickFilter()
    {
        HeadlessUi.Run(() =>
        {
            var slicer = new TimeRangeSlicerControl();
            var home = new Window { Content = slicer, Width = 900, Height = 200 };
            Window? other = null;
            home.Show();
            try
            {
                var active = slicer.FindControl<Button>("QF_24")!;
                active.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var idle = slicer.FindControl<Button>("QF_3")!;
                Dispatcher.UIThread.RunJobs();
                AssertColour(active, "AccentBrush", active.Foreground);

                home.Content = null;
                other = new Window { Content = slicer, Width = 900, Height = 200 };
                other.Show();
                Dispatcher.UIThread.RunJobs();

                AssertColour(active, "AccentBrush", active.Foreground);
                AssertColour(active, "AccentBrush", active.BorderBrush);
                AssertColour(idle, "SlicerLabelBrush", idle.Foreground);

                // The mark still moves to another filter, and stays through the move back.
                idle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                other.Content = null;
                home.Content = slicer;
                Dispatcher.UIThread.RunJobs();

                AssertColour(idle, "AccentBrush", idle.Foreground);
                AssertColour(active, "SlicerLabelBrush", active.Foreground);
                AssertColour(active, "SlicerBorderBrush", active.BorderBrush);
            }
            finally
            {
                other?.Close();
                home.Close();
            }
        });
    }

    private static void AssertColour(Control control, string key, IBrush? actual)
    {
        Assert.True(control.TryFindResource(key, out var resource), $"no resource {key}");
        var expected = Assert.IsAssignableFrom<ISolidColorBrush>(resource).Color;
        var shown = Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color;
        Assert.True(expected == shown, $"{control.Name} is {shown}, not the {expected} of {key}");
    }

    /// <summary>Moves the front tab to its own window and back, with a check in each place.</summary>
    private static void DetachAndRedock(MainWindow window, Action check)
    {
        Dispatcher.UIThread.RunJobs();
        check();

        var tabs = window.FindControl<TabControl>("MainTabControl")!;
        var detached = window.DetachTabToWindow((TabItem)tabs.SelectedItem!)!;
        Dispatcher.UIThread.RunJobs();
        try
        {
            check();
        }
        catch
        {
            detached.Close();
            throw;
        }

        var toolbar = ((DockPanel)detached.Content!).Children.OfType<StackPanel>().First();
        toolbar.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        check();
    }

    /// <summary>Connects with everything a connect asks a server replaced, so nothing is opened.</summary>
    private static void Connect(QuerySessionControl session)
    {
        session.ServerMetadataFetcher = (_, _) => Task.FromResult(new ServerMetadata());
        session.DatabaseMetadataFetcher = (_, _, _) => Task.FromResult(new DatabaseMetadata());
        session.ServerUtcOffsetFetcher = (_, _) => Task.CompletedTask;
        var server = new ServerConnection { Id = "alpha", ServerName = "alpha", DisplayName = "alpha" };
        Assert.True(session.UseConnectionAsync(server, "master", ["master"]).GetAwaiter().GetResult());
    }

    private static (MainWindow Window, PlanViewerControl Viewer) PlanTab()
    {
        var window = new MainWindow { Width = 1400, Height = 800 };
        window.Show();
        window.LoadPlanFile(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"));
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var viewer = window.GetLogicalDescendants().OfType<PlanViewerControl>().First();
        return (window, viewer);
    }
}
