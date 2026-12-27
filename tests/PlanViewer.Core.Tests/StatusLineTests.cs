using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A status message too wide for its place is shown whole, on a line of its own, and one that fits
/// stays where the status is.
/// </summary>
public class StatusLineTests
{
    private const string Cancelled =
        "The run was cancelled. Changes from finished batches and committed statements stay. An open transaction is rolled back.";

    /// <summary>The height of five lines, and the line's own padding and top border.</summary>
    private const double FiveLines = 5 * 16 + 9;

    [Theory]
    [InlineData("Cancelled")]
    [InlineData("100 plans, ")]
    public void APartThatStandsAloneIsLeftAsItWasWritten(string part) =>
        Assert.Equal(part, StatusLine.Sentences([part]));

    [Theory]
    [InlineData("It ended.")]
    [InlineData("It failed!")]
    [InlineData("Again?")]
    [InlineData("Loading\u2026")]
    public void APartThatEndsItsSentenceGetsNoSecondStop(string part) =>
        Assert.Equal($"{part} Next.", StatusLine.Sentences([part, "Next"]));

    [Fact]
    public void ALongStatusShowsWholeUnderTheSessionAndAShortOneStaysInTheToolbar()
    {
        WithSession((window, session) =>
        {
            var status = session.FindControl<TextBlock>("StatusText")!;
            var subTabs = session.FindControl<TabControl>("SubTabControl")!;
            var run = session.FindControl<Button>("ExecuteButton")!;
            var subTabsAt = subTabs.Bounds.Position;
            var runAt = run.Bounds.Position;

            session.ShowSaveNotice(Cancelled);
            Settle(window);

            var (line, text) = Line(session);
            Assert.Equal(Cancelled, status.Text);
            Assert.False(status.IsVisible, "the toolbar shows a cut copy");
            Assert.True(line.IsVisible);
            Assert.Equal(Cancelled, text.Text);
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);

            var at = line.TranslatePoint(default, session)!.Value;
            Assert.Equal(0, at.X);
            Assert.Equal(session.Bounds.Width, line.Bounds.Width);
            Assert.Equal(session.Bounds.Height, at.Y + line.Bounds.Height, 1.0);
            Assert.Equal(subTabsAt, subTabs.Bounds.Position);
            Assert.Equal(runAt, run.Bounds.Position);

            session.ShowSaveNotice("Formatted");
            Settle(window);

            Assert.True(status.IsVisible);
            Assert.False(line.IsVisible);
            Assert.Equal("Formatted", status.Text);

            session.ShowSaveNotice(Cancelled);
            Settle(window);
            session.ShowRestoreNotice("");
            Settle(window);

            Assert.False(line.IsVisible);
            Assert.Equal("", status.Text);
        });
    }

    [Fact]
    public void ALongErrorKeepsItsColourAndScrollsPastFiveLines()
    {
        WithSession((window, session) =>
        {
            var status = session.FindControl<TextBlock>("StatusText")!;
            var message = string.Join(" ", Enumerable.Repeat(Cancelled, 30));

            session.SetStatusFromException(new InvalidOperationException(message));
            Settle(window);

            var (line, text) = Line(session);
            Assert.True(line.IsVisible);
            Assert.Equal(message, text.Text);
            Assert.True(session.TryFindResource("ErrorBrush", out var error));
            Assert.Same(error, text.Foreground);
            Assert.Same(status.Foreground, text.Foreground);

            Assert.True(line.Bounds.Height <= FiveLines, $"the line took {line.Bounds.Height}px");
            var scroll = text.FindAncestorOfType<ScrollViewer>()!;
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height, "nothing to scroll");

            session.ShowSaveNotice(Cancelled);
            Settle(window);

            Assert.Same(status.Foreground, text.Foreground);
            Assert.NotSame(error, text.Foreground);
        });
    }

    [Fact]
    public void AMessageOfTwoLinesDoesNotGrowTheToolbar()
    {
        WithSession((window, session) =>
        {
            var status = session.FindControl<TextBlock>("StatusText")!;
            var subTabs = session.FindControl<TabControl>("SubTabControl")!;
            var y = subTabs.Bounds.Y;

            session.ShowSaveNotice("one\ntwo\nthree\nfour");
            Settle(window);

            var (line, _) = Line(session);
            Assert.True(line.IsVisible);
            Assert.False(status.IsVisible);
            Assert.Equal(y, subTabs.Bounds.Y);
        });
    }

    [Fact]
    public void AStatusThatGoesWhileItsTextHasTheFocusLeavesTheKeyboardInTheEditor()
    {
        WithSession((window, session) =>
        {
            session.ShowSaveNotice(Cancelled);
            Settle(window);
            var (_, text) = Line(session);
            Assert.True(text.Focus(), "the text cannot be selected");
            Settle(window);

            session.ShowRestoreNotice("");
            Settle(window);

            Assert.Same(session.QueryEditor.TextArea, window.FocusManager!.GetFocusedElement());
        });
    }

    [Fact]
    public void ALongMessageOfAQueryStoreGridShowsWholeUnderIt()
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(),
                new ServerUtcOffset(),
                initialDatabase: "A",
                databases: new List<string> { "A" });
            var window = new Window { Content = grid, Width = 1280, Height = 700 };
            window.Show();
            try
            {
                Settle(window);
                var status = grid.FindControl<TextBlock>("StatusText")!;
                var message = string.Join(" ", Enumerable.Repeat(Cancelled, 3));

                status.Text = message;
                Settle(window);

                var (line, text) = Line(grid);
                Assert.True(line.IsVisible);
                Assert.False(status.IsVisible);
                Assert.Equal(message, text.Text);
                var at = line.TranslatePoint(default, grid)!.Value;
                Assert.Equal(grid.Bounds.Height, at.Y + line.Bounds.Height, 1.0);
                Assert.True(text.Focus(), "the text cannot be selected");

                status.Text = "Cancelled.";
                Settle(window);

                Assert.True(status.IsVisible);
                Assert.False(line.IsVisible);
                Assert.Same(grid, window.FocusManager!.GetFocusedElement());
            }
            finally
            {
                grid.CancelFetch();
                window.Close();
            }
        });
    }

    [Fact]
    public void ALongErrorOfAHistoryShowsWholeUnderItsToolbarAndAWiderWindowTakesItBack()
    {
        HeadlessUi.Run(() =>
        {
            var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                queryText: string.Join("\n", Enumerable.Repeat("select 1;", 30)),
                database: "master", serverOffset: new ServerUtcOffset());
            var window = new Window { Width = 1280, Height = 800, Content = history };
            window.Show();
            try
            {
                Settle(window);
                var status = history.FindControl<TextBlock>("StatusText")!;
                var message = string.Join(" ", Enumerable.Repeat(Cancelled, 12));

                status.Text = message;
                Settle(window);

                var (line, text) = Line(history);
                Assert.True(line.IsVisible);
                Assert.False(status.IsVisible);
                Assert.Equal(message, text.Text);
                var at = line.TranslatePoint(default, history)!.Value;
                Assert.True(at.Y + line.Bounds.Height <= history.Bounds.Height,
                    $"the line ends at {at.Y + line.Bounds.Height}, the control at {history.Bounds.Height}");

                // What is too wide for one window fits a wider one.
                status.Text = Cancelled;
                window.Width = 900;
                Settle(window);
                Assert.True(line.IsVisible);

                Assert.True(text.Focus(), "the text cannot be selected");
                window.Width = 2400;
                Settle(window);

                Assert.True(status.IsVisible);
                Assert.False(line.IsVisible);
                Assert.Same(history, window.FocusManager!.GetFocusedElement());
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(620)]
    [InlineData(480)]
    public void TheLineOfAHistoryIsWholeInAShortWindow(int height)
    {
        HeadlessUi.Run(() =>
        {
            var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                queryText: string.Join("\n", Enumerable.Repeat("select 1;", 40)),
                database: "master", serverOffset: new ServerUtcOffset());
            var window = new Window
            {
                Width = 1280, Height = height, Content = history,
                FontFamily = new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter"),
            };
            window.Show();
            try
            {
                Settle(window);
                var status = history.FindControl<TextBlock>("StatusText")!;
                var table = history.FindControl<DataGrid>("HistoryDataGrid")!;

                status.Text = string.Join(" ", Enumerable.Repeat(Cancelled, 12));
                Settle(window);

                var (line, _) = Line(history);
                Assert.True(line.IsVisible);
                var top = line.TranslatePoint(default, history)!.Value.Y;
                Assert.True(top >= 0 && top + line.Bounds.Height <= history.Bounds.Height,
                    $"the line is from {top} to {top + line.Bounds.Height}, the control ends at {history.Bounds.Height}");

                if (height == 620)
                {
                    status.Text = Cancelled + " " + Cancelled;
                    Settle(window);

                    Assert.True(line.IsVisible);
                    Assert.True(line.Bounds.Height <= 2 * 16 + 9, $"the message took {line.Bounds.Height}px");
                    var end = table.TranslatePoint(new Point(0, table.Bounds.Height), history)!.Value.Y;
                    Assert.True(end <= history.Bounds.Height, $"the table ends at {end}");
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static (Border Line, SelectableTextBlock Text) Line(Control owner)
    {
        var line = owner.FindControl<Border>("LongStatus");
        Assert.True(line != null, $"{owner.GetType().Name} has no line for a long status");
        return (line!, line!.GetLogicalDescendants().OfType<SelectableTextBlock>().Single());
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void WithSession(Action<MainWindow, QuerySessionControl> body) =>
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                Settle(window);
                body(window, session);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
