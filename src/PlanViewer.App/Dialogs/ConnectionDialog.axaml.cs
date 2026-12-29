using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;

namespace PlanViewer.App.Dialogs;

public partial class ConnectionDialog : Window
{
    private readonly ICredentialService _credentialService;
    private readonly ICredentialService _callerCredentials;
    private readonly ConnectionStore _connectionStore;
    private readonly string? _currentDatabase;
    private readonly string? _currentServer;
    private readonly ServerConnection? _currentConnection;
    private List<ServerConnection> _savedConnections = new();
    private bool _connecting;
    private bool _closed;
    private const string ConnectingStatus = "Connecting...";
    private const string NoDatabaseListTip = "Test the connection to list its databases";

    public ServerConnection? ResultConnection { get; private set; }
    public string? ResultDatabase { get; private set; }

    /// <summary>
    /// The credential service for the connection that opened: it answers for that server with the
    /// login the connection opened with, so the caller keeps it until it connects again.
    /// </summary>
    public ICredentialService ResultCredentials { get; private set; }

    /// <summary>
    /// The databases the login could see when the winning connection opened, for the caller's
    /// database picker. Handing these over is what lets callers skip re-enumerating through a
    /// second connection to master — a round trip this dialog deliberately does not make, because
    /// some logins (Azure SQL DB, JIT access) can only open the database they named.
    /// </summary>
    public IReadOnlyList<string> ResultDatabases { get; private set; } = Array.Empty<string>();

    /* What the dialog last wrote into the fields, and the saved server it came from. A field
       still holding what the dialog wrote follows the server box; one the user changed stays. */
    private ServerFields _filled = ServerFields.Defaults;
    private ServerConnection? _filledFrom;
    private bool _writingFields;
    private bool _searchingServers;

    /* The server name that Test Connection or Connect last used the fields for. Null until
       then, and again once the fields have been filled for another server. */
    private string? _usedServer;

    /* The name in the server box, to tell when the status line is about another server. */
    private string _namedServer = "";

    /* The database choice. A pick from the list belongs to the server whose list it was made
       in, and typing in the box afterwards replaces it. The box counts as the user's once they
       type in it or pick a saved server, and then outranks what the dialog chose by itself. */
    private bool _databaseEntered;
    private string? _listedServer;
    private string? _pickedDatabase;
    private string? _pickedServer;
    private bool _writingDatabaseList;

    /* The entered name the list was read through, "" for master. A pick keeps the one its list
       was read through, which stays with it when the list itself goes. */
    private string _listedThrough = "";
    private string _pickedThrough = "";

    /* The box shows the database Connect opens. The entered database is the one Test and Connect
       open through, and the one saved. Those are the same name unless the box shows a pick from
       the list or the session's database. Then the entered one is held here, and comes back to
       the box when the shown name goes. For a pick it is the name the list was read through:
       a pick is opened by the session, and never shortens what the next list is read through. */
    private string? _heldDatabase;

    /* The user emptied the box, which asks for master and not for the session's database. */
    private bool _databaseEmptied;

    /* The user typed while a connection was opening, so its answer leaves the box alone. */
    private bool _typedWhileConnecting;

    /// <summary>The database to connect through and save: the box, unless it shows a pick or the dialog's choice.</summary>
    private string EnteredDatabase => _heldDatabase ?? DatabaseInputBox.Text ?? "";

    private sealed record ServerFields(
        int Auth, int Encrypt, bool TrustCert, bool ReadOnly, string Database, string Login, string Password)
    {
        public static readonly ServerFields Defaults = new(0, 0, false, false, "", "", "");
    }

    /// <summary>
    /// Opens a connection and returns the databases its login can see. A test replaces it, so the
    /// Test Connection and Connect buttons can be driven without a server.
    /// </summary>
    internal Func<string, Task<List<string>>> ListDatabasesAsync { get; set; } = QueryDatabasesAsync;

