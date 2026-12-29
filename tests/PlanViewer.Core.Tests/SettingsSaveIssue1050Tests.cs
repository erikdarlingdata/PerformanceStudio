using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Settings and logins that looked saved when they were not (#1050). In the collection of the
/// other tests that write the redirected settings files.
/// </summary>
[Collection("SettingsFileStore serial")]
public sealed class SettingsSaveIssue1050Tests : IDisposable
{
    private const string OldAddress = "http://p1.internal:3128";
    private const string NewAddress = "http://p2.internal:3128";

    private readonly ICredentialService _was = CredentialServiceFactory.Create();
    private readonly ProxyStore _store;

    public SettingsSaveIssue1050Tests()
    {
        _store = new ProxyStore(_was);
        CredentialServiceFactory.UseInMemoryForTestHost(_store);
        File.WriteAllText(AppSettingsService.SettingsFilePath, "{}");
        AppSettingsService.Invalidate();
        File.WriteAllText(SettingsFile.Path, new JsonObject
        {
            ["proxy_mode"] = "manual",
            ["proxy_address"] = OldAddress,
            ["proxy_username"] = "u1",
        }.ToJsonString());
    }

    public void Dispose()
    {
        CredentialServiceFactory.UseInMemoryForTestHost(_was);
        File.Delete(AppSettingsService.SettingsFilePath);
        AppSettingsService.Invalidate();
        new FileInfo(SettingsFile.Path).IsReadOnly = false;
        File.Delete(SettingsFile.Path);
    }

    // ── a file that cannot be written ─────────────────────────────────────

    [Fact]
    public void AnAppSettingsFileThatCannotBeWrittenKeepsTheWindowOpen()
    {
        WithWindow((window, saved) =>
        {
            TopLimitBox(window).Value = 77;
            Dispatcher.UIThread.RunJobs();

            WhileNotWritable(AppSettingsService.SettingsFilePath, () => Click(window, "SaveButton"));

            Assert.True(window.IsVisible);
            Assert.Contains(AppSettingsService.SettingsFilePath, Error(window));
            Assert.Empty(saved);

            Click(window, "SaveButton");
            Assert.False(window.IsVisible);
            Assert.Equal(77, OnDisk(AppSettingsService.SettingsFilePath)["query_store_top_limit"]!.GetValue<int>());
        });
    }

    [Fact]
    public void AnIntegrationsFileThatCannotBeWrittenLeavesTheOtherSettingsSaved()
    {
        WithWindow((window, saved) =>
        {
            TopLimitBox(window).Value = 77;
            Dispatcher.UIThread.RunJobs();
            var mcp = Integrations(window).OfType<CheckBox>().First();
            mcp.IsChecked = true;
            Dispatcher.UIThread.RunJobs();

            WhileNotWritable(SettingsFile.Path, () => Click(window, "SaveButton"));

            Assert.True(window.IsVisible);
            Assert.Contains(SettingsFile.Path, Error(window));
            Assert.DoesNotContain(AppSettingsService.SettingsFilePath, Error(window));

            // The app has the saved object, and the open window edits another one.
            Assert.Equal(77, Assert.Single(saved).QueryStoreTopLimit);
            TopLimitBox(window).Value = 88;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(77, saved[0].QueryStoreTopLimit);
            Assert.Equal(77, OnDisk(AppSettingsService.SettingsFilePath)["query_store_top_limit"]!.GetValue<int>());

            Click(window, "SaveButton");
            Assert.False(window.IsVisible);
            Assert.True(McpSettings.Load().Enabled);
            Assert.Equal(88, saved[^1].QueryStoreTopLimit);
        });
    }

    [Fact]
    public void AFailedSaveLeavesTheTimeDisplayAsItIs()
    {
        // The mode is set inside, because the controls that follow it belong to the UI thread.
        WithWindow((window, _) =>
        {
            var was = TimeDisplayHelper.Current;
            try
            {
                TimeDisplayHelper.Current = TimeDisplayMode.Local;
                var box = Section(window, 0).OfType<ComboBox>()
                    .Single(c => c.Items.OfType<ComboBoxItem>().Any(i => (string?)i.Tag == "Utc"));
                box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(i => (string?)i.Tag == "Utc");
                Dispatcher.UIThread.RunJobs();

                WhileNotWritable(AppSettingsService.SettingsFilePath, () => Click(window, "SaveButton"));
                Assert.True(window.IsVisible);
                Assert.Equal(TimeDisplayMode.Local, TimeDisplayHelper.Current);

                Click(window, "SaveButton");
                Assert.False(window.IsVisible);
                Assert.Equal(TimeDisplayMode.Utc, TimeDisplayHelper.Current);
            }
            finally
            {
                TimeDisplayHelper.Current = was;
            }
        });
    }

    [Fact]
    public void AnUnreadableIntegrationsFileIsNamedOnce()
    {
        WithWindow((window, _) =>
        {
            Integrations(window).OfType<CheckBox>().First().IsChecked = true;
            Dispatcher.UIThread.RunJobs();

            using (new FileStream(SettingsFile.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Click(window, "SaveButton");

            Assert.True(window.IsVisible);
            Assert.Equal(2, Error(window).Split(SettingsFile.Path).Length);
        });
    }

    /// <summary>An entry that names no file, from a file edited by hand, does not stop a save.</summary>
    [Fact]
    public void AnEmptyRecentPlanDoesNotStopASave()
    {
        File.WriteAllText(AppSettingsService.SettingsFilePath, """{"recent_plans":["","kept.sqlplan"]}""");
        AppSettingsService.Invalidate();
        var settings = AppSettingsService.Load();
        settings.QueryStoreTopLimit = 77;
        AppSettingsService.AddRecentPlan(settings, "opened.sqlplan");

        Assert.True(AppSettingsService.TrySave(settings, out var error), error);

        var onDisk = OnDisk(AppSettingsService.SettingsFilePath);
        Assert.Equal(77, onDisk["query_store_top_limit"]!.GetValue<int>());
        Assert.Contains("kept.sqlplan", onDisk["recent_plans"]!.AsArray().Select(n => (string?)n));
    }

    // ── the save lock ─────────────────────────────────────────────────────

    /// <summary>Off Windows a comparison can list folders, which on a slow mount takes seconds.</summary>
    [Fact]
    public void RecentPlansAreNotComparedUnderTheSaveLock()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a comparison only reads the disk off Windows");

        File.WriteAllText(AppSettingsService.SettingsFilePath, """{"recent_plans":["/a/x.sqlplan","/a/y.sqlplan"]}""");
        AppSettingsService.Invalidate();
        var settings = AppSettingsService.Load();
        AppSettingsService.AddRecentPlan(settings, "/a/X.sqlplan");

        var was = AppSettingsService.SameFile;
        var probe = new LockProbe(was);
        AppSettingsService.SameFile = probe;
        try
        {
            Assert.True(AppSettingsService.TrySave(settings, out var error), error);
        }
        finally
        {
            AppSettingsService.SameFile = was;
        }

        Assert.True(probe.Compared > 0);
        Assert.Equal(0, probe.UnderTheLock);
    }

    /// <summary>The save at close has no later save to put its change in, also in a second copy.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingTheAppWaitsLongerForTheLock(bool secondary)
    {
        HeadlessUi.Run(() =>
        {
            var window = ShownWindow();
            AppSettingsService.Load().QueryStoreTopLimit = 77;
            SingleInstance.IsSecondaryInstance = secondary;
            try
            {
                CloseWhileAnotherCopySaves(window, () => { });
            }
            finally
            {
                SingleInstance.IsSecondaryInstance = false;
            }
        });

        Assert.Equal(77, OnDisk(AppSettingsService.SettingsFilePath)["query_store_top_limit"]!.GetValue<int>());
    }

    /// <summary>A file that a second launch or SSMS sends during that wait would never open.</summary>
    [Fact]
    public void NoFileIsTakenWhileTheCloseWaitsForTheLock()
    {
        HeadlessUi.Run(() =>
        {
            using var own = new OwnFolder();
            var window = ShownWindow();
            var listener = window.StartPipeServer($"{SingleInstance.PipeName}_{Guid.NewGuid().ToString("N")[..8]}", own.Path);
            var stopped = false;

            CloseWhileAnotherCopySaves(window,
                () => stopped = SpinWait.SpinUntil(() => listener.IsCompleted, TimeSpan.FromSeconds(10)));

            Assert.True(stopped, "the listener still ran during the save");
        });
    }

    private static MainWindow ShownWindow()
    {
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    /// <summary>Closes the window with the save lock held. The lock goes when the close has found it
    /// held, after <paramref name="meanwhile"/>. An ordinary save does not wait at all.</summary>
    private static void CloseWhileAnotherCopySaves(MainWindow window, Action meanwhile)
    {
        using var wait = SaveLockWait.Of(TimeSpan.Zero);
        using var held = new FileStream(
            AppSettingsService.SaveLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        SettingsFileStore.LockRefused = () =>
        {
            // A save elsewhere in the test run is not this one.
            if (!Dispatcher.UIThread.CheckAccess())
                return;
            meanwhile();
            held.Dispose();
        };
        try
        {
            window.Close();
        }
        finally
        {
            SettingsFileStore.LockRefused = null;
        }
    }

    [Fact]
    public void AnIntegrationsSaveThatFindsTheLockHeldTooLongSaysSo()
    {
        using var wait = SaveLockWait.Of(TimeSpan.FromMilliseconds(50));
        var before = File.ReadAllText(SettingsFile.Path);

        var waited = System.Diagnostics.Stopwatch.StartNew();
        using (new FileStream(SettingsFile.SaveLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => SettingsFile.Update(o => o["mcp_port"] = 6000));

        Assert.True(waited.Elapsed >= SettingsFileStore.LockWait, $"waited {waited.Elapsed}");

        Assert.Equal(before, File.ReadAllText(SettingsFile.Path));
    }

    /// <summary>A keychain prompt can keep the credential store waiting, and another copy's save with it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCredentialStoreIsNeverUsedUnderTheSaveLock(bool typesPassword)
    {
        _store.OnUse = () =>
        {
            using var free = new FileStream(
                SettingsFile.SaveLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        };

        var loaded = ProxySettings.Load();
        _store.Uses = 0;
        new ProxySettings
        {
            Mode = ProxyMode.Manual,
            Address = NewAddress,
            Username = "u1",
            Password = typesPassword ? "new" : "",
            TouchCredential = typesPassword
        }.Save(loaded);

        Assert.True(_store.Uses > 0);
        Assert.Equal(0, _store.UsesUnderTheLock);
        Assert.Equal(NewAddress, ProxySettings.Load().Address);
    }

    // ── a refused password ────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusedProxyPasswordKeepsTheOldAddressAndTheWindowOpen(bool throws)
    {
        _was.SaveCredential(ProxyStore.Id, "u1", "old");
        _store.Refuses = true;
        _store.Throws = throws;

        WithWindow((window, _) =>
        {
            TopLimitBox(window).Value = 77;
            Dispatcher.UIThread.RunJobs();
            var boxes = Integrations(window).OfType<TextBox>().ToList();
            boxes[0].Text = NewAddress;
            boxes[2].Text = "new";
            Dispatcher.UIThread.RunJobs();

            Click(window, "SaveButton");

            Assert.True(window.IsVisible);
            Assert.Contains("password", Error(window));
            Assert.Equal(OldAddress, ProxySettings.Load().Address);
            Assert.Equal("old", ProxySettings.Load().Password);
            Assert.Equal(77, OnDisk(AppSettingsService.SettingsFilePath)["query_store_top_limit"]!.GetValue<int>());

            _store.Refuses = false;
            Click(window, "SaveButton");

            Assert.False(window.IsVisible);
            Assert.Equal(NewAddress, ProxySettings.Load().Address);
            Assert.Equal("new", ProxySettings.Load().Password);
        });
    }

    // ── a password saved and a file that was not ──────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatCannotBeSavedLeavesThePasswordAlone(bool lockHeld)
    {
        using var wait = SaveLockWait.Of(TimeSpan.FromMilliseconds(50));
        _was.SaveCredential(ProxyStore.Id, "u1", "old");

        WithWindow((window, _) =>
        {
            TypeProxy(window, NewAddress, "new");

            if (lockHeld)
            {
                using (new FileStream(SettingsFile.SaveLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    Click(window, "SaveButton");
            }
            else
            {
                WhileNotWritable(SettingsFile.Path, () => Click(window, "SaveButton"));
            }

            Assert.True(window.IsVisible);
            Assert.Equal("old", ProxySettings.Load().Password);
            Assert.Equal(OldAddress, ProxySettings.Load().Address);

            Click(window, "SaveButton");
            Assert.False(window.IsVisible);
            Assert.Equal("new", ProxySettings.Load().Password);
            Assert.Equal(NewAddress, ProxySettings.Load().Address);
        });
    }

    [Fact]
    public void ResettingAfterAHalfSaveRemovesThePassword()
    {
        WithHalfSave(window =>
        {
            Click(window, "ResetButton");
            Click(window, "SaveButton");

            Assert.False(window.IsVisible);
            Assert.Null(_was.GetCredential(ProxyStore.Id));
        });
    }

    [Fact]
    public void AnEmptiedPasswordBoxAfterAHalfSaveKeepsTheSavedPassword()
    {
        WithHalfSave(window =>
        {
            Integrations(window).OfType<TextBox>().ElementAt(2).Text = "";
            Dispatcher.UIThread.RunJobs();
            Click(window, "SaveButton");

            Assert.False(window.IsVisible);
            Assert.Equal(NewAddress, ProxySettings.Load().Address);
            Assert.Equal("new", ProxySettings.Load().Password);
        });
    }

    /// <summary>The file stops being writable just after the password was saved.</summary>
    private void WithHalfSave(Action<SettingsWindow> body) => WithWindow((window, _) =>
    {
        var file = new FileInfo(SettingsFile.Path);
        TypeProxy(window, NewAddress, "new");
        _store.Saved = () => file.IsReadOnly = true;
        Click(window, "SaveButton");
        _store.Saved = null;
        file.IsReadOnly = false;

        Assert.True(window.IsVisible);
        Assert.Contains("password", Error(window));
        Assert.Equal("new", ProxySettings.Load().Password);
        Assert.Equal(OldAddress, ProxySettings.Load().Address);
        body(window);
    });

    private static void TypeProxy(SettingsWindow window, string address, string password)
    {
        var boxes = Integrations(window).OfType<TextBox>().ToList();
        boxes[0].Text = address;
        boxes[2].Text = password;
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>With no system store, as on Linux, a password is gone after a restart.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheProxySaysWhenItsPasswordLastsOnlyForTheSession(bool sessionOnly)
    {
        CredentialServiceFactory.UseInMemoryForTestHost(sessionOnly ? new InMemoryCredentialService() : _store);

        WithWindow((window, _) => Assert.Equal(sessionOnly,
            Integrations(window).OfType<TextBlock>().Any(t => t.Name == "ProxyPasswordNote")));
    }

    /// <summary>A password that cannot be read is said, in Settings and where the proxy is used.</summary>
    [Fact]
    public void AProxyPasswordThatCannotBeReadIsSaid()
    {
        CredentialServiceFactory.UseInMemoryForTestHost(UnreadableStore.Create());

        WithWindow((window, _) => Assert.StartsWith("The saved proxy password could not be read.",
            Integrations(window).OfType<TextBlock>().Single(t => t.Name == "ProxyPasswordNote").Text));

        var settings = ProxySettings.Load();
        var ex = Assert.Throws<InvalidOperationException>(() => ProxyHttpHandlerFactory.Create(settings));
        Assert.StartsWith("The saved proxy password could not be read.", ex.Message);
        Assert.DoesNotContain(UnreadableStore.Says, ex.Message);

        // Windows credentials need no stored password.
        settings.Username = "";
        using var manual = ProxyHttpHandlerFactory.Create(settings);
        Assert.NotNull(manual.Proxy);
        settings.Username = "u1";
        settings.Mode = ProxyMode.System;
        using var system = ProxyHttpHandlerFactory.Create(settings);
        Assert.True(system.UseProxy);
    }

    /// <summary>The store works again at Save: nobody else saved the password that is found then.</summary>
    [Fact]
    public void AnAddressIsNotChangedUnderAPasswordThatCouldNotBeRead_AndTheReasonIsTheRead()
    {
        _was.SaveCredential(ProxyStore.Id, "u1", "old");
        CredentialServiceFactory.UseInMemoryForTestHost(UnreadableStore.Create());

        WithWindow((window, _) =>
        {
            TypeProxy(window, NewAddress, "");
            CredentialServiceFactory.UseInMemoryForTestHost(_store);

            Click(window, "SaveButton");

            Assert.True(window.IsVisible);
            Assert.Contains("could not be read when Settings opened", Error(window));
            Assert.DoesNotContain("another copy", Error(window));
            Assert.Equal(OldAddress, ProxySettings.Load().Address);
        });
    }

    /// <summary>The store still cannot be read at Save, so nobody knows which password would go to the new address.</summary>
    [Theory]
    [InlineData("u1", false)]
    [InlineData("", true)]
    public void AnAddressIsNotChangedWhileThePasswordCannotBeRead_UnlessNoLoginIsSent(string username, bool saved)
    {
        SettingsFile.Update(o => o["proxy_username"] = username);
        CredentialServiceFactory.UseInMemoryForTestHost(UnreadableStore.Create());

        WithWindow((window, _) =>
        {
            TypeProxy(window, NewAddress, "");

            Click(window, "SaveButton");

            Assert.Equal(!saved, window.IsVisible);
            Assert.Equal(saved ? NewAddress : OldAddress, ProxySettings.Load().Address);
            if (!saved)
                Assert.StartsWith("The proxy address was not saved. The saved proxy password could not be read.", Error(window));
        });
    }

    // ── resetting ─────────────────────────────────────────────────────────

    /// <summary>A reset asks for the password to go also when it could not be read.</summary>
    [Fact]
    public void ResettingRemovesAPasswordThatCouldNotBeRead_OrSaysWhyNot()
    {
        _was.SaveCredential(ProxyStore.Id, "u1", "old");
        CredentialServiceFactory.UseInMemoryForTestHost(UnreadableStore.Create());

        WithWindow((window, _) =>
        {
            Integrations(window);
            Click(window, "ResetButton");

            // UnreadableStore replaces only the reads, so its delete would reach the real store.
            CredentialServiceFactory.UseInMemoryForTestHost(_store);
            _store.OnUse = () => throw new CredentialReadException(UnreadableStore.Says, new InvalidOperationException());
            Click(window, "SaveButton");
            Assert.True(window.IsVisible);
            Assert.Contains("The saved proxy password was not removed", Error(window));

            _store.OnUse = null;
            Click(window, "SaveButton");
            Assert.False(window.IsVisible);
            Assert.Null(_was.GetCredential(ProxyStore.Id));
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ResettingIntegrationsRemovesTheSavedPasswordHoweverOftenItIsPressed(int presses)
    {
        _was.SaveCredential(ProxyStore.Id, "u1", "old");

        WithWindow((window, _) =>
        {
            Integrations(window);
            for (var i = 0; i < presses; i++)
                Click(window, "ResetButton");
            Click(window, "SaveButton");

            Assert.False(window.IsVisible);
            Assert.Null(_was.GetCredential(ProxyStore.Id));
        });
    }

    /// <summary>Another copy removed it first, so there is nothing to delete and nothing went wrong.</summary>
    [Fact]
    public void ResettingAPasswordThatIsAlreadyGoneIsASave()
    {
        _was.SaveCredential(ProxyStore.Id, "u1", "old");

        WithWindow((window, _) =>
        {
            Integrations(window);
            Click(window, "ResetButton");
            _was.DeleteCredential(ProxyStore.Id);
            Click(window, "SaveButton");

            Assert.False(window.IsVisible);
        });
    }

    // ── settings.json edited by hand ──────────────────────────────────────

    [Theory]
    [InlineData("""{"mcp_port":5160,"other":1,"other":2}""")]
    [InlineData("""{"mcp_port":5160,"other":{"x":1,"x":2}}""")]
    public void ARepeatedKeyMovesTheFileAside(string json)
    {
        File.WriteAllText(SettingsFile.Path, json);

        Assert.Equal(new McpSettings().Port, McpSettings.Load().Port);

        var folder = Path.GetDirectoryName(SettingsFile.Path)!;
        var aside = Assert.Single(Directory.GetFiles(folder, "settings.json.bad-*"));
        Assert.Equal(json, File.ReadAllText(aside));
        File.Delete(aside);

        SettingsFile.Update(o => o["mcp_port"] = 5170);
        Assert.Equal(5170, McpSettings.Load().Port);
    }

    [Fact]
    public void AProxyKeyOfTheWrongTypeCostsOnlyItself()
    {
        File.WriteAllText(SettingsFile.Path, """{"proxy_mode":1,"proxy_address":8080,"proxy_username":"u1"}""");

        var proxy = ProxySettings.Load();

        Assert.Equal(ProxyMode.System, proxy.Mode);
        Assert.Equal("", proxy.Address);
        Assert.Equal("u1", proxy.Username);
    }

    // ── the MCP command ───────────────────────────────────────────────────

    [Fact]
    public void TheCopiedMcpCommandNamesATransportClaudeCodeTakes()
    {
        WithWindow((window, _) =>
        {
            var copied = "";
            window.CopyText = (_, text) =>
            {
                copied = text;
                return Task.FromResult(true);
            };

            typeof(SettingsWindow).GetMethod("CopyMcpCommand_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [Integrations(window).OfType<Button>().First(), new RoutedEventArgs()]);

            var words = copied.Split(' ');
            Assert.Equal("http", words[Array.IndexOf(words, "--transport") + 1]);
        });
    }

    // ── helpers ───────────────────────────────────────────────────────────

    private static void WithWindow(Action<SettingsWindow, List<AppSettings>> body) => HeadlessUi.Run(() =>
    {
        var window = new SettingsWindow(AppSettingsService.Load());
        var saved = new List<AppSettings>();
        window.SettingsSaved += saved.Add;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            body(window, saved);
        }
        finally
        {
            typeof(SettingsWindow).GetField("_isDirty", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, false);
            window.Close();
        }
    });

    private static List<ILogical> Section(SettingsWindow window, int index)
    {
        window.FindControl<ListBox>("SectionList")!.SelectedIndex = index;
        Dispatcher.UIThread.RunJobs();
        return ((Control)window.FindControl<ContentControl>("DetailPanel")!.Content!)
            .GetLogicalDescendants().ToList();
    }

    private static List<ILogical> Integrations(SettingsWindow window) => Section(window, 3);

    /// <summary>The second number box of the Query Store section, after the days.</summary>
    private static NumericUpDown TopLimitBox(SettingsWindow window) =>
        Section(window, 0).OfType<NumericUpDown>().ElementAt(1);

    private static void Click(SettingsWindow window, string button)
    {
        window.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static string Error(SettingsWindow window) =>
        window.FindControl<TextBlock>("SaveErrorText") is { IsVisible: true } shown ? shown.Text ?? "" : "";

    private static void WhileNotWritable(string path, Action body)
    {
        var file = new FileInfo(path) { IsReadOnly = true };
        try
        {
            body();
        }
        finally
        {
            file.IsReadOnly = false;
        }
    }

    private static JsonObject OnDisk(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    /// <summary>Counts the comparisons made while the settings lock is held.</summary>
    private sealed class LockProbe(IEqualityComparer<string> inner) : IEqualityComparer<string>
    {
        public int Compared { get; private set; }
        public int UnderTheLock { get; private set; }

        public bool Equals(string? x, string? y)
        {
            Compared++;
            try
            {
                using var free = new FileStream(
                    AppSettingsService.SaveLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                UnderTheLock++;
            }

            return inner.Equals(x, y);
        }

        public int GetHashCode(string path) => inner.GetHashCode(path);
    }

    /// <summary>The run's own store, with the proxy login under this test's control.</summary>
    private sealed class ProxyStore(ICredentialService inner) : ICredentialService
    {
        public const string Id = CredentialServiceFactory.ProxyCredentialId;

        public bool Refuses { get; set; }
        public bool Throws { get; set; }
        public Action? OnUse { get; set; }
        public Action? Saved { get; set; }
        public int Uses { get; set; }
        public int UsesUnderTheLock { get; private set; }

        private void Use(string serverId)
        {
            if (serverId != Id) return;
            Uses++;
            try { OnUse?.Invoke(); }
            catch (IOException) { UsesUnderTheLock++; }
        }

        public bool SaveCredential(string serverId, string username, string password)
        {
            Use(serverId);
            if (serverId == Id && Refuses)
                return Throws ? throw new InvalidOperationException("locked") : false;
            var saved = inner.SaveCredential(serverId, username, password);
            if (serverId == Id) Saved?.Invoke();
            return saved;
        }

        public (string Username, string Password)? GetCredential(string serverId)
        {
            Use(serverId);
            return inner.GetCredential(serverId);
        }

        public bool DeleteCredential(string serverId)
        {
            Use(serverId);
            return inner.DeleteCredential(serverId);
        }

        public bool CredentialExists(string serverId) => inner.CredentialExists(serverId);

        public bool UpdateCredential(string serverId, string username, string password) =>
            SaveCredential(serverId, username, password);
    }
}
