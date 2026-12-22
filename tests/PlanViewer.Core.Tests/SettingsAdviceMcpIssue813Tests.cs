using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>Issue #813, items 6 to 10.</summary>
[Collection("SettingsFileStore serial")]
public class SettingsAdviceMcpIssue813Tests
{
    private const string BadProxy = "http://bad host:8080";

    // ---- 6. a manual proxy address that is not an address --------------------------------------

    [Fact]
    public void TheUpdateCheckReportsABadProxyAddressInsteadOfThrowing()
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                new ProxySettings { Mode = ProxyMode.Manual, Address = BadProxy, TouchCredential = false }.Save();

                // Fails before any request, so the task is already complete.
                var result = UpdateChecker.CheckAsync(new Version(1, 0, 0)).GetAwaiter().GetResult();

                Assert.False(result.UpdateAvailable);
                Assert.Contains(BadProxy, result.Error);
            }
            finally
            {
                SettingsFile.Update(o => { o["proxy_mode"] = "system"; o["proxy_address"] = ""; });
            }
        });
    }

    [Fact]
    public void AnAddressWithoutASchemeStillWorksAndAPasswordIsNotRepeated()
    {
        Assert.True(ProxyHttpHandlerFactory.TryCreateManualProxy("proxy:8080", out var proxy));
        Assert.Equal("http://proxy:8080/", proxy!.Address!.AbsoluteUri);

        Assert.DoesNotContain("secret", ProxyHttpHandlerFactory.BadAddressMessage("http://me:secret@bad host"));
        Assert.DoesNotContain("secret", ProxyHttpHandlerFactory.BadAddressMessage("http://me:secret"));
    }

    [Theory]
    [InlineData("ftp://proxy:21", false)]
    [InlineData("https://proxy:8443", true)]
    [InlineData("socks5://proxy:1080", true)]
    public void OnlyASchemeTheRequestCanUseIsAccepted(string address, bool accepted)
    {
        Assert.Equal(accepted, ProxyHttpHandlerFactory.TryCreateManualProxy(address, out _));
        Assert.Contains(address, ProxyHttpHandlerFactory.BadAddressMessage(address));
    }

    [Fact]
    public void SettingsRefusesToSaveABadProxyAddress()
    {
        HeadlessUi.Run(() =>
        {
            SettingsFile.Update(o => { o["proxy_mode"] = "system"; o["proxy_address"] = ""; });
            var window = new SettingsWindow(new AppSettings());
            var saves = 0;
            window.SettingsSaved += _ => saves++;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var sections = window.FindControl<ListBox>("SectionList")!;
                sections.SelectedIndex = 3;
                Dispatcher.UIThread.RunJobs();
                var detail = (Control)window.FindControl<ContentControl>("DetailPanel")!.Content!;
                detail.GetLogicalDescendants().OfType<RadioButton>()
                      .Single(r => r.Content as string == "Manual").IsChecked = true;
                detail.GetLogicalDescendants().OfType<TextBox>().First().Text = BadProxy;
                // TextChanged is posted, so let it land before the section is left.
                Dispatcher.UIThread.RunJobs();
                sections.SelectedIndex = 0;
                Dispatcher.UIThread.RunJobs();

                Save(window);

                Assert.Equal(0, saves);
                Assert.Equal(3, sections.SelectedIndex);
                var error = window.FindControl<TextBlock>("SaveErrorText")!;
                Assert.True(error.IsVisible);
                Assert.Contains(BadProxy, error.Text);
                Assert.Equal("", ProxySettings.Load().Address);
            }
            finally
            {
                typeof(SettingsWindow).GetField("_isDirty", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(window, false);
                window.Close();
            }
        });
    }

    // ---- 7. the time zone -----------------------------------------------------------------------

    [Theory]
    [InlineData(false, TimeDisplayMode.Utc)]
    [InlineData(true, TimeDisplayMode.Server)]
    public void SavingSettingsMovesTheModeOnlyWhenTheDefaultWasChanged(bool changeDefault, TimeDisplayMode expected)
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            try
            {
                // A grid's box chose UTC; the saved default still says Local.
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                var window = new SettingsWindow(new AppSettings { QueryStoreDefaultTimeDisplay = "Local" });
                window.Show();
                Dispatcher.UIThread.RunJobs();

                if (changeDefault)
                {
                    var detail = (Control)window.FindControl<ContentControl>("DetailPanel")!.Content!;
                    var box = detail.GetLogicalDescendants().OfType<ComboBox>()
                        .Single(c => c.Items.OfType<ComboBoxItem>().Any(i => i.Tag as string == "Server"));
                    box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(i => i.Tag as string == "Server");
                    Dispatcher.UIThread.RunJobs();
                }

                Save(window);

                Assert.Equal(expected, TimeDisplayHelper.Current);
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    [Fact]
    public void AnOpenGridFollowsAModeChangeAlsoOneMadeWhileItWasOffScreen()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var others = Subscribers();
            var window = new Window { Width = 1200, Height = 700 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Local;
                var grid = new QueryStoreGridControl(
                    new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                    new NoCredentials(), new ServerUtcOffset(), "master", new List<string> { "master" });
                window.Content = grid;
                window.Show();
                Assert.Equal(others + 1, Subscribers());

                TimeDisplayHelper.Current = TimeDisplayMode.Utc;
                AssertShows(grid, "Utc", "Last Executed (UTC)");

                window.Content = null;
                Assert.Equal(others, Subscribers());
                TimeDisplayHelper.Current = TimeDisplayMode.Server;

                window.Content = grid;
                AssertShows(grid, "Server", "Last Executed (Server)");

                window.Close();
                Assert.Equal(others, Subscribers());
            }
            finally
            {
                TimeDisplayHelper.Current = before;
            }
        });
    }

    [Fact]
    public void AnOpenHistoryFollowsAModeChange()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var window = new Window { Width = 1200, Height = 700 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Local;
                var history = new QueryStoreHistoryControl("", "0x1", "select 1;", "db", new ServerUtcOffset());
                window.Content = history;
                window.Show();

                TimeDisplayHelper.Current = TimeDisplayMode.Utc;

                var headers = history.FindControl<DataGrid>("HistoryDataGrid")!.Columns.Select(c => c.Header as string);
                Assert.Contains("Interval Start (UTC)", headers);
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
            }
        });
    }

    [Fact]
    public void AnOverviewWithNoDataYetTakesAModeChangeOnAndOffScreen()
    {
        HeadlessUi.Run(() =>
        {
            var before = TimeDisplayHelper.Current;
            var window = new Window { Width = 1200, Height = 700 };
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Local;
                var overview = new QueryStoreOverviewControl(
                    new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                    new NoCredentials(), new ServerUtcOffset());
                window.Content = overview;
                window.Show();
                window.UpdateLayout();
                TimeDisplayHelper.Current = TimeDisplayMode.Utc;

                window.Content = null;
                TimeDisplayHelper.Current = TimeDisplayMode.Server;
                window.Content = overview;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Assert.True(overview.IsAttachedToVisualTree());
            }
            finally
            {
                window.Close();
                TimeDisplayHelper.Current = before;
            }
        });
    }

    // ---- 8. the triage card ----------------------------------------------------------------------

    [Fact]
    public void AnOperatorsSpillIsCountedOnceByTheCardHeader()
    {
        HeadlessUi.Run(() =>
        {
            var stmt = new StatementResult
            {
                StatementText = "SELECT 1;",
                OperatorTree = new OperatorResult
                {
                    PhysicalOp = "Sort",
                    Warnings = { new WarningResult { Severity = "Critical", Type = "Sort Spill", Message = "spilled" } }
                }
            };

            var texts = Texts(Cards(stmt));

            Assert.Single(texts, t => t == "1 critical");  // the card header
            Assert.DoesNotContain("1 spill warning", texts);
        });
    }

    // ---- 9. a click on the card header -----------------------------------------------------------

    [Theory]
    [InlineData("Statement 1")]
    [InlineData("cost 5")]
    [InlineData("SELECT something_long_enough FROM t;")]
    public void AClickOnHeaderTextTogglesTheCardAndASelectionDragDoesNot(string prefix)
    {
        HeadlessUi.Run(() =>
        {
            var panel = Cards(new StatementResult
            {
                StatementText = "SELECT something_long_enough FROM t;",
                EstimatedCost = 5
            });
            var window = new Window { Content = panel, Width = 900, Height = 600 };
            window.Show();
            window.UpdateLayout();
            try
            {
                var expander = panel.GetLogicalDescendants().OfType<Expander>().First();
                var block = ((Control)expander.Header!).GetLogicalDescendants().OfType<SelectableTextBlock>()
                    .First(b => b.Text!.StartsWith(prefix, StringComparison.Ordinal));
                // The query line shows only on a closed card.
                if (!block.IsVisible)
                {
                    expander.IsExpanded = false;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                }

                var start = block.TranslatePoint(new Point(3, block.Bounds.Height / 2), window)!.Value;
                var wasExpanded = expander.IsExpanded;

                window.MouseDown(start, MouseButton.Left);
                window.MouseUp(start, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(!wasExpanded, expander.IsExpanded);

                // Opening the card hid the query line, so close it again for the drag.
                if (!block.IsVisible)
                {
                    expander.IsExpanded = wasExpanded;
                    Dispatcher.UIThread.RunJobs();
                }

                var afterClick = expander.IsExpanded;

                // Away from the click, so that this press is not the second of a double click.
                window.UpdateLayout();
                var end = start + new Point(30, 0);
                window.MouseDown(start + new Point(10, 0), MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(afterClick, expander.IsExpanded);
                Assert.NotEqual(block.SelectionStart, block.SelectionEnd);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("Statement 1")]
    public void ADoubleClickOnHeaderTextSelectsAWordAndLeavesTheCardAsItWas(string prefix)
    {
        HeadlessUi.Run(() =>
        {
            var panel = Cards(new StatementResult { StatementText = "SELECT something_long_enough FROM t;" });
            var window = new Window { Content = panel, Width = 900, Height = 600 };
            window.Show();
            window.UpdateLayout();
            try
            {
                var expander = panel.GetLogicalDescendants().OfType<Expander>().First();
                var block = ((Control)expander.Header!).GetLogicalDescendants().OfType<SelectableTextBlock>()
                    .First(b => b.Text!.StartsWith(prefix, StringComparison.Ordinal));
                var point = block.TranslatePoint(new Point(3, block.Bounds.Height / 2), window)!.Value;
                var wasExpanded = expander.IsExpanded;

                for (var click = 0; click < 3; click++)
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();

                    // The first click toggles, the second takes it back, and a third leaves it.
                    Assert.Equal(click == 0 ? !wasExpanded : wasExpanded, expander.IsExpanded);
                }

                Assert.NotEqual(block.SelectionStart, block.SelectionEnd);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- 10. get_query_store_top's maximum -------------------------------------------------------

    [Fact]
    public async Task QueryStoreTopStopsAtTheSessionLimit()
    {
        var manager = new PlanSessionManager();

        var answer = await McpQueryStoreTools.GetQueryStoreTop(
            manager, new PlanOperations(manager), new ConnectionStore(), new NoCredentials(),
            "none", "db", TestContext.Current.CancellationToken, top: PlanOperations.DefaultMaxSessions + 1);

        Assert.Equal("Invalid top value. Must be between 1 and 32.", answer);
        var parameter = typeof(McpQueryStoreTools).GetMethod(nameof(McpQueryStoreTools.GetQueryStoreTop))!
            .GetParameters().Single(p => p.Name == "top");
        Assert.EndsWith("max 32.", parameter.GetCustomAttribute<DescriptionAttribute>()!.Description);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static void Save(SettingsWindow window)
    {
        window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static int Subscribers() =>
        ((Delegate?)typeof(TimeDisplayHelper)
            .GetField("CurrentChanged", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null))?.GetInvocationList().Length ?? 0;

    private static void AssertShows(QueryStoreGridControl grid, string tag, string header)
    {
        var box = grid.FindControl<ComboBox>("TimeDisplayBox")!;
        Assert.Equal(tag, (box.SelectedItem as ComboBoxItem)?.Tag as string);
        var column = grid.FindControl<DataGrid>("ResultsGrid")!.Columns
            .First(c => c.SortMemberPath == "LastExecutedLocal");
        Assert.Equal(header, ((StackPanel)column.Header!).Children.OfType<TextBlock>().Last().Text);
    }

    private static StackPanel Cards(StatementResult stmt)
    {
        var result = new AnalysisResult { Summary = new AnalysisSummary { TotalStatements = 1 } };
        result.Statements.Add(stmt);
        return AdviceContentBuilder.Build("", result);
    }

    private static List<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<SelectableTextBlock>().Select(t => t.Text ?? "").ToList();

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