    /// <summary>
    /// Opens a connection to the database Connect is about to hand over, to see that the login can
    /// enter it. Returns the database's name as the server spells it. A test replaces it, as it
    /// does <see cref="ListDatabasesAsync"/>.
    /// </summary>
    internal Func<string, Task<string>> OpenDatabaseAsync { get; set; } = async connectionString =>
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT DB_NAME();", conn);
        return (string)(await cmd.ExecuteScalarAsync())!;
    };

    private static async Task<List<string>> QueryDatabasesAsync(string connectionString)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();

        // Fetch databases the login can see. On Azure SQL DB connected to a single user
        // database this returns master + that database, which is expected. Read
        // uncommitted so the catalog scan cannot sit blocked behind an in-flight
        // CREATE or RESTORE — carried over from the plan toolbar's enumeration, which
        // this one replaced.
        var databases = new List<string>();
        using var cmd = new SqlCommand(
            "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SELECT name FROM sys.databases WHERE state_desc = 'ONLINE' ORDER BY name", conn);
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            databases.Add(reader.GetString(0));

        return databases;
    }

    /// <param name="currentDatabase">
    /// The database to pre-select once the database list loads: the one a reconnecting session
    /// is on, or the one a plan came from. It never connects on its own.
    /// </param>
    /// <param name="currentServer">
    /// The server <paramref name="currentDatabase"/> belongs to, so that it applies to that
    /// server only. Null when it applies to whichever server is chosen, as a plan's does.
    /// </param>
    /// <param name="currentConnection">
    /// The connection of the tab that asks, which the fields start from: its server with that
    /// server's saved settings, or its own settings when the server is not saved. The login is the
    /// one the tab opened with, or the stored one when the tab holds none. A Windows
    /// authentication tab gets no login for its own server, unless that server is now saved with
    /// another authentication type.
    /// Null for a tab that is not connected, which starts from the server used last.
    /// </param>
    public ConnectionDialog(ICredentialService credentialService, ConnectionStore connectionStore,
        string? currentDatabase = null, string? currentServer = null,
        ServerConnection? currentConnection = null)
    {
        _currentConnection = currentConnection;
        /* A caller that is already connected holds the login of that connection in memory, which
           the fields show for that connection's server. Everything else is read from the store,
           and written to it. */
        _callerCredentials = credentialService;
        _credentialService = credentialService is SessionCredentialService session
            ? session.Store
            : credentialService;
        ResultCredentials = _credentialService;
        _connectionStore = connectionStore;
        _currentDatabase = string.IsNullOrWhiteSpace(currentDatabase) ? null : currentDatabase.Trim();
        _currentServer = string.IsNullOrWhiteSpace(currentServer) ? null : currentServer.Trim();
        InitializeComponent();

        AuthTypeBox.SelectedIndex = 0;
        EncryptBox.SelectedIndex = 0;

        // PropertyChanged, not TextChanged: it is raised as the text changes, so the dialog's
        // own writes can be told apart from the user's.
        ServerNameBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) ServerNameChanged();
        };
        DatabaseInputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) DatabaseNameChanged();
        };

        // The list raises no selection change for the row that is already selected.
        ServerList.Tapped += ServerList_Tapped;
        // A typed letter only moves the highlight: these two tell its selection change apart.
        ServerList.AddHandler(TextInputEvent, (_, _) => _searchingServers = true, RoutingStrategies.Tunnel);
        ServerList.AddHandler(TextInputEvent, (_, _) => _searchingServers = false,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, ServerDropdown_KeyDown, RoutingStrategies.Tunnel);

        // Arrow keys only move through the databases: a click or Enter picks one.
        DatabaseList.Tapped += DatabaseList_Tapped;
        AddHandler(KeyDownEvent, DatabaseDropdown_KeyDown, RoutingStrategies.Tunnel);

        PopulateSavedServers();
        ShowDatabaseToBeOpened();
        UpdateConnectEnabled();
    }

    /// <summary>
    /// Status colours come from the theme so this dialog follows the design tokens; the
    /// fallbacks keep it functional if a resource lookup ever misses.
    /// </summary>
    private Avalonia.Media.IBrush StatusBrush(string key, Avalonia.Media.IBrush fallback) =>
        this.TryFindResource(key, out var value) && value is Avalonia.Media.IBrush brush ? brush : fallback;

    private void PopulateSavedServers()
    {
        _savedConnections = _connectionStore.Load();
        var serverNames = _savedConnections
            .OrderByDescending(s => s.LastConnected)
            .Select(s => s.ServerName)
            .Distinct()
            .ToList();
        ServerList.ItemsSource = serverNames;

        // A connected tab starts from its own server, any other from the one used last.
        ServerConnection? start;
        if (!string.IsNullOrWhiteSpace(_currentConnection?.ServerName))
        {
            start = FindSaved(_currentConnection.ServerName);
            if (start == null)
            {
                // Not in the store: held here so that its name brings its settings back.
                _savedConnections.Add(_currentConnection);
                start = _currentConnection;
            }
        }
        else
        {
            start = _savedConnections
                .OrderByDescending(s => s.LastConnected)
                .FirstOrDefault();
        }

        if (start != null)
            ApplySavedConnection(start);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        FocusFirstNeeded();
    }

    /// <summary>
    /// Puts the focus on what is left to do: the server name, a login or password that SQL Server
    /// authentication still needs, or else Connect.
    /// </summary>
    private void FocusFirstNeeded()
    {
        var needsLogin = GetSelectedAuthType() == AuthenticationTypes.SqlServer;
        InputElement next =
            string.IsNullOrWhiteSpace(ServerNameBox.Text) ? ServerNameBox
            : needsLogin && string.IsNullOrWhiteSpace(LoginBox.Text) ? LoginBox
            : needsLogin && string.IsNullOrEmpty(PasswordBox.Text) ? PasswordBox
            : ConnectButton;
        next.Focus();
    }

    private static bool SameName(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Where <paramref name="name"/> is in the list, or -1. A case-sensitive server can hold both
    /// Sales and sales, so the exact name goes before one that differs in case.
    /// </summary>
    private static int FindDatabase(List<string> databases, string? name)
    {
        var exact = databases.FindIndex(d => d == name);
        return exact >= 0 ? exact : databases.FindIndex(d => SameName(d, name));
    }

    private ServerConnection? FindSaved(string serverName) =>
        _savedConnections
            .OrderByDescending(s => s.LastConnected)
            .FirstOrDefault(s => SameName(s.ServerName, serverName));

    /// <summary>Puts a saved server in the box, with all of its settings and its own login.</summary>
    private void ApplySavedConnection(ServerConnection saved)
    {
        _writingFields = true;
        ServerNameBox.Text = saved.ServerName;
        _writingFields = false;

        _filledFrom = saved;
        LeaveUsedServer();
        WriteFields(FieldsFor(saved));
    }

    /// <summary>
    /// The fields are about to be filled again, so a running attempt no longer goes with them:
    /// <see cref="LeftServer"/> drops its answer, and the database box takes keys again.
    /// </summary>
    private void LeaveUsedServer()
    {
        _usedServer = null;
        DatabaseInputBox.IsReadOnly = false;
    }

    private ServerFields FieldsFor(ServerConnection saved)
    {
        (string Username, string Password)? credential = null;

        var tabsOwn = _currentConnection != null && saved.Id == _currentConnection.Id
            && SameName(saved.ServerName, _currentConnection.ServerName);

        /* A Windows authentication tab holds no login. An older one in the store would sit behind
           the hidden fields and show on a switch to SQL Server authentication. */
        var windowsTabsOwn = tabsOwn
            && _currentConnection!.AuthenticationType == AuthenticationTypes.Windows
            && saved.AuthenticationType == AuthenticationTypes.Windows;

        try
        {
            if (!windowsTabsOwn)
            {
                /* The login the tab opened with, which another tab may since have replaced in the
                   store. When the store has that same login, its password is the newer one. */
                if (tabsOwn)
                    credential = _callerCredentials.GetCredential(saved.Id);

                var stored = _credentialService.GetCredential(saved.Id);
                if (credential == null || credential.Value.Username == stored?.Username)
                    credential = stored;
            }
        }
        // Windows authentication and a tab that holds its login do without the store.
        catch (Exception) when (saved.AuthenticationType == AuthenticationTypes.Windows || credential != null)
        {
        }
        catch (Exception ex)
        {
            ShowError(ex is CredentialReadException ? ex.Message : $"The stored login could not be read: {ex.Message}");
        }

        return new ServerFields(
            IndexOfTag(AuthTypeBox, saved.AuthenticationType),
            IndexOfTag(EncryptBox, saved.EncryptMode),
            saved.TrustServerCertificate,
            saved.ApplicationIntentReadOnly,
            saved.DatabaseName ?? "",
            credential?.Username ?? "",
            credential?.Password ?? "");
    }

    private static int IndexOfTag(ComboBox box, string tag)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && item.Tag?.ToString() == tag)
                return i;
        }

        return 0;
    }

    private ServerFields ReadFields() => new(
        AuthTypeBox.SelectedIndex,
        EncryptBox.SelectedIndex,
        TrustCertBox.IsChecked == true,
        ReadOnlyIntentCheckBox.IsChecked == true,
        EnteredDatabase,
        LoginBox.Text ?? "",
        PasswordBox.Text ?? "");

    private void WriteFields(ServerFields fields)
    {
        _writingFields = true;
        AuthTypeBox.SelectedIndex = fields.Auth;
        EncryptBox.SelectedIndex = fields.Encrypt;
        TrustCertBox.IsChecked = fields.TrustCert;
        ReadOnlyIntentCheckBox.IsChecked = fields.ReadOnly;
        _heldDatabase = null;
        DatabaseInputBox.Text = fields.Database;
        LoginBox.Text = fields.Login;
        PasswordBox.Text = fields.Password;
        _writingFields = false;

        _filled = fields;
        UpdateConnectEnabled();
    }

    /// <summary>
    /// Moves the fields to the server now named in the box: a saved server's settings and login
    /// when the name is one, otherwise the defaults. A field the user changed stays as it is,
    /// except that a saved server's encryption, certificate trust and read-only intent are always
    /// its own. The authentication type also stays for a name that is not saved. After Test
    /// Connection or Connect has used the fields, another server name replaces all of them.
    /// </summary>
    private void FollowTypedServer()
    {
        var name = ServerNameBox.Text?.Trim() ?? "";
        var saved = FindSaved(name);
        var leftUsedServer = _usedServer != null && !SameName(name, _usedServer);
        if (!leftUsedServer && ReferenceEquals(saved, _filledFrom)) return;
        _filledFrom = saved;

        var now = ReadFields();
        var was = _filled;
        var next = saved != null ? FieldsFor(saved) : ServerFields.Defaults with { Auth = now.Auth };

        if (leftUsedServer)
        {
            LeaveUsedServer();
            _databaseEntered = false;
            _databaseEmptied = false;
            WriteFields(next);
            return;
        }

        // A login and password are a pair: if the user typed either, the other is not filled
        // from the store beside it.
        var typedLogin = now.Login != was.Login || now.Password != was.Password;
        if (typedLogin)
            next = next with { Login = "", Password = "" };

        static T Follow<T>(T now, T was, T next) => Equals(now, was) ? next : now;

        var isSaved = saved != null;
        WriteFields(new ServerFields(
            Follow(now.Auth, was.Auth, next.Auth),
            isSaved ? next.Encrypt : Follow(now.Encrypt, was.Encrypt, next.Encrypt),
            isSaved ? next.TrustCert : Follow(now.TrustCert, was.TrustCert, next.TrustCert),
            isSaved ? next.ReadOnly : Follow(now.ReadOnly, was.ReadOnly, next.ReadOnly),
            Follow(now.Database, was.Database, next.Database),
            Follow(now.Login, was.Login, next.Login),
            Follow(now.Password, was.Password, next.Password)));

        // What the user changed stays theirs at the next server too.
        static T Remember<T>(T now, T was, T written) => Equals(now, was) ? written : was;

        _filled = new ServerFields(
            Remember(now.Auth, was.Auth, _filled.Auth),
            isSaved ? _filled.Encrypt : Remember(now.Encrypt, was.Encrypt, _filled.Encrypt),
            isSaved ? _filled.TrustCert : Remember(now.TrustCert, was.TrustCert, _filled.TrustCert),
            isSaved ? _filled.ReadOnly : Remember(now.ReadOnly, was.ReadOnly, _filled.ReadOnly),
            Remember(now.Database, was.Database, _filled.Database),
            Remember(now.Login, was.Login, _filled.Login),
            Remember(now.Password, was.Password, _filled.Password));

        if (now.Database == was.Database)
        {
            _databaseEntered = false;
            _databaseEmptied = false;
        }
    }

    private void ServerNameChanged()
    {
        var name = ServerNameBox.Text?.Trim() ?? "";
        var moved = !SameName(name, _namedServer);
        _namedServer = name;

        if (moved)
        {
            // The status line describes the server named in the box, so it goes when the name
            // changes. A running attempt keeps its own.
            if (!_connecting)
                StatusText.Text = "";

            // A pick or the session's database shown for the other server goes with it.
            RestoreHeldDatabase();
        }

        if (_listedServer != null && !SameName(name, _listedServer))
            ClearDatabaseList();

        if (!_writingFields)
        {
            FollowTypedServer();
            if (moved)
                ShowDatabaseToBeOpened();
        }
    }

    /// <summary>Drops a database list that came from another server.</summary>
    private void ClearDatabaseList()
    {
        _listedServer = null;
        _listedThrough = "";
        SetDatabaseListAvailable(false);
        WriteDatabaseList(() => DatabaseList.ItemsSource = null);
        StatusText.Text = "";
    }

    /// <summary>Takes a name the dialog put in the box out again, for what it replaced.</summary>
    private void RestoreHeldDatabase()
    {
        if (_heldDatabase is not { } held) return;

        _heldDatabase = null;
        WriteDatabaseList(() => DatabaseInputBox.Text = held);
    }

    /// <summary>The session's (or the plan's) database, when it applies to this server.</summary>
    private string? SessionDatabaseFor(string server) =>
        _currentServer == null || SameName(server, _currentServer) ? _currentDatabase : null;

    /// <summary>
    /// Puts in the box what Connect would open when that is not the entered database: the user's
    /// pick for the server now named, or else the session's database. The session's does not go
    /// over a name the user typed or a saved one they picked, over a box they emptied, or past
    /// a list that does not have it.
    /// </summary>
    private void ShowDatabaseToBeOpened()
    {
        var server = ServerNameBox.Text?.Trim() ?? "";
        if (_pickedDatabase != null && SameName(server, _pickedServer))
        {
            ShowPick();
            return;
        }

        if (_databaseEmptied || (_databaseEntered && !string.IsNullOrWhiteSpace(EnteredDatabase))) return;
        if (SessionDatabaseFor(server) is not { } current) return;
        if (DatabaseList.ItemsSource is IEnumerable<string> listed
            && !listed.Contains(current, StringComparer.OrdinalIgnoreCase)) return;

        ShowDatabase(current);
    }

    private void SetDatabaseListAvailable(bool available)
    {
        if (!available)
            DatabaseDropdown.IsOpen = false;
        DatabaseDropdownButton.IsEnabled = available;
        ToolTip.SetTip(DatabaseDropdownButton, available ? null : NoDatabaseListTip);
    }

    /// <summary>The user typed in the box, which replaces whatever the dialog put there.</summary>
    private void DatabaseNameChanged()
    {
        if (_writingFields || _writingDatabaseList) return;

        _databaseEntered = true;
        _databaseEmptied = string.IsNullOrWhiteSpace(DatabaseInputBox.Text);
        _typedWhileConnecting = _connecting;
        _heldDatabase = null;
        _pickedDatabase = null;
        _pickedServer = null;
        WriteDatabaseList(() => DatabaseList.SelectedIndex = -1);
    }

    /// <summary>Changes the box or the list without the change counting as the user's typing.</summary>
    private void WriteDatabaseList(Action write)
    {
        _writingDatabaseList = true;
        try
        {
            write();
        }
        finally
        {
            _writingDatabaseList = false;
        }
    }

    /// <summary>
    /// Puts the dialog's choice in the box. A choice the box already holds leaves the box as it is.
    /// </summary>
    private void ShowDatabase(string database)
    {
        if (DatabaseInputBox.Text?.Trim() == database) return;

        var held = _heldDatabase ?? DatabaseInputBox.Text ?? "";
        var backToIt = held.Trim() == database;
        _heldDatabase = backToIt ? null : held;
        WriteDatabaseList(() => DatabaseInputBox.Text = backToIt ? held : database);
    }

    /// <summary>Puts the user's pick in the box. The entered database becomes the one its list was read through.</summary>
    private void ShowPick()
    {
        _heldDatabase = _pickedThrough;
        WriteDatabaseList(() => DatabaseInputBox.Text = _pickedDatabase);
    }

    private void PickDatabase(string? database)
    {
        if (string.IsNullOrEmpty(database)) return;

        _pickedDatabase = database;
        _pickedServer = _listedServer;
        _pickedThrough = _listedThrough;
        ShowPick();
        // The box keeps the caret where it was in the old name, which is the middle of a longer one.
        var end = DatabaseInputBox.Text?.Length ?? 0;
        DatabaseInputBox.CaretIndex = end;
        DatabaseInputBox.SelectionStart = end;
        DatabaseInputBox.SelectionEnd = end;
    }

    private void DatabaseDropdownButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DatabaseDropdown.IsOpen)
            DatabaseDropdown.IsOpen = false;
        else
            OpenDatabaseList();
    }

    /// <summary>
    /// Opens the whole list, on the database in the box when it is one of them, else on the first
    /// that starts with what the box holds, else at the top.
    /// </summary>
    private void OpenDatabaseList()
    {
        if (DatabaseList.ItemsSource is not IEnumerable<string> databases) return;

        var names = databases.ToList();
        var text = DatabaseInputBox.Text?.Trim() ?? "";
        var inBox = FindDatabase(names, text);
        if (inBox < 0)
            inBox = names.FindIndex(d => d.StartsWith(text, StringComparison.OrdinalIgnoreCase));
        DatabaseList.SelectedIndex = Math.Max(inBox, 0);

        DatabaseDropdown.MinWidth = DatabaseGrid.Bounds.Width;
        DatabaseDropdown.IsOpen = true;

        // The rows exist only once the popup has been laid out.
        Dispatcher.UIThread.Post(() =>
        {
            if (!DatabaseDropdown.IsOpen) return;
            DatabaseList.ScrollIntoView(DatabaseList.SelectedIndex);
            DatabaseList.ContainerFromIndex(DatabaseList.SelectedIndex)?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void CloseDatabaseList()
    {
        DatabaseDropdown.IsOpen = false;
        DatabaseInputBox.Focus();
    }

    private void DatabaseList_Tapped(object? sender, TappedEventArgs e)
    {
        var row = (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (row == null) return;

        PickDatabase(row.DataContext?.ToString());
        CloseDatabaseList();
    }

    /// <summary>
    /// Down, with or without Alt, opens the database list from the box. Enter and Escape belong
    /// to the list while it is open, and Tab leaves it for what follows the box.
    /// </summary>
    private void DatabaseDropdown_KeyDown(object? sender, KeyEventArgs e)
    {
        if (DatabaseDropdown.IsOpen)
        {
            if (e.Key == Key.Tab)
            {
                CloseDatabaseList();
                FocusManager?.TryMoveFocus(e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                    ? NavigationDirection.Previous
                    : NavigationDirection.Next);
                e.Handled = true;
                return;
            }

            if (e.Key is not (Key.Enter or Key.Escape)) return;

            if (e.Key == Key.Enter && DatabaseList.IsKeyboardFocusWithin)
                PickDatabase(DatabaseList.SelectedItem?.ToString());
            CloseDatabaseList();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Alt
            && (DatabaseInputBox.IsFocused || DatabaseDropdownButton.IsFocused)
            && DatabaseDropdownButton.IsEnabled)
        {
            OpenDatabaseList();
            e.Handled = true;
        }
    }

    private void ServerList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_searchingServers)
            PickSavedServer(ServerList.SelectedItem?.ToString());
    }

    private void ServerList_Tapped(object? sender, TappedEventArgs e)
    {
        var row = (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (row != null)
            PickSavedServer(row.DataContext?.ToString());
    }

    /// <summary>Enter and Escape belong to the saved server list while it is open.</summary>
    private void ServerDropdown_KeyDown(object? sender, KeyEventArgs e)
    {
        if (!ServerDropdown.IsOpen || e.Key is not (Key.Enter or Key.Escape)) return;

        /* Only a key from inside the list picks. From anywhere else the list's selection is the
           server picked last time, and applying it again would replace what was typed since. */
        if (e.Key == Key.Enter && ServerList.IsKeyboardFocusWithin)
            PickSavedServer(ServerList.SelectedItem?.ToString());
        ServerDropdown.IsOpen = false;
        e.Handled = true;
    }

    private void PickSavedServer(string? serverName)
    {
        if (string.IsNullOrEmpty(serverName)) return;

        ServerDropdown.IsOpen = false;

        var saved = FindSaved(serverName);
        if (saved == null) return;

        ApplySavedConnection(saved);
        _databaseEntered = true;
        _databaseEmptied = false;

        // All of the saved settings were asked for, so an earlier pick for this server goes.
        if (SameName(_pickedServer, saved.ServerName))
        {
            _pickedDatabase = null;
            _pickedServer = null;
        }

        WriteDatabaseList(() => DatabaseList.SelectedIndex = -1);
        ShowDatabaseToBeOpened();
        // Picking closes the list, so the focus moves on.
        FocusFirstNeeded();
    }

    private void AuthType_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // A XAML-wired selection (EncryptBox already has one) fires while the XAML is still
        // loading, before the named fields exist, so read the sender and check what we touch.
        if (LoginPanel is null || PasswordPanel is null) return;
        if ((sender as ComboBox)?.SelectedItem is not ComboBoxItem item) return;
        var authType = item.Tag?.ToString();

        var showLogin = authType is "SqlServer" or "EntraMFA";
        var showPassword = authType == "SqlServer";

        LoginPanel.IsVisible = showLogin;
        PasswordPanel.IsVisible = showPassword;

        UpdateConnectEnabled();
    }

    private void RequiredField_TextChanged(object? sender, TextChangedEventArgs e)
    {
        UpdateConnectEnabled();
    }

    /// <summary>
    /// Connect is available as soon as the fields a connection actually needs are filled in:
    /// a server name, plus a login and password when SQL Server authentication is selected.
    /// Testing the connection first is optional, so Connect never sits disabled with no reason.
    /// </summary>
    private void UpdateConnectEnabled()
    {
        // Same story: a TextChanged during XAML load can land here before these are assigned.
        if (ConnectButton is null || ServerNameBox is null ||
            LoginBox is null || PasswordBox is null || AuthTypeBox is null)
            return;

        var hasServer = !string.IsNullOrWhiteSpace(ServerNameBox.Text);
        var needsCredentials = GetSelectedAuthType() == AuthenticationTypes.SqlServer;
        var hasCredentials = !needsCredentials ||
            (!string.IsNullOrWhiteSpace(LoginBox.Text) && !string.IsNullOrEmpty(PasswordBox.Text));

        ConnectButton.IsEnabled = !_connecting && hasServer && hasCredentials;
    }

    private async void TestConnection_Click(object? sender, RoutedEventArgs e)
    {
        // Optional secondary action: validate the settings and fill the database list so the
        // user can browse databases before connecting.
        await ConnectAndLoadDatabasesAsync(openSelected: false);
    }

    /// <summary>
    /// Opens a connection with the current settings and fills the database list with the
    /// databases the login can see. Shared by Test Connection and Connect so both take the same
    /// path. Reports progress and failures in StatusText; returns the databases and the one
    /// selected when the connection opened, null when it did not or when another server is in
    /// the box by then. Missing is true when the box showed a database the server did not list.
    /// With <paramref name="openSelected"/>, the selected database must open too, unless Missing
    /// keeps the dialog open anyway. Selected is then the name the server gives it.
    /// </summary>
    private async Task<(List<string> Databases, string? Selected, bool Missing)?> ConnectAndLoadDatabasesAsync(
        bool openSelected)
    {
        var serverName = ServerNameBox.Text?.Trim();
        if (string.IsNullOrEmpty(serverName))
        {
            ShowError("Enter a server name");
            return null;
        }

        // For Azure SQL DB / JIT access the login often can't open master, so connect
        // through the database the user named (if any) instead of the hardcoded master.
        var typedDatabase = EnteredDatabase.Trim();
        var databaseEntered = _databaseEntered;
        var databaseEmptied = _databaseEmptied;
        var shown = DatabaseInputBox.Text?.Trim() ?? "";
        var connectDatabase = string.IsNullOrEmpty(typedDatabase) ? "master" : typedDatabase;

        StatusText.Text = ConnectingStatus;
        StatusText.Foreground = StatusBrush("ForegroundBrush", Avalonia.Media.Brushes.White);
        _connecting = true;
        _typedWhileConnecting = false;
        _usedServer = serverName;
        TestButton.IsEnabled = false;
        UpdateConnectEnabled();
        // Connect opens the name that is in the box now. A name typed during a test stays.
        DatabaseInputBox.IsReadOnly = openSelected;
        string? opening = null;

        try
        {
            var connection = BuildServerConnection();
            // Read once: the login fields stay editable, and both connections use the same login.
            var login = LoginBox.Text?.Trim();
            var password = PasswordBox.Text;
            var connectionString = connection.GetConnectionString(login, password, connectDatabase);

            var databases = await ListDatabasesAsync(connectionString);
            if (LeftServer(serverName)) return null;

            // The named database is reachable (OpenAsync succeeded), so make sure it's
            // selectable even if enumeration didn't surface it (restricted JIT permissions).
            if (!string.IsNullOrEmpty(typedDatabase) &&
                !databases.Contains(typedDatabase, StringComparer.OrdinalIgnoreCase))
                databases.Insert(0, typedDatabase);

            var selected = SelectPreferredDatabase(
                databases, serverName, typedDatabase, databaseEntered, databaseEmptied);

            var missing = !_typedWhileConnecting && selected != null && shown.Length > 0
                && !databases.Contains(shown, StringComparer.OrdinalIgnoreCase);

            /* The server also lists databases this login cannot enter. A name that is in the list
               in another case only is asked for too: the server knows whether it is that database. */
            if (openSelected && !missing && !_closed && selected != null
                && (selected != connectDatabase || !databases.Contains(selected)))
            {
                opening = selected;
                // A pick made now would not be the database that opens.
                SetDatabaseListAvailable(false);
                selected = await OpenDatabaseAsync(connection.GetConnectionString(login, password, selected));
                if (LeftServer(serverName)) return null;
                // The callers' database boxes select the name from this list.
                if (!databases.Contains(selected))
                    databases.Insert(0, selected);
            }

            if (missing)
            {
                StatusText.Text = $"{shown} is not in this server's database list. Connect will open {selected}.";
                StatusText.Foreground = StatusBrush("WarningBrush", Avalonia.Media.Brushes.Orange);
                StatusScroll.Offset = default;
            }
            else
            {
                StatusText.Text = $"Connected ({databases.Count} databases)";
                StatusText.Foreground = StatusBrush("SuccessBrush", Avalonia.Media.Brushes.LimeGreen);
            }

            return (databases, selected, missing);
        }
        catch (Exception ex)
        {
            if (LeftServer(serverName)) return null;
            // The database list stays: the one in it belongs to the server in the box.
            ShowError(opening != null
                ? $"Could not open {opening}. {ex.Message}"
                : OpenFailureMessage(ex.Message, (ex as SqlException)?.Number, typedDatabase.Length > 0));
            return null;
        }
        finally
        {
            _connecting = false;
            DatabaseInputBox.IsReadOnly = false;
            if (opening != null)
                SetDatabaseListAvailable(_listedServer != null);
            TestButton.IsEnabled = true;
            UpdateConnectEnabled();
        }
    }

    /// <summary>
    /// The error for a connection that did not open. 4060 and 916 say the database was refused,
    /// and with no name entered that database was master.
    /// </summary>
    internal static string OpenFailureMessage(string message, int? sqlError, bool nameEntered) =>
        !nameEntered && sqlError is 4060 or 916
            ? message + " If this login cannot open master, type the database name."
            : message;

    /// <summary>
    /// True when the box no longer names <paramref name="serverName"/>, or the fields were filled
    /// again since the attempt began, so what the server answered is not shown. Takes the progress message down with it.
    /// </summary>
    private bool LeftServer(string serverName)
    {
        if (_usedServer != null && SameName(ServerNameBox.Text?.Trim(), serverName)) return false;
        if (StatusText.Text == ConnectingStatus) StatusText.Text = "";
        return true;
    }

    /// <summary>
    /// Fills the list and puts the chosen database in the box, in order: the user's own pick for
    /// this server, the entered database when the user typed it or picked a saved server, the
    /// database a reconnecting session is on (or a plan came from), the entered database, then
    /// master. A saved database is a reachability hint for logins that can't open master, so a
    /// pre-filled one does not outrank the session's own database.
    ///
    /// <para>A name the list has in another case only is returned as it was asked for. On a
    /// case-sensitive server the listed one is another database.</para>
    /// </summary>
    internal string? SelectPreferredDatabase(
        List<string> databases, string server, string? typedDatabase, bool databaseEntered,
        bool databaseEmptied = false)
    {
        var candidates = new[]
        {
            SameName(server, _pickedServer) ? _pickedDatabase : null,
            databaseEntered ? typedDatabase : null,
            databaseEntered && databaseEmptied ? null : SessionDatabaseFor(server),
            typedDatabase,
            "master",
        };

        var index = databases.Count > 0 ? 0 : -1;
        var name = index < 0 ? null : databases[index];
        var picked = false;
        var byDefault = true;
        for (var i = 0; i < candidates.Length; i++)
        {
            if (string.IsNullOrEmpty(candidates[i])) continue;
            var found = FindDatabase(databases, candidates[i]);
            if (found < 0) continue;
            index = found;
            picked = i == 0;
            byDefault = i == candidates.Length - 1;
            name = byDefault ? databases[found] : candidates[i];
            break;
        }

        WriteDatabaseList(() =>
        {
            DatabaseList.ItemsSource = databases;
            DatabaseList.SelectedIndex = index;
        });
        _listedServer = server;
        _listedThrough = typedDatabase?.Trim() ?? "";
        SetDatabaseListAvailable(index >= 0);

        if (name == null) return null;

        // Master by default is what the empty box and its placeholder already say.
        if (!_typedWhileConnecting)
        {
            if (byDefault && SameName(name, "master") && string.IsNullOrWhiteSpace(EnteredDatabase))
                RestoreHeldDatabase();
            else if (picked)
            {
                _pickedThrough = _listedThrough;
                ShowPick();
            }
            else
                ShowDatabase(name);
        }

        return name;
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (_connecting) return;

        /* Capture what is about to be validated. All but the database stay editable while the connection
           opens, and ConnectAndLoadDatabasesAsync reads them in this same synchronous block, so
           reading them again after the await could save a server that was never tested. */
        var connection = BuildServerConnection();
        var login = LoginBox.Text?.Trim() ?? "";
        var password = PasswordBox.Text ?? "";
        var typedDatabase = EnteredDatabase.Trim();

        // Single step: connect and enumerate databases here, so Test Connection is never a
        // prerequisite. On failure the message stays in StatusText and the dialog stays open.
        var opened = await ConnectAndLoadDatabasesAsync(openSelected: true);
        if (opened is not { } result)
            return;

        // Cancel stays live while the connection opens, so the dialog may already be gone.
        if (_closed)
            return;

        // The box showed a database this server does not have. It now shows what would open, so
        // the dialog stays for the user to read that, and the next Connect goes ahead.
        if (result.Missing)
            return;

        // Save credentials. The callers read the login back from the store, so a refused save
        // ends here rather than in a session that has no login, or an older one.
        if (connection.AuthenticationType == AuthenticationTypes.SqlServer)
        {
            if (!TryStoreLogin(connection.Id, login, password))
                return;
        }
        else if (connection.AuthenticationType == AuthenticationTypes.EntraMFA)
        {
            if (!string.IsNullOrEmpty(login) && !TryStoreLogin(connection.Id, login, ""))
                return;
        }

        // Save connection to store
        if (!TrySaveConnection(connection))
            return;

        (string Username, string Password)? openedWith = connection.AuthenticationType switch
        {
            AuthenticationTypes.SqlServer => (login, password),
            AuthenticationTypes.EntraMFA when login.Length > 0 => (login, ""),
            _ => null,
        };
        ResultCredentials = new SessionCredentialService(_credentialService, connection.Id, openedWith);
        ResultConnection = connection;
        ResultDatabase = result.Selected ?? (string.IsNullOrEmpty(typedDatabase) ? "master" : typedDatabase);
        ResultDatabases = result.Databases;
        Close(true);
    }

    /// <summary>
    /// Saves <paramref name="connection"/> through the store, reporting why in StatusText rather
    /// than letting the failure escape this async void handler and crash the app. ConnectionStore
    /// throws IOException when it refused to overwrite a connections.json it could not read on
    /// its last load (see ConnectionStore.Save) — a real failure the user needs to see, not a bug
    /// to let past this dialog.
    /// </summary>
    private bool TrySaveConnection(ServerConnection connection)
    {
        try
        {
            _connectionStore.AddOrUpdate(connection);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("The connection was not saved, so it was not opened. " + ex.Message);
            return false;
        }
    }

    private bool TryStoreLogin(string serverId, string login, string password)
    {
        var reason = "";
        try
        {
            if (_credentialService.SaveCredential(serverId, login, password))
                return true;
        }
        catch (Exception ex)
        {
            reason = " " + ex.Message;
        }

        ShowError("The login could not be stored, so the session cannot continue with it. " +
            "Check that the system credential store is unlocked and allows saving." + reason);
        return false;
    }

    private void ShowError(string message)
    {
        StatusText.Text = message;
        StatusText.Foreground = StatusBrush("ErrorBrush", Avalonia.Media.Brushes.OrangeRed);
        StatusScroll.Offset = default;
    }

    private void DropdownButton_Click(object? sender, RoutedEventArgs e)
    {
        ServerDropdown.MinWidth = ServerNameGrid.Bounds.Width;
        ServerDropdown.IsOpen = !ServerDropdown.IsOpen;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }

    private ServerConnection BuildServerConnection()
    {
        var serverName = ServerNameBox.Text?.Trim() ?? "";
        var databaseName = EnteredDatabase.Trim();
        return new ServerConnection
        {
            // A saved server keeps its id, which is the key its login is stored under.
            Id = FindSaved(serverName)?.Id ?? serverName,
            ServerName = serverName,
            DisplayName = serverName,
            DatabaseName = string.IsNullOrEmpty(databaseName) ? null : databaseName,
            AuthenticationType = GetSelectedAuthType(),
            TrustServerCertificate = TrustCertBox.IsChecked == true,
            EncryptMode = GetSelectedEncryptMode(),
            ApplicationIntentReadOnly = ReadOnlyIntentCheckBox.IsChecked == true
        };
    }

    private string GetSelectedAuthType()
    {
        if (AuthTypeBox.SelectedItem is ComboBoxItem item)
            return item.Tag?.ToString() ?? AuthenticationTypes.Windows;
        return AuthenticationTypes.Windows;
    }

    private string GetSelectedEncryptMode()
    {
        if (EncryptBox.SelectedItem is ComboBoxItem item)
            return item.Tag?.ToString() ?? "Mandatory";
        return "Mandatory";
    }

}
