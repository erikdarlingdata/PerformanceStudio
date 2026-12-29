using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The connection dialog's database choice and stored logins follow the server in the box, and
/// the connect handlers report a login that cannot be read. The dialog's connection and database
/// list are replaced, so no server is needed. Serial with the other tests that write the
/// redirected connections.json.
/// </summary>
[Collection("SettingsFileStore serial")]
public class ConnectionDialogStateTests
{
    [Fact]
    public void ADatabaseTypedAfterATestIsTheOneConnectedTo()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Press(dialog, "TestButton");
            Assert.Equal("Other", Databases(dialog).SelectedItem);

            Box(dialog, "DatabaseInputBox").Text = "Sales";
            Assert.Null(Databases(dialog).SelectedItem);

            Press(dialog, "ConnectButton");
            Assert.Equal("Sales", dialog.ResultDatabase);
        }, currentDatabase: "Other", currentServer: "srv");
    }

    [Fact]
    public void AStoreThatCannotBeRead_IsSaidForASqlLogin()
    {
        WithDialog(UnreadableStore.Create(), [Sql("srv")], dialog =>
        {
            Assert.StartsWith(UnreadableStore.Says, Status(dialog));
            Assert.Equal("", Box(dialog, "LoginBox").Text);
        });
    }

    [Fact]
    public void AStoreThatCannotBeRead_DoesNotHoldUpWindowsAuthentication()
    {
        WithDialog(UnreadableStore.Create(), [Windows("srv")], dialog =>
        {
            Assert.Equal("", Status(dialog));

            Press(dialog, "ConnectButton");
            Assert.Equal("srv", dialog.ResultConnection?.ServerName);
        });
    }

    [Fact]
    public void AStoreThatCannotBeRead_LeavesATabTheLoginItOpenedWith()
    {
        var connection = Sql("srv");
        HeadlessUi.Run(() =>
        {
            var store = new ConnectionStore();
            store.Load();
            store.Save([connection]);
            try
            {
                var dialog = new ConnectionDialog(
                    new SessionCredentialService(UnreadableStore.Create(), connection.Id, ("one", "p1")), store,
                    currentConnection: connection);
                dialog.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("one", Box(dialog, "LoginBox").Text);
                Assert.Equal("p1", Box(dialog, "PasswordBox").Text);
                Assert.Equal("", Status(dialog));
                dialog.Close();
            }
            finally
            {
                store.Save([]);
            }
        });
    }

    [Fact]
    public async Task TheMcpTool_SaysThatTheLoginCouldNotBeRead()
    {
        var store = new ConnectionStore();
        store.Load();
        store.Save([Sql("srv")]);
        try
        {
            var answer = await PlanViewer.App.Mcp.McpQueryStoreTools.CheckQueryStore(
                store, UnreadableStore.Create(), "srv", "db", TestContext.Current.CancellationToken);

            Assert.Contains(UnreadableStore.Says, answer);
        }
        finally
        {
            store.Save([]);
        }
    }

    private static string Status(ConnectionDialog dialog) =>
        dialog.FindControl<TextBlock>("StatusText")!.Text ?? "";

    [Fact]
    public void APickedSavedServersDatabaseOutranksTheDialogsOwnChoice()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("first"), Windows("srv", "Sales")], dialog =>
        {
            Press(dialog, "TestButton");

            Pick(dialog, "srv");
            AssertConnectOpensWhatTheBoxShows(dialog, "Sales");
        }, currentDatabase: "Other", currentServer: "srv");
    }

    [Fact]
    public void AUsersPickSurvivesTestingAgain()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Press(dialog, "TestButton");
            PickDatabase(dialog, "Other");
            Press(dialog, "TestButton");
            Press(dialog, "ConnectButton");

            Assert.Equal("Other", dialog.ResultDatabase);
        });
    }

    [Fact]
    public void AUsersPickDoesNotFollowToAnotherServer()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Press(dialog, "TestButton");
            PickDatabase(dialog, "Other");

            Box(dialog, "ServerNameBox").Text = "srv2";
            Assert.Null(Databases(dialog).SelectedItem);
            Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);

            Press(dialog, "ConnectButton");
            Assert.Equal("master", dialog.ResultDatabase);
        });
    }

    [Theory]
    [InlineData("srv", "Other")]
    [InlineData("elsewhere", "Sales")]
    public void TheSessionsDatabaseAppliesToItsOwnServerOnly(string sessionServer, string expected)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Sales")], dialog =>
        {
            Assert.Equal(expected, Box(dialog, "DatabaseInputBox").Text);
            Press(dialog, "ConnectButton");

            Assert.Equal(expected, dialog.ResultDatabase);
            Assert.Equal("Sales", dialog.ResultConnection!.DatabaseName);
        }, currentDatabase: "Other", currentServer: sessionServer);
    }

    [Fact]
    public void PickingASavedServerShowsItsOwnLoginOnly()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("alpha", "sa", "alpha-password");
        var alpha = Sql("alpha");
        alpha.TrustServerCertificate = true;

        WithDialog(credentials, [alpha, Sql("beta")], dialog =>
        {
            Assert.Equal("sa", Box(dialog, "LoginBox").Text);

            Pick(dialog, "beta");

            Assert.Equal("", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);
            Assert.False(dialog.FindControl<CheckBox>("TrustCertBox")!.IsChecked);
        });
    }

    [Fact]
    public void TypingAnotherServerNameBringsThatServersSettings()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("alpha", "sa", "alpha-password");
        credentials.SaveCredential("beta", "reader", "beta-password");
        var alpha = Sql("alpha", "Sales");
        alpha.TrustServerCertificate = true;
        alpha.ApplicationIntentReadOnly = true;
        alpha.EncryptMode = "Optional";

        WithDialog(credentials, [alpha, Sql("beta")], dialog =>
        {
            var server = Box(dialog, "ServerNameBox");

            server.Text = "beta";
            Assert.Equal("reader", Box(dialog, "LoginBox").Text);
            Assert.Equal("beta-password", Box(dialog, "PasswordBox").Text);
            AssertDefaultOptions(dialog);

            server.Text = "alpha";
            server.Text = "unknown";
            Assert.Equal("", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);
            AssertDefaultOptions(dialog);
        });
    }

    [Fact]
    public void WhatTheUserTypedStaysWhenTheServerNameChanges()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("alpha", "sa", "alpha-password");
        credentials.SaveCredential("beta", "reader", "beta-password");

        WithDialog(credentials, [Sql("alpha"), Sql("beta")], dialog =>
        {
            Box(dialog, "LoginBox").Text = "me";
            Box(dialog, "DatabaseInputBox").Text = "Mine";

            Box(dialog, "ServerNameBox").Text = "beta";

            Assert.Equal("me", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);
            Assert.Equal("Mine", Box(dialog, "DatabaseInputBox").Text);
        });
    }

    [Fact]
    public void ASavedServerNameInAnotherCaseKeepsItsId()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("Alpha", "sa", "old-password");

        WithDialog(credentials, [Sql("Alpha")], dialog =>
        {
            Box(dialog, "ServerNameBox").Text = "alpha";
            Box(dialog, "PasswordBox").Text = "new-password";
            Press(dialog, "ConnectButton");

            Assert.Equal("Alpha", dialog.ResultConnection!.Id);
            Assert.Equal(("sa", "new-password"), credentials.GetCredential("Alpha"));
        });
    }

    [Fact]
    public void ARefusedLoginSaveKeepsTheDialogOpen()
    {
        WithDialog(new RefusingCredentialService(), [], dialog =>
        {
            Box(dialog, "ServerNameBox").Text = "srv";
            dialog.FindControl<ComboBox>("AuthTypeBox")!.SelectedIndex = 1;
            Box(dialog, "LoginBox").Text = "sa";
            Box(dialog, "PasswordBox").Text = "password";

            Press(dialog, "ConnectButton");

            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            Assert.Contains("could not be stored", dialog.FindControl<TextBlock>("StatusText")!.Text);
        });
    }

    [Fact]
    public void APlanTabReportsALoginItCannotRead()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            viewer.SetConnectionServices(new InMemoryCredentialService(), new ConnectionStore());

            viewer.AdoptConnection(Sql("srv"), "master", ["master"]);

            Assert.Null(viewer.ConnectionString);
            Assert.Contains("credentials are missing", viewer.FindControl<TextBlock>("PlanServerLabel")!.Text);
        });
    }

    [Fact]
    public void ASessionReportsALoginItCannotRead()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();

            var connected = session.UseConnectionAsync(Sql("no-stored-login"), "master", ["master"])
                .GetAwaiter().GetResult();

            Assert.False(connected);
            Assert.Contains("credentials are missing", session.FindControl<TextBlock>("StatusText")!.Text);
            window.Close();
        });
    }

    [Fact]
    public void AQueryStoreDatabasePickReportsALoginItCannotRead()
    {
        HeadlessUi.Run(() =>
        {
            var credentials = new InMemoryCredentialService();
            credentials.SaveCredential("tcp:127.0.0.1,1", "sa", "password");
            var grid = new QueryStoreGridControl(Sql("tcp:127.0.0.1,1"), credentials, new ServerUtcOffset(),
                "master", ["master", "Other"]);
            credentials.DeleteCredential("tcp:127.0.0.1,1");
            var picker = grid.FindControl<ComboBox>("QsDatabaseBox")!;

            picker.SelectedItem = "Other";

            Assert.Contains("credentials are missing", grid.FindControl<TextBlock>("StatusText")!.Text);
            Assert.Equal("master", picker.SelectedItem);
        });
    }

    [Theory]
    [InlineData("TestButton")]
    [InlineData("ConnectButton")]
    public void OnceTheFieldsAreUsedAnotherServerNameResetsThem(string button)
    {
        WithDialog(new InMemoryCredentialService(), [], dialog =>
        {
            dialog.ListDatabasesAsync = _ => Task.FromException<List<string>>(new InvalidOperationException("no"));
            var server = Box(dialog, "ServerNameBox");
            server.Text = "alpha";
            TypeSqlFields(dialog);

            Press(dialog, button);

            server.Text = "ALPHA";
            Assert.Equal("sa", Box(dialog, "LoginBox").Text);
            Assert.True(dialog.FindControl<CheckBox>("TrustCertBox")!.IsChecked);

            server.Text = "beta";
            Assert.Equal("", Box(dialog, "LoginBox").Text);
            Assert.Equal("", Box(dialog, "PasswordBox").Text);
            Assert.Equal(1, dialog.FindControl<ComboBox>("AuthTypeBox")!.SelectedIndex);
            AssertDefaultOptions(dialog);
        });
    }

    [Fact]
    public void OnceTheFieldsAreUsedASavedServerNameBringsItsOwnValues()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("beta", "reader", "beta-password");

        WithDialog(credentials, [Sql("beta", "Sales")], dialog =>
        {
            var server = Box(dialog, "ServerNameBox");
            server.Text = "alpha";
            TypeSqlFields(dialog);
            Press(dialog, "TestButton");

            server.Text = "beta";

            Assert.Equal("reader", Box(dialog, "LoginBox").Text);
            Assert.Equal("beta-password", Box(dialog, "PasswordBox").Text);
            Assert.Equal("Sales", Box(dialog, "DatabaseInputBox").Text);
        });
    }

    [Fact]
    public void ASavedServerNameBringsItsOwnSecurityOptions()
    {
        var beta = Windows("beta");
        beta.ApplicationIntentReadOnly = true;
        beta.EncryptMode = "Strict";

        WithDialog(new InMemoryCredentialService(), [Windows("alpha"), beta], dialog =>
        {
            var trust = dialog.FindControl<CheckBox>("TrustCertBox")!;
            var readOnly = dialog.FindControl<CheckBox>("ReadOnlyIntentCheckBox")!;
            var encrypt = dialog.FindControl<ComboBox>("EncryptBox")!;
            trust.IsChecked = true;
            encrypt.SelectedIndex = 1;

            Box(dialog, "ServerNameBox").Text = "beta";

            Assert.False(trust.IsChecked);
            Assert.True(readOnly.IsChecked);
            Assert.Equal(2, encrypt.SelectedIndex);

            trust.IsChecked = true;
            Box(dialog, "ServerNameBox").Text = "BETA";
            Assert.True(trust.IsChecked);

            Box(dialog, "ServerNameBox").Text = "unknown";
            Assert.False(readOnly.IsChecked);
            Assert.Equal(0, encrypt.SelectedIndex);
        });
    }

    [Theory]
    [InlineData("TestButton", false)]
    [InlineData("TestButton", true)]
    [InlineData("ConnectButton", false)]
    public void AResultForAServerNoLongerInTheBoxIsDropped(string button, bool fails)
    {
        WithDialog(new InMemoryCredentialService(), [], dialog =>
        {
            var answer = new TaskCompletionSource<List<string>>();
            dialog.ListDatabasesAsync = _ => answer.Task;
            var server = Box(dialog, "ServerNameBox");
            server.Text = "alpha";
            Press(dialog, button);

            server.Text = "beta";
            if (fails)
                answer.SetException(new InvalidOperationException("alpha failed"));
            else
                answer.SetResult(["master"]);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("", dialog.FindControl<TextBlock>("StatusText")!.Text ?? "");
            Assert.Null(Databases(dialog).ItemsSource);
            Assert.Null(dialog.ResultConnection);
            Assert.True(dialog.IsVisible);
            Assert.True(dialog.FindControl<Button>("TestButton")!.IsEnabled);
        });
    }

    [Fact]
    public void UndoDoesNotBringBackAnotherServersLogin()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("alpha", "sa", "alpha-password");
        credentials.SaveCredential("beta", "reader", "beta-password");

        WithDialog(credentials, [Sql("alpha"), Sql("beta")], dialog =>
        {
            Pick(dialog, "beta");

            Box(dialog, "LoginBox").Undo();
            Box(dialog, "PasswordBox").Undo();

            Assert.Equal("reader", Box(dialog, "LoginBox").Text);
            Assert.Equal("beta-password", Box(dialog, "PasswordBox").Text);
        });
    }

    [Theory]
    [InlineData(AuthenticationTypes.SqlServer, "one", "one")]
    [InlineData(AuthenticationTypes.EntraMFA, "one", "one")]
    [InlineData(AuthenticationTypes.EntraMFA, "", "")]
    public void TheLoginAConnectionOpenedWithOutlastsALaterSave(string auth, string login, string expected)
    {
        var credentials = new InMemoryCredentialService();
        var saved = Windows("srv");
        saved.AuthenticationType = auth;
        credentials.SaveCredential("srv", "earlier", "p0");

        WithDialog(credentials, [saved], dialog =>
        {
            Box(dialog, "LoginBox").Text = login;
            Box(dialog, "PasswordBox").Text = "p1";
            Press(dialog, "ConnectButton");
            credentials.SaveCredential("srv", "two", "p2");

            var text = dialog.ResultConnection!.GetConnectionString(dialog.ResultCredentials, "master");

            Assert.Equal(expected, new SqlConnectionStringBuilder(text).UserID);
        });
    }

    [Fact]
    public void TheDialogReadsAndWritesTheRealStore()
    {
        var credentials = new InMemoryCredentialService();
        credentials.SaveCredential("srv", "two", "p2");

        WithDialog(new SessionCredentialService(credentials, "srv", ("one", "p1")), [Sql("srv")], dialog =>
        {
            Assert.Equal("two", Box(dialog, "LoginBox").Text);
        });
    }

    [Fact]
    public void ASessionKeepsTheLoginItOpenedWith()
    {
        HeadlessUi.Run(() =>
        {
            var credentials = new InMemoryCredentialService();
            var connection = Sql("tcp:127.0.0.1,1");
            var session = new QuerySessionControl(credentials, new ConnectionStore());
            var connect = session.UseConnectionAsync(connection, "master", ["master", "Other"],
                new SessionCredentialService(credentials, connection.Id, ("one", "p1")));
            HeadlessUi.WaitFor(connect);
            credentials.SaveCredential(connection.Id, "two", "p2");

            var viewer = new PlanViewerControl { SourceDatabase = "Other" };
            var target = session.ResolveExecutionTarget(viewer).ConnectionString;
            var grid = session.NewQueryStoreGrid("master", ["master"], supportsWaitStats: false);
            var gridText = (string)typeof(QueryStoreGridControl)
                .GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(grid)!;

            Assert.Equal("one", new SqlConnectionStringBuilder(target).UserID);
            Assert.Equal("one", new SqlConnectionStringBuilder(gridText).UserID);
        });
    }

    [Fact]
    public void ATypedNameIsTheDatabaseTheTestAndTheConnectOpen()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var opened = Record(dialog);
            Box(dialog, "DatabaseInputBox").Text = "jitdb";

            Press(dialog, "TestButton");
            AssertConnectOpensWhatTheBoxShows(dialog, "jitdb");

            Assert.Equal(["jitdb", "jitdb"], opened);
            Assert.Equal("jitdb", dialog.ResultConnection!.DatabaseName);
        });
    }

    [Theory]
    [InlineData("", "master")]
    [InlineData("jitdb", "jitdb")]
    public void APickIsWhatConnectOpensAndNeverWhatItConnectsThroughOrSaves(string typed, string through)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var opened = Record(dialog);
            if (typed.Length > 0)
                Box(dialog, "DatabaseInputBox").Text = typed;
            Press(dialog, "TestButton");

            PickDatabase(dialog, "Sales");
            Assert.Equal("Sales", Box(dialog, "DatabaseInputBox").Text);
            Press(dialog, "ConnectButton");

            Assert.Equal([through, through], opened);
            Assert.Equal("Sales", dialog.ResultDatabase);
            Assert.Equal(typed.Length > 0 ? typed : null, dialog.ResultConnection!.DatabaseName);
            Assert.Equal(typed.Length > 0 ? [typed, "master", "Other", "Sales"] : ["master", "Other", "Sales"],
                dialog.ResultDatabases);
        });
    }

    [Fact]
    public void AfterABadNameTheListStillOpensAndAPickConnectsThroughTheListedName()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var opened = new List<string>();
            dialog.ListDatabasesAsync = text =>
            {
                opened.Add(new SqlConnectionStringBuilder(text).InitialCatalog);
                return opened[^1] == "bad"
                    ? Task.FromException<List<string>>(new InvalidOperationException("no"))
                    : Task.FromResult(new List<string> { "master", "Other", "Sales" });
            };
            Press(dialog, "TestButton");
            Box(dialog, "DatabaseInputBox").Text = "bad";
            Press(dialog, "ConnectButton");
            Assert.True(dialog.IsVisible);
            Assert.True(dialog.FindControl<Button>("DatabaseDropdownButton")!.IsEnabled);

            PickDatabase(dialog, "Sales");
            Press(dialog, "ConnectButton");

            Assert.Equal(["master", "bad", "master"], opened);
            Assert.Equal("Sales", dialog.ResultDatabase);
            Assert.Null(dialog.ResultConnection!.DatabaseName);
        });
    }

    [Theory]
    [InlineData("TestButton")]
    [InlineData("ConnectButton")]
    public void AShownDatabaseTheServerDoesNotHaveIsSaidBeforeConnectCloses(string button)
    {
        var credentials = new InMemoryCredentialService();

        WithDialog(credentials, [], dialog =>
        {
            Box(dialog, "ServerNameBox").Text = "srv";
            dialog.FindControl<ComboBox>("AuthTypeBox")!.SelectedIndex = 1;
            Box(dialog, "LoginBox").Text = "sa";
            Box(dialog, "PasswordBox").Text = "password";
            Assert.Equal("Gone", Box(dialog, "DatabaseInputBox").Text);

            Press(dialog, button);

            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            Assert.Equal("Gone is not in this server's database list. Connect will open master.",
                dialog.FindControl<TextBlock>("StatusText")!.Text);
            Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);
            Assert.Empty(new ConnectionStore().Load());
            Assert.Null(credentials.GetCredential("srv"));

            Press(dialog, "ConnectButton");

            Assert.False(dialog.IsVisible);
            Assert.Equal("master", dialog.ResultDatabase);
            Assert.Single(new ConnectionStore().Load());
        }, currentDatabase: "Gone", currentServer: "srv");
    }

    /// <summary>What opens is the name that was in the box, so no key can change it meanwhile.</summary>
    [Fact]
    public void TheDatabaseBoxTakesNoKeysWhileConnectRuns()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var list = new TaskCompletionSource<List<string>>();
            var open = new TaskCompletionSource<string>();
            dialog.ListDatabasesAsync = _ => list.Task;
            dialog.OpenDatabaseAsync = _ => open.Task;
            var box = Box(dialog, "DatabaseInputBox");
            box.Focus();
            dialog.KeyTextInput("Sales");
            Press(dialog, "ConnectButton");

            void TryToChange()
            {
                box.Focus();
                box.CaretIndex = 0;
                dialog.KeyTextInput("x");
                dialog.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
                dialog.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Sales", box.Text);
            }

            TryToChange();
            list.SetResult(["master", "sales"]);
            Dispatcher.UIThread.RunJobs();
            TryToChange();
            open.SetException(new InvalidOperationException("no"));
            Dispatcher.UIThread.RunJobs();

            Assert.True(dialog.IsVisible);
            box.CaretIndex = 0;
            dialog.KeyTextInput("x");
            Assert.Equal("xSales", box.Text);
        });
    }

    /// <summary>Another server's fields are the user's to fill in, also while the first one is still tried.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheDatabaseBoxTakesKeysOnceTheUserMovesToAnotherServer(bool pickSaved)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv"), Windows("beta")], dialog =>
        {
            var list = new TaskCompletionSource<List<string>>();
            dialog.ListDatabasesAsync = _ => list.Task;
            var box = Box(dialog, "DatabaseInputBox");
            Press(dialog, "ConnectButton");
            Assert.True(box.IsReadOnly);

            if (pickSaved)
                Pick(dialog, "beta");
            else
                Box(dialog, "ServerNameBox").Text = "gamma";
            box.Focus();
            dialog.KeyTextInput("Sales");
            Assert.Equal("Sales", box.Text);

            list.SetResult(["master"]);
            Dispatcher.UIThread.RunJobs();
            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            Assert.Equal("Sales", box.Text);
            Assert.True(dialog.FindControl<Button>("ConnectButton")!.IsEnabled);
        });
    }

    /// <summary>A pick of the same saved server fills the fields again, so the attempt with the old ones ends.</summary>
    [Fact]
    public void PickingTheSameServerWhileItsDatabaseOpensStopsConnect()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Other")], dialog =>
        {
            var open = new TaskCompletionSource<string>();
            dialog.OpenDatabaseAsync = _ => open.Task;
            var box = Box(dialog, "DatabaseInputBox");
            Press(dialog, "TestButton");
            PickDatabase(dialog, "Sales");
            Press(dialog, "ConnectButton");
            Assert.True(box.IsReadOnly);

            Pick(dialog, "srv");
            Assert.Equal("Other", box.Text);
            Assert.False(box.IsReadOnly);
            open.SetResult("Sales");
            Dispatcher.UIThread.RunJobs();

            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            Assert.Equal("Other", box.Text);
        });
    }

    [Theory]
    [InlineData("Sa", "Sales")]
    [InlineData("oth", "Other")]
    [InlineData("zzz", "master")]
    public void TheListOpensOnTheFirstNameThatStartsWithTheText(string typed, string expected)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Press(dialog, "TestButton");
            Box(dialog, "DatabaseInputBox").Text = typed;

            Press(dialog, "DatabaseDropdownButton");

            Assert.Equal(expected, Databases(dialog).SelectedItem);
            Assert.Equal(typed, Box(dialog, "DatabaseInputBox").Text);
        });
    }

    [Theory]
    [InlineData(4060, false, true)]
    [InlineData(916, false, true)]
    [InlineData(4060, true, false)]
    [InlineData(18456, false, false)]
    [InlineData(null, false, false)]
    public void ARefusedMasterSaysToTypeTheDatabaseName(int? sqlError, bool nameEntered, bool hinted)
    {
        var message = ConnectionDialog.OpenFailureMessage("Refused.", sqlError, nameEntered);

        Assert.Equal(
            hinted ? "Refused. If this login cannot open master, type the database name." : "Refused.",
            message);
    }

    [Fact]
    public void ANameTypedAfterAPickWins()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Press(dialog, "TestButton");
            PickDatabase(dialog, "Other");

            Box(dialog, "DatabaseInputBox").Text = "Unlisted";
            Press(dialog, "ConnectButton");

            Assert.Equal("Unlisted", dialog.ResultDatabase);
        });
    }

    [Fact]
    public void ADatabaseTheDialogChoseIsShownButNotOpenedThroughOrSaved()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var opened = Record(dialog);
            Assert.Equal("Other", Box(dialog, "DatabaseInputBox").Text);
            Press(dialog, "TestButton");
            AssertConnectOpensWhatTheBoxShows(dialog, "Other");

            Assert.Equal(["master", "master"], opened);
            Assert.Null(dialog.ResultConnection!.DatabaseName);
        }, currentDatabase: "Other", currentServer: "srv");
    }

    [Fact]
    public void ASavedConnectionsDatabaseShowsInTheBox()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Sales")], dialog =>
        {
            Assert.Equal("Sales", Box(dialog, "DatabaseInputBox").Text);
        });
    }

    [Fact]
    public void ANameFromTheListGoesWithTheListAndTheEnteredOneComesBack()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Sales")], dialog =>
        {
            Press(dialog, "TestButton");
            PickDatabase(dialog, "Other");

            // The same saved server again: all of its settings, so the pick goes.
            Pick(dialog, "srv");
            Assert.Equal("Sales", Box(dialog, "DatabaseInputBox").Text);
            Press(dialog, "ConnectButton");

            Assert.Equal("Sales", dialog.ResultDatabase);
        });
    }

    [Fact]
    public void TheDatabaseListButtonWaitsForAList()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var button = dialog.FindControl<Button>("DatabaseDropdownButton")!;
            Assert.False(button.IsEnabled);
            Assert.Equal("Test the connection to list its databases", ToolTip.GetTip(button));

            Press(dialog, "TestButton");
            Assert.True(button.IsEnabled);
            Assert.Null(ToolTip.GetTip(button));

            dialog.ListDatabasesAsync = _ => Task.FromException<List<string>>(new InvalidOperationException("no"));
            Press(dialog, "TestButton");
            Assert.True(button.IsEnabled);

            Box(dialog, "ServerNameBox").Text = "elsewhere";
            Assert.False(button.IsEnabled);
            Press(dialog, "TestButton");
            Assert.False(button.IsEnabled);
        });
    }

    [Fact]
    public void MasterByDefaultLeavesTheBoxEmpty()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Press(dialog, "TestButton");
            Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);
            Press(dialog, "ConnectButton");

            Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);
            Assert.Equal("master", dialog.ResultDatabase);
        });
    }

    [Fact]
    public void ASessionDatabaseTheServerDoesNotHaveGivesWayToTheSavedOne()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Sales")], dialog =>
        {
            Assert.Equal("Gone", Box(dialog, "DatabaseInputBox").Text);
            Press(dialog, "TestButton");

            AssertConnectOpensWhatTheBoxShows(dialog, "Sales");
        }, currentDatabase: "Gone", currentServer: "srv");
    }

    [Fact]
    public void TheSessionsDatabaseLeavesAndReturnsWithItsServer()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Sales")], dialog =>
        {
            Box(dialog, "ServerNameBox").Text = "elsewhere";
            Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);

            Box(dialog, "ServerNameBox").Text = "srv";
            AssertConnectOpensWhatTheBoxShows(dialog, "Other");
            Assert.Equal("Sales", dialog.ResultConnection!.DatabaseName);
        }, currentDatabase: "Other", currentServer: "srv");
    }

    [Fact]
    public void APickShowsAgainWhenItsServerComesBack()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Sales")], dialog =>
        {
            Press(dialog, "TestButton");
            PickDatabase(dialog, "Other");

            Box(dialog, "ServerNameBox").Text = "elsewhere";
            Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);
            Box(dialog, "ServerNameBox").Text = "srv";

            AssertConnectOpensWhatTheBoxShows(dialog, "Other");
        });
    }

    [Fact]
    public void AnEmptiedBoxOpensMasterAndNotTheSessionsDatabase()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            Box(dialog, "DatabaseInputBox").Text = "";
            Press(dialog, "TestButton");
            Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);
            Press(dialog, "ConnectButton");

            Assert.Equal("master", dialog.ResultDatabase);
        }, currentDatabase: "Other", currentServer: "srv");
    }

    [Fact]
    public void ANameTypedWhileATestRunsStays()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var answer = new TaskCompletionSource<List<string>>();
            dialog.ListDatabasesAsync = _ => answer.Task;
            Press(dialog, "TestButton");

            Box(dialog, "DatabaseInputBox").Text = "Mine";
            answer.SetResult(["master", "Other"]);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Mine", Box(dialog, "DatabaseInputBox").Text);
        }, currentDatabase: "Other", currentServer: "srv");
    }

    [Theory]
    [InlineData("ServerNameBox", "Saved servers")]
    [InlineData("DatabaseInputBox", "Databases")]
    public void AListButtonHasTheColoursOfItsTextBox(string boxName, string buttonName)
    {
        WithDialog(new InMemoryCredentialService(), [], dialog =>
        {
            var box = Box(dialog, boxName);
            var button = ((Grid)box.Parent!).Children.OfType<Button>().Single();
            Assert.Equal(buttonName, AutomationProperties.GetName(button));

            Assert.Same(box.Background, button.Background);
            Assert.Same(box.BorderBrush, button.BorderBrush);
        });
    }

    /// <summary>#1056: a case-sensitive server can hold two names that differ only in case.</summary>
    [Theory]
    [InlineData("Sales")]
    [InlineData("sales")]
    public void APickOfTwoNamesThatDifferInCaseIsTheOneThatOpens(string pick)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            dialog.ListDatabasesAsync = _ => Task.FromResult(new List<string> { "master", "Sales", "sales" });
            Press(dialog, "TestButton");
            PickDatabase(dialog, pick);

            // The list opens again on the one that was picked.
            dialog.FindControl<Button>("DatabaseDropdownButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(pick, Databases(dialog).SelectedItem);

            AssertConnectOpensWhatTheBoxShows(dialog, pick);
        });
    }

    /// <summary>The saved name is one of the two and the session is on the other, which opens.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheBoxShowsTheSessionsDatabaseWhenTheSavedNameDiffersInCase(bool testFirst)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv", "Sales")], dialog =>
        {
            dialog.ListDatabasesAsync = _ => Task.FromResult(new List<string> { "master", "Sales", "sales" });
            if (testFirst)
                Press(dialog, "TestButton");

            AssertConnectOpensWhatTheBoxShows(dialog, "sales");
        }, currentDatabase: "sales", currentServer: "srv");
    }

    /// <summary>
    /// On a server that ignores case, the name in the box opens the listed database, and the
    /// callers get the listed name, which their database boxes select.
    /// </summary>
    [Fact]
    public void ATypedNameInAnotherCaseStillFindsTheOnlyMatch()
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var asked = new List<string>();
            dialog.OpenDatabaseAsync = async text =>
            {
                asked.Add(await Opens(text));
                return "Sales";
            };
            Box(dialog, "DatabaseInputBox").Text = "SALES";
            Press(dialog, "ConnectButton");
            Assert.Equal(["SALES"], asked);
            Assert.Equal("Sales", dialog.ResultDatabase);
            Assert.Equal(["master", "Other", "Sales"], dialog.ResultDatabases);
        });
    }

    /// <summary>
    /// The session's database went offline, and the list still has the one whose name differs in
    /// case. The server is asked for the name in the box, and its refusal is shown.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOfflineDatabaseDoesNotGiveWayToTheOneInAnotherCase(bool testFirst)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var asked = new List<string>();
            dialog.ListDatabasesAsync = _ => Task.FromResult(new List<string> { "master", "Sales" });
            dialog.OpenDatabaseAsync = async text =>
            {
                asked.Add(await Opens(text));
                return asked[^1] == "sales" ? throw new InvalidOperationException("reason 942") : asked[^1];
            };
            if (testFirst)
                Press(dialog, "TestButton");
            Press(dialog, "ConnectButton");

            Assert.Equal(["sales"], asked);
            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultDatabase);
            Assert.Equal("sales", Box(dialog, "DatabaseInputBox").Text);
            Assert.Contains("reason 942", dialog.FindControl<TextBlock>("StatusText")!.Text);
        }, currentDatabase: "sales", currentServer: "srv");
    }

    /// <summary>#1056: the server lists databases that the login cannot enter.</summary>
    [Fact]
    public void ADatabaseTheLoginCannotOpenKeepsTheDialogOpenWithTheFormAsItWas()
    {
        var credentials = new InMemoryCredentialService();
        WithDialog(credentials, [], dialog =>
        {
            var tried = new List<string>();
            dialog.OpenDatabaseAsync = text =>
            {
                var opening = new SqlConnectionStringBuilder(text);
                Assert.Equal("password", opening.Password);
                tried.Add(opening.InitialCatalog);
                return tried[^1] == "Sales"
                    ? Task.FromException<string>(new InvalidOperationException("reason 916"))
                    : Opens(text);
            };
            Box(dialog, "ServerNameBox").Text = "srv";
            dialog.FindControl<ComboBox>("AuthTypeBox")!.SelectedIndex = 1;
            Box(dialog, "LoginBox").Text = "sa";
            Box(dialog, "PasswordBox").Text = "password";
            Press(dialog, "TestButton");
            Assert.Empty(tried);
            PickDatabase(dialog, "Sales");

            Press(dialog, "ConnectButton");

            Assert.True(dialog.IsVisible);
            Assert.Null(dialog.ResultConnection);
            var status = dialog.FindControl<TextBlock>("StatusText")!.Text;
            Assert.Contains("Sales", status);
            Assert.Contains("reason 916", status);
            Assert.Equal("Sales", Box(dialog, "DatabaseInputBox").Text);
            Assert.Equal("password", Box(dialog, "PasswordBox").Text);
            Assert.Empty(new ConnectionStore().Load());
            Assert.Null(credentials.GetCredential("srv"));
            Assert.True(dialog.FindControl<Button>("ConnectButton")!.IsEnabled);
            Assert.True(dialog.FindControl<Button>("DatabaseDropdownButton")!.IsEnabled);

            PickDatabase(dialog, "Other");
            Press(dialog, "ConnectButton");

            Assert.False(dialog.IsVisible);
            Assert.Equal("Other", dialog.ResultDatabase);
            Assert.Equal(["Sales", "Other"], tried);
        });
    }

    /// <summary>
    /// A contained user or an Azure SQL Database login enters one database only. It is open
    /// already, so nothing is opened a second time.
    /// </summary>
    [Theory]
    [InlineData("Mine")]
    [InlineData("")]
    public void TheDatabaseTheListWasReadThroughIsNotOpenedTwice(string typed)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            dialog.OpenDatabaseAsync = _ => Task.FromException<string>(new InvalidOperationException("no"));
            Box(dialog, "DatabaseInputBox").Text = typed;
            Press(dialog, "ConnectButton");
            Assert.Equal(typed.Length > 0 ? typed : "master", dialog.ResultDatabase);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhileTheDatabaseOpensNoOtherCanBePickedAndLeavingStopsConnect(bool leave)
    {
        WithDialog(new InMemoryCredentialService(), [Windows("srv")], dialog =>
        {
            var answer = new TaskCompletionSource<string>();
            dialog.OpenDatabaseAsync = _ => answer.Task;
            Press(dialog, "TestButton");
            PickDatabase(dialog, "Sales");
            Press(dialog, "ConnectButton");
            Assert.False(dialog.FindControl<Button>("DatabaseDropdownButton")!.IsEnabled);
            Assert.False(dialog.FindControl<Button>("ConnectButton")!.IsEnabled);

            if (leave)
                Box(dialog, "ServerNameBox").Text = "another";
            answer.SetResult("Sales");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(leave, dialog.IsVisible);
            Assert.Equal(leave ? null : "Sales", dialog.ResultDatabase);
            if (leave)
                Assert.False(dialog.FindControl<Button>("DatabaseDropdownButton")!.IsEnabled);
        });
    }

    private static void AssertConnectOpensWhatTheBoxShows(ConnectionDialog dialog, string expected)
    {
        Assert.Equal(expected, Box(dialog, "DatabaseInputBox").Text);
        Press(dialog, "ConnectButton");
        Assert.Equal(expected, dialog.ResultDatabase);
    }

    /// <summary>The database each connection the dialog opens asks for.</summary>
    private static List<string> Record(ConnectionDialog dialog)
    {
        var opened = new List<string>();
        dialog.ListDatabasesAsync = text =>
        {
            opened.Add(new SqlConnectionStringBuilder(text).InitialCatalog);
            return Task.FromResult(new List<string> { "master", "Other", "Sales" });
        };
        return opened;
    }

    private static void TypeSqlFields(ConnectionDialog dialog)
    {
        dialog.FindControl<ComboBox>("AuthTypeBox")!.SelectedIndex = 1;
        Box(dialog, "LoginBox").Text = "sa";
        Box(dialog, "PasswordBox").Text = "password";
        Box(dialog, "DatabaseInputBox").Text = "Mine";
        dialog.FindControl<CheckBox>("TrustCertBox")!.IsChecked = true;
    }

    private static ServerConnection Windows(string name, string? database = null) => new()
    {
        Id = name,
        ServerName = name,
        DisplayName = name,
        DatabaseName = database,
    };

    private static ServerConnection Sql(string name, string? database = null)
    {
        var connection = Windows(name, database);
        connection.AuthenticationType = AuthenticationTypes.SqlServer;
        return connection;
    }

    /// <summary>Shows a dialog over exactly these saved servers, the first the most recent.</summary>
    private static void WithDialog(ICredentialService credentials, ServerConnection[] saved,
        Action<ConnectionDialog> body, string? currentDatabase = null, string? currentServer = null)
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
                var dialog = new ConnectionDialog(credentials, store, currentDatabase, currentServer)
                {
                    ListDatabasesAsync = _ => Task.FromResult(new List<string> { "master", "Other", "Sales" }),
                    OpenDatabaseAsync = Opens,
                };
                dialog.Show();
                Dispatcher.UIThread.RunJobs();
                body(dialog);
                dialog.Close();
            }
            finally
            {
                store.Save([]);
            }
        });
    }

    /// <summary>A server that opens every database under the name it was asked for.</summary>
    private static Task<string> Opens(string connectionString) =>
        Task.FromResult(new SqlConnectionStringBuilder(connectionString).InitialCatalog);

    private static TextBox Box(ConnectionDialog dialog, string name) => dialog.FindControl<TextBox>(name)!;

    private static ListBox Databases(ConnectionDialog dialog) => dialog.FindControl<ListBox>("DatabaseList")!;

    /// <summary>Picks from the open database list with Enter, as a user does.</summary>
    private static void PickDatabase(ConnectionDialog dialog, string database)
    {
        dialog.FindControl<Button>("DatabaseDropdownButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var list = Databases(dialog);
        list.SelectedItem = database;
        var row = (Control)list.ContainerFromItem(database)!;
        row.Focus();
        TopLevel.GetTopLevel(row)!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Pick(ConnectionDialog dialog, string server) =>
        dialog.FindControl<ListBox>("ServerList")!.SelectedItem = server;

    private static void Press(ConnectionDialog dialog, string button)
    {
        dialog.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertDefaultOptions(ConnectionDialog dialog)
    {
        Assert.False(dialog.FindControl<CheckBox>("TrustCertBox")!.IsChecked);
        Assert.False(dialog.FindControl<CheckBox>("ReadOnlyIntentCheckBox")!.IsChecked);
        Assert.Equal(0, dialog.FindControl<ComboBox>("EncryptBox")!.SelectedIndex);
        Assert.Equal("", Box(dialog, "DatabaseInputBox").Text);
    }

    private sealed class RefusingCredentialService : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
