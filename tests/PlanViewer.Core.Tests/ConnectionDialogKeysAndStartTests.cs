using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.SqlClient;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Where the connection dialog starts, what its keys and its saved server list do, what a long
/// error leaves on screen, and which dialogs answer Escape and Enter (#888). No server is needed.
/// </summary>
[Collection("SettingsFileStore serial")]
public class ConnectionDialogKeysAndStartTests
{
    [Fact]
    public void AConnectedTabStartsFromItsOwnServerNotTheOneUsedLast()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("beta", "reader", "beta-password");
        var beta = Sql("beta");
        beta.TrustServerCertificate = true;

        WithDialog(credentials, [Windows("alpha"), beta], dialog =>
        {
            Assert.Equal("beta", Box(dialog, "ServerNameBox").Text);
            Assert.Equal("reader", Box(dialog, "LoginBox").Text);
            Assert.Equal("beta-password", Box(dialog, "PasswordBox").Text);
            Assert.True(Trust(dialog).IsChecked);
        }, current: Windows("BETA"));
    }

    [Fact]
    public void ATabWithoutAConnectionStartsFromTheServerUsedLast()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("alpha"), Windows("beta")], dialog =>
        {
            Assert.Equal("alpha", Box(dialog, "ServerNameBox").Text);
        });
    }

    [Fact]
    public void AnUnsavedServersConnectionIsShownAndDoesNotFollowToAnotherServer()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("gone", "sa", "gone-password");
        var gone = Sql("gone");
        gone.TrustServerCertificate = true;
        gone.EncryptMode = "Optional";
        gone.ApplicationIntentReadOnly = true;

        WithDialog(credentials, [Windows("alpha")], dialog =>
        {
            var server = Box(dialog, "ServerNameBox");
            var encrypt = dialog.FindControl<ComboBox>("EncryptBox")!;
            Assert.Equal("gone", server.Text);
            Assert.Equal("sa", Box(dialog, "LoginBox").Text);
            Assert.Equal("gone-password", Box(dialog, "PasswordBox").Text);
            Assert.True(Trust(dialog).IsChecked);
            Assert.Equal(1, encrypt.SelectedIndex);
            Assert.DoesNotContain("gone", dialog.FindControl<ListBox>("ServerList")!.Items.Cast<string>());

            server.Text = "other";
            Assert.Equal("", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);
            Assert.False(Trust(dialog).IsChecked);
            Assert.Equal(0, encrypt.SelectedIndex);

            server.Text = "gone";
            Assert.Equal("sa", Box(dialog, "LoginBox").Text);
            Assert.True(Trust(dialog).IsChecked);
        }, current: gone);
    }

    [Fact]
    public void ReconnectOnAQueryTabOpensOnThatTabsServer()
    {
        WithStore([Windows("alpha"), Windows("beta")], () =>
        {
            var (window, session) = SessionHarness.NewSession();
            session.ServerMetadataFetcher = _ => Task.FromResult(new ServerMetadata());
            session.DatabaseMetadataFetcher = (_, _, _) => Task.FromResult(new DatabaseMetadata());
            session.ServerUtcOffsetFetcher = (_, _) => Task.CompletedTask;
            Assert.True(session.UseConnectionAsync(Windows("beta"), "master", ["master"])
                .GetAwaiter().GetResult());

            Press(session.FindControl<Button>("ConnectButton")!);

            var dialog = Assert.Single(window.OwnedWindows.OfType<ConnectionDialog>());
            Assert.Equal("beta", Box(dialog, "ServerNameBox").Text);
            dialog.Close();
            window.Close();
        });
    }

    [Fact]
    public void ReconnectOnAPlanTabOpensOnThatTabsServer()
    {
        WithStore([Windows("alpha"), Windows("beta")], () =>
        {
            var (window, viewer) = PlanTab();
            viewer.UsePlanConnection(Windows("beta"), "master", ["master"], new InMemoryCredentialService());

            Press(viewer.FindControl<Button>("PlanConnectButton")!);

            var dialog = Assert.Single(window.OwnedWindows.OfType<ConnectionDialog>());
            Assert.Equal("beta", Box(dialog, "ServerNameBox").Text);
            dialog.Close();
            window.Close();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueryStoreOnAPlanTabAddsItsTabOnlyOnceThereIsAConnection(bool connect)
    {
        WithStore([], () =>
        {
            var (window, viewer) = PlanTab();
            viewer.SourceDatabase = "Sales";
            var checks = 0;
            window.PlanQueryStoreSessionCreated = session => Offline(session, () => checks++);
            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var before = tabs.Items.Count;
            Press(QueryStoreButton(window));

            var dialog = Assert.Single(window.OwnedWindows.OfType<ConnectionDialog>());
            Assert.Equal(before, tabs.Items.Count);

            if (connect)
            {
                dialog.ListDatabasesAsync = _ => Task.FromResult(new List<string> { "master", "Sales" });
                dialog.OpenDatabaseAsync = text => Task.FromResult(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(text).InitialCatalog);
                Box(dialog, "ServerNameBox").Text = "tcp:127.0.0.1,1";
                Press(dialog.FindControl<Button>("ConnectButton")!);

                Assert.Equal(before + 1, tabs.Items.Count);
                var session = (QuerySessionControl)((TabItem)tabs.SelectedItem!).Content!;
                Assert.Equal("tcp:127.0.0.1,1", session.FindControl<TextBlock>("ServerLabel")!.Text);
                Assert.Equal("Sales", session.FindControl<ComboBox>("DatabaseBox")!.SelectedItem);
                Assert.Equal(1, checks);
            }
            else
            {
                Press(dialog.FindControl<Button>("CancelButton")!);
                Assert.Equal(before, tabs.Items.Count);
            }

            window.Close();
        });
    }

    [Fact]
    public void QueryStoreOnAPlanTabStopsAtALoginItCannotRead()
    {
        WithStore([], () =>
        {
            var (window, _) = PlanTab();
            var checks = 0;
            window.PlanQueryStoreSessionCreated = session => Offline(session, () => checks++);
            Press(QueryStoreButton(window));
            var dialog = Assert.Single(window.OwnedWindows.OfType<ConnectionDialog>());
            // Holds the plan's database, which the box shows, so that Connect goes straight on.
            dialog.ListDatabasesAsync = _ => Task.FromResult(
                new List<string> { "master", Box(dialog, "DatabaseInputBox").Text! });
            dialog.OpenDatabaseAsync = text => Task.FromResult(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(text).InitialCatalog);
            Box(dialog, "ServerNameBox").Text = "tcp:127.0.0.1,1";
            // A connection that wants a login the dialog stored none for.
            dialog.Closing += (_, _) =>
                dialog.ResultConnection!.AuthenticationType = AuthenticationTypes.SqlServer;

            Press(dialog.FindControl<Button>("ConnectButton")!);

            var tabs = window.FindControl<TabControl>("MainTabControl")!;
            var session = (QuerySessionControl)((TabItem)tabs.SelectedItem!).Content!;
            Assert.Contains("credentials are missing", session.FindControl<TextBlock>("StatusText")!.Text);
            Assert.Equal(0, checks);
            Assert.DoesNotContain(window.OwnedWindows.OfType<ConnectionDialog>(), d => d.IsVisible);
            window.Close();
        });
    }

    [Theory]
    [InlineData("query")]
    [InlineData("plan")]
    [InlineData("planQueryStore")]
    public void ReconnectShowsTheLoginTheTabOpenedWith(string from)
    {
        var beta = Sql("beta");
        WithStore([beta], () =>
        {
            var credentials = new InMemoryCredentialService();
            // Another tab has saved a later login for this server.
            credentials.SaveCredential("beta", "two", "p2");
            var opened = new SessionCredentialService(credentials, "beta", ("one", "p1"));
            Window window;

            if (from == "query")
            {
                var (sessionWindow, session) = SessionHarness.NewSession();
                Offline(session, () => { });
                Assert.True(session.UseConnectionAsync(beta, "master", ["master"], opened)
                    .GetAwaiter().GetResult());
                window = sessionWindow;
                Press(session.FindControl<Button>("ConnectButton")!);
            }
            else
            {
                var (mainWindow, viewer) = PlanTab();
                viewer.UsePlanConnection(beta, "master", ["master"], opened);
                window = mainWindow;
                Press(from == "plan"
                    ? viewer.FindControl<Button>("PlanConnectButton")!
                    : QueryStoreButton(mainWindow));
            }

            var dialog = Assert.Single(window.OwnedWindows.OfType<ConnectionDialog>());
            Assert.Equal("one", Box(dialog, "LoginBox").Text);
            Assert.Equal("p1", Box(dialog, "PasswordBox").Text);
            dialog.Close();
            window.Close();
        });
    }

    [Fact]
    public void ANewerPasswordOfTheTabsOwnLoginIsShown()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("alpha", "one", "new");
        var alpha = Sql("alpha");

        WithStore([alpha], () =>
        {
            var dialog = new ConnectionDialog(
                new SessionCredentialService(credentials, "alpha", ("one", "old")), new ConnectionStore(),
                currentConnection: alpha);

            Assert.Equal("one", Box(dialog, "LoginBox").Text);
            Assert.Equal("new", Box(dialog, "PasswordBox").Text);
        });
    }

    [Fact]
    public void TheTabsLoginDoesNotFollowToAnotherServer()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("alpha", "two", "p2");
        credentials.SaveCredential("beta", "reader", "beta-password");
        var alpha = Sql("alpha");

        WithStore([alpha, Sql("beta"), Sql("gamma")], () =>
        {
            var dialog = new ConnectionDialog(
                new SessionCredentialService(credentials, "alpha", ("one", "p1")), new ConnectionStore(),
                currentConnection: alpha);
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            var server = Box(dialog, "ServerNameBox");
            Assert.Equal("one", Box(dialog, "LoginBox").Text);

            server.Text = "beta";
            Assert.Equal("reader", Box(dialog, "LoginBox").Text);
            Assert.Equal("beta-password", Box(dialog, "PasswordBox").Text);

            server.Text = "gamma";
            Assert.Equal("", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);

            server.Text = "alpha";
            Assert.Equal("one", Box(dialog, "LoginBox").Text);
            Assert.Equal("p1", Box(dialog, "PasswordBox").Text);
            dialog.Close();
        });
    }

    [Fact]
    public void EnterInTheListOpenedFromItsButtonKeepsWhatWasTyped()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("alpha"), Windows("beta")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("ServerDropdown")!;
            dialog.FindControl<ListBox>("ServerList")!.SelectedItem = "beta";
            Box(dialog, "ServerNameBox").Text = "typed";
            var button = dialog.FindControl<Grid>("ServerNameGrid")!.Children.OfType<Button>().Single();
            button.Focus();
            Press(button);
            Assert.True(popup.IsOpen);
            Assert.Same(button, dialog.FocusManager!.GetFocusedElement());

            Key(dialog, PhysicalKey.Enter);

            Assert.False(popup.IsOpen);
            Assert.Equal("typed", Box(dialog, "ServerNameBox").Text);
            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
        });
    }

    [Fact]
    public void EnterOnAFocusedCancelCancels()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            dialog.FindControl<Button>("CancelButton")!.Focus();

            Key(dialog, PhysicalKey.Enter);

            Assert.False(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
        });
    }

    [Fact]
    public void EnterInTheSettingsDiscardPromptKeepsTheEdits()
    {
        HeadlessUi.Run(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            window.Show();
            Press(window.FindControl<Button>("ResetAllButton")!);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            var prompt = Assert.Single(window.OwnedWindows);
            Assert.Equal("Cancel", (prompt.FocusManager!.GetFocusedElement() as Button)?.Content);

            Key(prompt, PhysicalKey.Enter);

            Assert.False(prompt.IsVisible);
            Assert.True(window.IsVisible);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Press(Assert.Single(window.OwnedWindows).GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Content as string == "Discard"));
        });
    }

    [Theory]
    [InlineData("", "", "", 0, "ServerNameBox")]
    [InlineData("srv", "", "", 0, "ConnectButton")]
    [InlineData("srv", "", "", 1, "LoginBox")]
    [InlineData("srv", "sa", "", 1, "PasswordBox")]
    [InlineData("srv", "sa", "password", 1, "ConnectButton")]
    public void TheFocusStartsOnWhatIsLeftToDo(string server, string login, string password, int auth,
        string expected)
    {
        var credentials = new InMemoryCredentialService();
        ServerConnection[] saved = [];
        if (server.Length > 0)
        {
            var connection = auth == 1 ? Sql(server) : Windows(server);
            saved = [connection];
            if (login.Length > 0)
                credentials.SaveCredential(connection.Id, login, password);
        }

        WithDialog(credentials, saved, dialog =>
        {
            var focused = dialog.FocusManager!.GetFocusedElement() as Control;
            Assert.Equal(expected, focused?.Name);
        });
    }

    [Fact]
    public void EnterConnects()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Box(dialog, "DatabaseInputBox").Focus();

            Key(dialog, PhysicalKey.Enter);

            Assert.False(dialog.IsVisible);
            Assert.NotNull(dialog.ResultConnection);
        });
    }

    [Fact]
    public void EscapeCancels()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Box(dialog, "ServerNameBox").Focus();

            Key(dialog, PhysicalKey.Escape);

            Assert.False(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
        });
    }

    [Fact]
    public void EscapeWhileConnectingCancelsTheAttempt()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var answer = new TaskCompletionSource<List<string>>();
            dialog.ListDatabasesAsync = _ => answer.Task;
            Press(dialog.FindControl<Button>("ConnectButton")!);

            Key(dialog, PhysicalKey.Escape);
            answer.SetResult(["master"]);
            Dispatcher.UIThread.RunJobs();

            Assert.False(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
        });
    }

    [Theory]
    [InlineData("AuthTypeBox")]
    [InlineData("EncryptBox")]
    public void EnterAndEscapeInAnOpenDropDownStayThere(string name)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Press(dialog.FindControl<Button>("TestButton")!);
            var box = dialog.FindControl<ComboBox>(name)!;

            foreach (var key in new[] { PhysicalKey.Enter, PhysicalKey.Escape })
            {
                box.Focus();
                box.IsDropDownOpen = true;
                Dispatcher.UIThread.RunJobs();
                var row = (Control)box.ContainerFromIndex(box.SelectedIndex)!;
                row.Focus();

                Key(TopLevel.GetTopLevel(row)!, key);

                Assert.False(box.IsDropDownOpen);
                Assert.True(dialog.IsVisible);
                Assert.Null(dialog.ResultConnection);
            }
        });
    }

    [Theory]
    [InlineData(PhysicalKey.Enter, "srv")]
    [InlineData(PhysicalKey.Escape, "typed")]
    public void EnterAndEscapeBelongToTheOpenServerList(PhysicalKey key, string expected)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("ServerDropdown")!;
            var list = dialog.FindControl<ListBox>("ServerList")!;
            list.SelectedItem = "srv";
            Box(dialog, "ServerNameBox").Text = "typed";
            popup.IsOpen = true;
            Dispatcher.UIThread.RunJobs();
            var row = (Control)list.ContainerFromIndex(0)!;
            row.Focus();

            Key(TopLevel.GetTopLevel(row)!, key);

            Assert.False(popup.IsOpen);
            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            Assert.Equal(expected, Box(dialog, "ServerNameBox").Text);
        });
    }

    [Fact]
    public void ClickingTheHighlightedSavedServerFillsItsSettings()
    {
        var beta = Windows("beta");
        beta.TrustServerCertificate = true;

        WithDialog(new InMemoryCredentialService(), [Windows("alpha"), beta], dialog =>
        {
            var popup = dialog.FindControl<Popup>("ServerDropdown")!;
            var list = dialog.FindControl<ListBox>("ServerList")!;
            list.SelectedItem = "beta";
            Box(dialog, "ServerNameBox").Text = "typed";
            Trust(dialog).IsChecked = false;

            popup.IsOpen = true;
            Dispatcher.UIThread.RunJobs();
            var row = (Control)list.ContainerFromIndex(list.SelectedIndex)!;
            var top = TopLevel.GetTopLevel(row)!;
            top.UpdateLayout();
            var at = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), top)!.Value;
            top.MouseDown(at, MouseButton.Left);
            top.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.False(popup.IsOpen);
            Assert.Equal("beta", Box(dialog, "ServerNameBox").Text);
            Assert.True(Trust(dialog).IsChecked);
        });
    }

    [Fact]
    public void ALongErrorLeavesTheButtonsInTheWindowAndCanBeCopied()
    {
        var message = string.Join(" ", Enumerable.Repeat("The server was not found or was not accessible.", 40));

        WithDialog(new InMemoryCredentialService(), [Sql("srv")], dialog =>
        {
            Box(dialog, "LoginBox").Text = "sa";
            Box(dialog, "PasswordBox").Text = "password";
            dialog.ListDatabasesAsync = _ => Task.FromException<List<string>>(new InvalidOperationException(message));

            Press(dialog.FindControl<Button>("TestButton")!);
            dialog.UpdateLayout();

            var status = dialog.FindControl<SelectableTextBlock>("StatusText")!;
            var scroll = dialog.FindControl<ScrollViewer>("StatusScroll")!;
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height, "the error does not scroll");

            foreach (var name in new[] { "TestButton", "ConnectButton", "CancelButton" })
            {
                var button = dialog.FindControl<Button>(name)!;
                var bottom = button.TranslatePoint(new Point(0, button.Bounds.Height), dialog)!.Value.Y;
                // The window's margin is 20: a button past it has been pushed out of place.
                Assert.True(bottom <= dialog.ClientSize.Height - 20,
                    $"{name} ends at {bottom} of {dialog.ClientSize.Height}");
                Assert.True(button.Bounds.Height >= 30, $"{name} is {button.Bounds.Height} high");
            }

            // The status has all the room above the buttons, in whole lines (#970).
            Assert.Equal(0, scroll.Viewport.Height % WholeLines.LineHeight, 3);
            var statusBottom = scroll.TranslatePoint(new Point(0, scroll.Bounds.Height), dialog)!.Value.Y;
            var connectTop = dialog.FindControl<Button>("ConnectButton")!.TranslatePoint(default, dialog)!.Value.Y;
            var spare = connectTop - statusBottom - 12;
            Assert.True(spare >= -0.5 && spare < WholeLines.LineHeight, $"{spare} left unused under the status");

            status.SelectAll();
            Assert.Equal(message, status.SelectedText);
        });
    }

    /// <summary>Database is above Test Connection on screen, so Tab reaches it first.</summary>
    [Fact]
    public void TabGoesFromDatabaseToItsListButtonThenTestConnection()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("alpha")], dialog =>
        {
            var test = dialog.FindControl<Button>("TestButton")!;
            Press(test);
            dialog.UpdateLayout();
            Assert.True(Box(dialog, "DatabaseInputBox").Focus());

            Key(dialog, PhysicalKey.Tab);
            Assert.Same(dialog.FindControl<Button>("DatabaseDropdownButton"), dialog.FocusManager!.GetFocusedElement());
            Key(dialog, PhysicalKey.Tab);
            Assert.Same(test, dialog.FocusManager!.GetFocusedElement());
            Key(dialog, PhysicalKey.Tab);
            Assert.Same(dialog.FindControl<SelectableTextBlock>("StatusText"), dialog.FocusManager!.GetFocusedElement());
        });
    }

    [Theory]
    [InlineData(RawInputModifiers.None)]
    [InlineData(RawInputModifiers.Alt)]
    public void DownOpensTheWholeDatabaseListWithTextInTheBox(RawInputModifiers modifiers)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("DatabaseDropdown")!;
            var list = dialog.FindControl<ListBox>("DatabaseList")!;
            var box = Box(dialog, "DatabaseInputBox");
            Press(dialog.FindControl<Button>("TestButton")!);
            box.Text = "Oth";
            box.Focus();

            dialog.KeyPressQwerty(PhysicalKey.ArrowDown, modifiers);
            Dispatcher.UIThread.RunJobs();

            Assert.True(popup.IsOpen);
            Assert.Equal(["master", "Other"], list.Items.Cast<string>());
            Assert.Equal("Oth", box.Text);
        });
    }

    [Fact]
    public void APickFromTheDatabaseListLeavesTheCaretAtTheEndOfTheName()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var box = (TextBox)Box(dialog, "DatabaseInputBox");
            Press(dialog.FindControl<Button>("TestButton")!);
            box.Focus();
            box.Text = "Ot";
            box.CaretIndex = 1;
            Key(dialog, PhysicalKey.ArrowDown);
            var row = dialog.FindControl<ListBox>("DatabaseList")!.ContainerFromIndex(0)!;
            Key(TopLevel.GetTopLevel(row)!, PhysicalKey.Enter);

            Assert.Equal("Other", box.Text);
            Assert.Equal(5, box.CaretIndex);
            Assert.Equal(box.SelectionStart, box.SelectionEnd);
        });
    }

    [Fact]
    public void EnterPicksFromTheOpenDatabaseListAndDoesNotConnect()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("DatabaseDropdown")!;
            var box = Box(dialog, "DatabaseInputBox");
            Press(dialog.FindControl<Button>("TestButton")!);
            box.Focus();
            Key(dialog, PhysicalKey.ArrowDown);
            var list = dialog.FindControl<ListBox>("DatabaseList")!;
            var row = (Control)list.ContainerFromIndex(0)!;
            Assert.True(row.IsFocused);

            // Arrow keys move through the list without choosing.
            Key(TopLevel.GetTopLevel(row)!, PhysicalKey.ArrowDown);
            Assert.True(popup.IsOpen);
            Assert.Equal("", box.Text);
            Key(TopLevel.GetTopLevel(row)!, PhysicalKey.Enter);

            Assert.False(popup.IsOpen);
            Assert.Equal("Other", box.Text);
            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            Assert.True(box.IsFocused);
        });
    }

    [Fact]
    public void EscapeClosesTheDatabaseListAndNotTheDialog()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("DatabaseDropdown")!;
            var box = Box(dialog, "DatabaseInputBox");
            Press(dialog.FindControl<Button>("TestButton")!);
            box.Text = "typed";
            box.Focus();
            Key(dialog, PhysicalKey.ArrowDown);
            var list = dialog.FindControl<ListBox>("DatabaseList")!;
            var row = (Control)list.ContainerFromIndex(0)!;

            Key(TopLevel.GetTopLevel(row)!, PhysicalKey.Escape);

            Assert.False(popup.IsOpen);
            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            Assert.Equal("typed", box.Text);
        });
    }

    [Theory]
    [InlineData(RawInputModifiers.None, "DatabaseDropdownButton")]
    [InlineData(RawInputModifiers.Shift, "ReadOnlyIntentCheckBox")]
    public void TabClosesTheDatabaseListAndMovesOnFromTheBox(RawInputModifiers modifiers, string next)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("DatabaseDropdown")!;
            var box = Box(dialog, "DatabaseInputBox");
            Press(dialog.FindControl<Button>("TestButton")!);
            dialog.UpdateLayout();
            box.Focus();
            Key(dialog, PhysicalKey.ArrowDown);
            var row = (Control)dialog.FindControl<ListBox>("DatabaseList")!.ContainerFromIndex(0)!;
            Assert.True(row.IsFocused);

            TopLevel.GetTopLevel(row)!.KeyPressQwerty(PhysicalKey.Tab, modifiers);
            Dispatcher.UIThread.RunJobs();

            Assert.False(popup.IsOpen);
            Assert.Equal("", box.Text);
            Assert.Same(dialog.FindControl<Control>(next), dialog.FocusManager!.GetFocusedElement());
        });
    }

    [Fact]
    public void ALetterMovesTheDatabaseHighlightWithoutPicking()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("DatabaseDropdown")!;
            var box = Box(dialog, "DatabaseInputBox");
            Press(dialog.FindControl<Button>("TestButton")!);
            box.Focus();
            Key(dialog, PhysicalKey.ArrowDown);
            var list = dialog.FindControl<ListBox>("DatabaseList")!;
            var row = (Control)list.ContainerFromIndex(0)!;

            TopLevel.GetTopLevel(row)!.KeyTextInput("O");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Other", list.SelectedItem);
            Assert.True(popup.IsOpen);
            Assert.Equal("", box.Text);
        });
    }

    [Fact]
    public void ALetterMovesTheSavedServerHighlightWithoutPicking()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("alpha"), Windows("beta")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("ServerDropdown")!;
            var list = dialog.FindControl<ListBox>("ServerList")!;
            popup.IsOpen = true;
            Dispatcher.UIThread.RunJobs();
            var row = (Control)list.ContainerFromIndex(0)!;
            row.Focus();
            var top = TopLevel.GetTopLevel(row)!;

            top.KeyTextInput("b");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("beta", list.SelectedItem);
            Assert.True(popup.IsOpen);
            Assert.Equal("alpha", Box(dialog, "ServerNameBox").Text);

            Key(top, PhysicalKey.Enter);
            Assert.False(popup.IsOpen);
            Assert.Equal("beta", Box(dialog, "ServerNameBox").Text);
        });
    }

    [Fact]
    public void ClickingADatabasePicksIt()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var popup = dialog.FindControl<Popup>("DatabaseDropdown")!;
            Press(dialog.FindControl<Button>("TestButton")!);
            Press(dialog.FindControl<Button>("DatabaseDropdownButton")!);
            var list = dialog.FindControl<ListBox>("DatabaseList")!;
            var row = (Control)list.ContainerFromIndex(1)!;
            var host = TopLevel.GetTopLevel(row)!;
            var at = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), host)!.Value;

            host.MouseDown(at, MouseButton.Left);
            host.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.False(popup.IsOpen);
            Assert.Equal("Other", Box(dialog, "DatabaseInputBox").Text);
        });
    }

    [Fact]
    public void TheErrorGoesWhenTheServerNameChanges()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("alpha"), Windows("beta")], dialog =>
        {
            dialog.ListDatabasesAsync = _ => Task.FromException<List<string>>(new InvalidOperationException("no"));
            var status = dialog.FindControl<TextBlock>("StatusText")!;

            Press(dialog.FindControl<Button>("TestButton")!);
            Assert.Equal("no", status.Text);
            Box(dialog, "ServerNameBox").Text = "ALPHA";
            Assert.Equal("no", status.Text);

            dialog.FindControl<ListBox>("ServerList")!.SelectedItem = "beta";
            Assert.Equal("", status.Text);
        });
    }

    [Fact]
    public void TheEncryptChoiceIsNotCutOff()
    {
        WithDialog(new InMemoryCredentialService(), [], dialog =>
        {
            var box = dialog.FindControl<ComboBox>("EncryptBox")!;
            dialog.UpdateLayout();

            var text = box.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Text == "Encrypt: Mandatory");
            // The headless font gives each character the font size in width.
            Assert.True(text.Bounds.Width >= text.Text!.Length * box.FontSize,
                $"the text has {text.Bounds.Width}");
        });
    }

    [Theory]
    [InlineData(PhysicalKey.Enter)]
    [InlineData(PhysicalKey.Escape)]
    public void AConfirmationStartsOnCancelAndIsNeverAnsweredYesByAKey(PhysicalKey key)
    {
        HeadlessUi.Run(() =>
        {
            var owner = new MainWindow();
            owner.Show();
            var answer = ConfirmationDialog.ShowAsync(owner, "Run Repro", "Run it?");
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(owner.OwnedWindows);
            Assert.Equal("Cancel", (dialog.FocusManager!.GetFocusedElement() as Button)?.Content);

            Key(dialog, key);

            Assert.True(answer.IsCompleted);
            Assert.False(answer.GetAwaiter().GetResult());
            owner.Close();
        });
    }

    [Theory]
    [InlineData(PhysicalKey.Enter, UnsavedChangesChoice.Save)]
    [InlineData(PhysicalKey.Escape, UnsavedChangesChoice.Cancel)]
    public void TheUnsavedChangesPromptAnswersBothKeys(PhysicalKey key, UnsavedChangesChoice expected)
    {
        HeadlessUi.Run(() =>
        {
            var owner = new MainWindow();
            owner.Show();
            var answer = UnsavedChangesDialog.ShowAsync(owner, "Query 1");
            Dispatcher.UIThread.RunJobs();

            Key(Assert.Single(owner.OwnedWindows), key);

            Assert.True(answer.IsCompleted);
            Assert.Equal(expected, answer.GetAwaiter().GetResult());
            owner.Close();
        });
    }

    [Fact]
    public void EscapeClosesSettings()
    {
        HeadlessUi.Run(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Key(window, PhysicalKey.Escape);

            Assert.False(window.IsVisible);
        });
    }

    [Fact]
    public void AWindowsTabLeavesTheLoginFieldsEmptyAndAPickedSqlServerStillGetsItsLogin()
    {
        var credentials = new InMemoryCredentialService();
        // A login this server had before it was saved with Windows authentication.
        credentials.SaveCredential("alpha", "one", "p1");
        credentials.SaveCredential("beta", "reader", "beta-password");
        var alpha = Windows("alpha");

        WithStore([alpha, Sql("beta")], () =>
        {
            var dialog = new ConnectionDialog(
                new SessionCredentialService(credentials, "alpha", null), new ConnectionStore(),
                currentConnection: alpha);
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            var list = dialog.FindControl<ListBox>("ServerList")!;

            dialog.FindControl<ComboBox>("AuthTypeBox")!.SelectedIndex = 1;
            Assert.Equal("", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);

            list.SelectedItem = "beta";
            Assert.Equal("reader", Box(dialog, "LoginBox").Text);
            Assert.Equal("beta-password", Box(dialog, "PasswordBox").Text);

            list.SelectedItem = "alpha";
            Assert.Equal("", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);
            dialog.Close();
        });
    }

    [Fact]
    public void AWindowsTabWhoseServerHasSinceBeenSavedWithALoginGetsThatLogin()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("alpha", "two", "p2");

        // Another tab has switched this server to SQL Server authentication.
        WithStore([Sql("alpha")], () =>
        {
            var dialog = new ConnectionDialog(
                new SessionCredentialService(credentials, "alpha", null), new ConnectionStore(),
                currentConnection: Windows("alpha"));

            Assert.Equal("two", Box(dialog, "LoginBox").Text);
            Assert.Equal("p2", Box(dialog, "PasswordBox").Text);
        });
    }

    [Theory]
    [InlineData("anotherServer")]
    [InlineData("typedDatabase")]
    [InlineData("newList")]
    public void TheDialogStillRecordsPicksAfterAListChangeThatThrew(string change)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("alpha")], dialog =>
        {
            List<string> databases = ["master", "model", "Other"];
            var picker = dialog.FindControl<ListBox>("DatabaseList")!;
            dialog.SelectPreferredDatabase(databases, "alpha", null, false);

            var broken = true;
            picker.SelectionChanged += (_, _) =>
            {
                if (broken) throw new InvalidOperationException("broken list");
            };
            Assert.ThrowsAny<InvalidOperationException>(() =>
            {
                if (change == "anotherServer")
                    Box(dialog, "ServerNameBox").Text = "beta";
                else if (change == "typedDatabase")
                    Box(dialog, "DatabaseInputBox").Text = "Mine";
                else
                    dialog.SelectPreferredDatabase(["model", "Other"], "alpha", "Other", true);
            });
            broken = false;

            // No list the dialog writes comes in between: one that did not throw would reset the flag.
            picker.ItemsSource ??= databases;
            dialog.FindControl<Button>("DatabaseDropdownButton")!.IsEnabled = true;
            Press(dialog.FindControl<Button>("DatabaseDropdownButton")!);
            picker.SelectedItem = "model";
            var row = (Control)picker.ContainerFromItem("model")!;
            row.Focus();
            Key(TopLevel.GetTopLevel(row)!, PhysicalKey.Enter);

            Assert.Equal("model", Box(dialog, "DatabaseInputBox").Text);
            // Typing still counts as typing, and takes the highlight off the list.
            Box(dialog, "DatabaseInputBox").Text = "Elsewhere";
            Assert.Null(picker.SelectedItem);
        });
    }

    [Fact]
    public void QueryStoreForAnotherDatabaseAsksTheSameCheckAsTheButton()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            Offline(session, () => { });
            var asked = new List<string>();
            session.QueryStoreEnabledFetcher = connectionString =>
            {
                asked.Add(connectionString);
                return Task.FromResult<(bool, string?, bool)>((false, "OFF", false));
            };
            HeadlessUi.WaitFor(session.UseConnectionAsync(
                Windows("tcp:127.0.0.1,1"), "master", ["master", "Other"]));

            HeadlessUi.WaitFor(session.OpenQueryStoreForDatabaseAsync("Other"));

            Assert.Equal("Other", new SqlConnectionStringBuilder(Assert.Single(asked)).InitialCatalog);
            window.Close();
        });
    }

    private static Button QueryStoreButton(MainWindow window) =>
        window.GetLogicalDescendants().OfType<Button>()
            .First(b => ToolTip.GetTip(b) as string == "Open a Query Store session");

    /// <summary>Replaces everything a connect asks a server, so nothing opens a connection.</summary>
    private static void Offline(QuerySessionControl session, Action queryStoreChecked)
    {
        session.ServerMetadataFetcher = _ => Task.FromResult(new ServerMetadata());
        session.DatabaseMetadataFetcher = (_, _, _) => Task.FromResult(new DatabaseMetadata());
        session.ServerUtcOffsetFetcher = (_, _) => Task.CompletedTask;
        session.QueryStoreEnabledFetcher = _ =>
        {
            queryStoreChecked();
            return Task.FromResult<(bool, string?, bool)>((false, "OFF", false));
        };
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

    private static ServerConnection Windows(string name) =>
        new() { Id = name, ServerName = name, DisplayName = name };

    private static ServerConnection Sql(string name)
    {
        var connection = Windows(name);
        connection.AuthenticationType = AuthenticationTypes.SqlServer;
        return connection;
    }

    /// <summary>Runs <paramref name="body"/> with these servers saved, the first used last.</summary>
    private static void WithStore(ServerConnection[] saved, Action body)
    {
        HeadlessUi.Run(() =>
        {
            var store = new ConnectionStore();
            // A read that succeeds lifts the block an earlier test's unreadable file left.
            store.Load();
            for (var i = 0; i < saved.Length; i++)
                saved[i].LastConnected = DateTime.Now.AddMinutes(-i);
            store.Save(saved.ToList());

            try
            {
                body();
            }
            finally
            {
                store.Save([]);
            }
        });
    }

    private static void WithDialog(InMemoryCredentialService credentials, ServerConnection[] saved,
        Action<ConnectionDialog> body, ServerConnection? current = null)
    {
        WithStore(saved, () =>
        {
            var dialog = new ConnectionDialog(credentials, new ConnectionStore(), currentConnection: current)
            {
                ListDatabasesAsync = _ => Task.FromResult(new List<string> { "master", "Other" }),
                OpenDatabaseAsync = text => Task.FromResult(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(text).InitialCatalog),
            };
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            body(dialog);
            dialog.Close();
        });
    }

    private static TextBox Box(ConnectionDialog dialog, string name) => dialog.FindControl<TextBox>(name)!;

    private static CheckBox Trust(ConnectionDialog dialog) => dialog.FindControl<CheckBox>("TrustCertBox")!;

    private static void Press(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Key(TopLevel target, PhysicalKey key)
    {
        target.KeyPressQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }
}
