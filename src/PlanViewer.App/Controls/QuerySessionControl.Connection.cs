using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.TextMate;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using TextMateSharp.Grammars;

namespace PlanViewer.App.Controls;

public partial class QuerySessionControl : UserControl
{
    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        await ShowConnectionDialogAsync();
    }

    /// <summary>
    /// Shows the connection dialog and, when the user connects, moves the session to that
    /// connection. Returns false when the dialog was cancelled, so a caller that asked for a
    /// connection for something new (a second Query Store tab) can stop there: the session's
    /// old connection is still in place after a cancel and says nothing about the answer.
    /// </summary>
    private async Task<bool> ShowConnectionDialogAsync()
    {
        // Pass the session's current database so a reconnect comes back to it rather than master.
        var dialog = new ConnectionDialog(_sessionCredentials, _connectionStore, _selectedDatabase,
            _serverConnection?.ServerName, _serverConnection);
        var result = await dialog.ShowDialog<bool?>(GetParentWindow());

        if (result == true && dialog.ResultConnection != null)
            return await UseConnectionAsync(dialog.ResultConnection, dialog.ResultDatabase, dialog.ResultDatabases,
                dialog.ResultCredentials);

        return false;
    }

    /// <summary>
    /// Moves the session to a connection the dialog has just opened. Returns false, with the
    /// reason on the status line and the session unchanged, when its login cannot be read.
    /// </summary>
    internal async Task<bool> UseConnectionAsync(ServerConnection connection, string? database,
        IReadOnlyList<string> databases, ICredentialService? credentials = null)
    {
        var login = credentials ?? _credentialService;
        var connectionString = TryBuildConnectionString(connection, database, login);
        if (connectionString == null) return false;

        _serverConnection = connection;
        _sessionCredentials = login;
        _selectedDatabase = database;
        _connectionString = connectionString;

        /* A new holder for a new connection, made here rather than at the fetch below so a
           document opened while the fetch is still in flight already has the right one to
           read, and handed to the fetch as a parameter so an offset that lands after ANOTHER
           reconnect fills this connection's holder and not the newer one's (E5). The
           connection string is captured for the same reason. */
        var serverOffset = BeginServerConnection();
        var offsetConnectionString = _connectionString;

        /* A database metadata fetch still running from before this reconnect was built from
           the previous server's connection string. Left alone it can land after
           FetchServerMetadataAsync below has replaced _serverMetadata, and write the old
           server's database rows into the new server's metadata (E7). The fetch this block
           makes itself is the newest pick and owns the result. */
        _databaseMetadataCts?.Cancel();

        // The last server's facts are not this one's, and its own are not read yet.
        _serverMetadata = null;

        /* Now, and not when the facts are in: the old server's Overview would otherwise stay live,
           and its drill-down would open the picked database name on the new server. */
        InvalidateOverviewView();

        ServerLabel.Text = _serverConnection.ApplicationIntentReadOnly
            ? $"{_serverConnection.ServerName} (Read-only)"
            : _serverConnection.ServerName;
        /* The label sits in a width-pinned slot so connecting cannot shove the rest of the
           toolbar sideways, which means a long server name ellipsizes — the hover is where
           the rest of it has to live. */
        ToolTip.SetTip(ServerLabel, ServerLabel.Text);
        ServerLabel.BindBrush(TextBlock.ForegroundProperty, "SuccessBrush");
        ConnectButton.Content = Helpers.AppIcons.MakeContent(Helpers.AppIcons.Connect, "Reconnect");

        /* Connecting is the one way a fresh session stops being empty without a keystroke
           or a document, so neither of the overlay's other triggers will fire — without
           this, the "Get started" panel keeps covering the editor and offering "Connect to
           a server" on a session that just did (#540). Before the awaits below, so the
           editor appears the moment the dialog closes rather than after three round trips
           to the server. */
        RefreshEmptyState();

        /* The dialog only closes with true after it opened this connection and enumerated
           these databases — through the database the user named, which is the one some
           logins (Azure SQL DB, JIT access) can open when master is off limits. Asking
           again here through a second, hardcoded-master connection was a wasted round trip
           whose swallowed failure left a green toolbar over a dead database picker. */
        ShowDatabases(databases, database);

        // What asks the server's facts of this connection waits for this: see ShowOverviewCoreAsync.
        // Asynchronously, or the waiters would run here, before the rest of the connect.
        var factsRead = new TaskCompletionSource<ServerMetadata?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectRead = factsRead.Task;
        ServerMetadata? facts = null;
        try
        {
            facts = await FetchServerMetadataAsync(serverOffset);
            await ServerUtcOffsetFetcher(offsetConnectionString, serverOffset);
        }
        finally
        {
            factsRead.SetResult(facts);
        }

        await FetchDatabaseMetadataAsync();

        ExecuteButton.IsEnabled = true;
        ExecuteEstButton.IsEnabled = true;
        return true;
    }

    /// <summary>
    /// Completes when the latest connect has read the server's facts and offset. Its result is
    /// those facts, also when a later connect has taken the session over, or null when unread.
    /// </summary>
    private Task<ServerMetadata?> _connectRead = Task.FromResult<ServerMetadata?>(null);

    /// <summary>
    /// Connects this session as <paramref name="other"/> is connected, if it is. It asks the server
    /// again, as any connect does.
    /// </summary>
    internal void ConnectAs(QuerySessionControl other)
    {
        if (other._serverConnection == null || other._connectionString == null) return;

        ServerMetadataFetcher = other.ServerMetadataFetcher;
        ServerUtcOffsetFetcher = other.ServerUtcOffsetFetcher;
        DatabaseMetadataFetcher = other.DatabaseMetadataFetcher;
        _ = ConnectReportingAsync(other._serverConnection, other._selectedDatabase,
            other.DatabaseBox.Items.OfType<string>().ToList(), other._sessionCredentials);
    }

    /// <summary><see cref="UseConnectionAsync"/> for a caller that does not await it.</summary>
    private async Task ConnectReportingAsync(ServerConnection connection, string? database,
        IReadOnlyList<string> databases, ICredentialService credentials)
    {
        try
        {
            await UseConnectionAsync(connection, database, databases, credentials);
        }
        catch (Exception ex)
        {
            SetStatusFromException(ex);
        }
    }

    /// <summary>
    /// The connection string for <paramref name="database"/>, or null with the reason on the
    /// status line when the stored login cannot be read. The callers are event handlers, where
    /// an exception that escapes ends the app.
    /// </summary>
    private string? TryBuildConnectionString(ServerConnection connection, string? database,
        ICredentialService? credentials = null)
    {
        try
        {
            return connection.GetConnectionString(credentials ?? _sessionCredentials, database);
        }
        catch (Exception ex)
        {
            SetStatusFromException(ex);
            return null;
        }
    }

    /// <summary>
    /// Fills the database picker for a new connection and puts it on <paramref name="database"/>.
    /// The picker keeps its old selection over a new list that holds it, and says so as if the user
    /// had picked it, so none of this counts as a pick (#888).
    /// </summary>
    private void ShowDatabases(IReadOnlyList<string> databases, string? database)
    {
        _writingDatabaseList = true;
        try
        {
            DatabaseBox.ItemsSource = databases;
            DatabaseBox.IsEnabled = true;
            DatabaseBox.SelectedIndex = -1;
            DatabaseBox.SelectedItem = databases.FirstOrDefault(d => d == database);
        }
        finally
        {
            _writingDatabaseList = false;
        }
    }

    private bool _writingDatabaseList;

    private async void Database_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_writingDatabaseList || _serverConnection == null || DatabaseBox.SelectedItem == null) return;

        _selectedDatabase = DatabaseBox.SelectedItem.ToString();
        // Null when the login cannot be read: the session then asks to connect again, rather
        // than running against the database the picker no longer shows.
        _connectionString = TryBuildConnectionString(_serverConnection, _selectedDatabase);

        // Refresh database metadata for the new context
        await FetchDatabaseMetadataAsync();
    }

    /// <summary>
    /// Selects <paramref name="db"/> in the database picker if it is one of the databases the
    /// picker already knows about, using the same match the connect block above uses to restore
    /// a remembered database. Selecting it runs <see cref="Database_SelectionChanged"/> exactly
    /// as a user's own pick would, which is what actually sets <c>_selectedDatabase</c> and
    /// <c>_connectionString</c> and refreshes the metadata — so this never writes either field
    /// itself. Returns whether a match was found; the Overview's drill-down
    /// (QuerySessionControl.Views.cs) opens its Query Store tab either way, so a database the
    /// picker does not know about — one created after connect, most likely — just leaves the
    /// session on whatever database it already had (E1).
    /// </summary>
    internal bool TrySelectDrilledDatabase(string db)
    {
        for (int i = 0; i < DatabaseBox.Items.Count; i++)
        {
            if (DatabaseBox.Items[i]?.ToString() == db)
            {
                DatabaseBox.SelectedIndex = i;
                return true;
            }
        }

        return false;
    }

    /// <param name="connect">
    /// The offset holder of the connect that is asking. Every connect makes its own, so it also
    /// says whether a later connect has taken the session over while this fetch was out.
    /// </param>
    /// <returns>The facts read, whether or not the session kept them.</returns>
    private async Task<ServerMetadata?> FetchServerMetadataAsync(ServerUtcOffset connect)
    {
        if (_connectionString == null) return null;
        ServerMetadata? facts = null;
        try
        {
            facts = await ServerMetadataFetcher(_connectionString);
        }
        catch
        {
            // Non-fatal — advice will just lack server context
        }

        // For the time zone query that follows, on this connect's own holder.
        connect.EngineEdition = facts?.EngineEdition;

        if (!ReferenceEquals(connect, _serverOffset)) return facts;

        _serverMetadata = facts;
        GiveFactsToWaitingPlans();
        return facts;
    }

    /// <summary>
    /// How a connect asks the server for its facts and for its offset from UTC. Seams for tests,
    /// which have no server to ask. The database facts use <see cref="DatabaseMetadataFetcher"/>.
    /// </summary>
    internal Func<string, Task<ServerMetadata>> ServerMetadataFetcher { get; set; }
        = connectionString => ServerMetadataService.FetchServerMetadataAsync(connectionString);

    internal Func<string?, ServerUtcOffset, Task> ServerUtcOffsetFetcher { get; set; } = FetchServerUtcOffset;

    /// <summary>
    /// Starts the offset holder for a new connection. A connect replaces the holder instead of
    /// reusing it: documents already open keep the old one, because their data came from the old
    /// server, and documents opened from here on get this one. Internal so a test can connect
    /// without a server — the connect block calls this and nothing else makes a holder (E5).
    /// </summary>
    internal ServerUtcOffset BeginServerConnection()
    {
        _serverOffset = new ServerUtcOffset();
        return _serverOffset;
    }

    /// <summary>
    /// Asks the server it just connected to for its offset from UTC and fills
    /// <paramref name="target"/> with it, then asks for its time zone. Takes the connection string
    /// and the holder rather than reading the session's fields, so the answer lands on the
    /// connection that asked even if the session has reconnected in the meantime. A failed offset
    /// query leaves the holder at zero, and a failed zone query leaves it with the offset alone.
    /// </summary>
    private static async Task FetchServerUtcOffset(string? connectionString, ServerUtcOffset target)
    {
        if (connectionString == null) return;
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT DATEDIFF(MINUTE, GETUTCDATE(), GETDATE()), GETUTCDATE();", conn);
            await using (var clock = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow))
            {
                if (await clock.ReadAsync())
                {
                    target.Minutes = clock.GetInt32(0);
                    target.ClockAhead = DateTime.SpecifyKind(clock.GetDateTime(1), DateTimeKind.Utc) - DateTime.UtcNow;
                }
            }

            // The zone, in commands of their own: a failure here leaves the offset set above.
            var known = target.EngineEdition;
            if (known == null)
            {
                // The server's facts could not be read, so the edition is asked for here.
                await using var editionCmd = new SqlCommand(
                    "SELECT CONVERT(integer, SERVERPROPERTY('EngineEdition'));", conn);
                known = await editionCmd.ExecuteScalarAsync() as int?;
            }

            if (known is not { } edition)
                return;

            await using var zoneCmd = new SqlCommand(ServerTimeZoneSql(edition, conn.ServerVersion), conn);
            await using var zone = await zoneCmd.ExecuteReaderAsync(CommandBehavior.SingleRow);
            if (await zone.ReadAsync())
                target.UseTimeZone(ServerTimeZoneId(zone), DateTime.UtcNow);
        }
        catch { }
    }

    /// <summary>
    /// The zone id in the row <see cref="ServerTimeZoneSql"/> returns, or null when it names none.
    /// A server with automatic clock changes turned off keeps one offset all year, so its zone's
    /// rules do not apply to it.
    /// </summary>
    internal static string? ServerTimeZoneId(IDataRecord row) =>
        row["dynamic_daylight_time_disabled"] is 1 ? null : row["time_zone_id"] as string;

    /// <summary>
    /// The query for the server's Windows time zone id: one row, which
    /// <see cref="ServerTimeZoneId"/> reads. SQL Server 2022 and later, Azure SQL Database (engine
    /// edition 5), Managed Instance (8) and SQL database in Fabric (12) have CURRENT_TIMEZONE_ID().
    /// Naming it on an older version is a compile error, so the version chooses. Those read the
    /// Windows registry, which fails on Linux. A login that may not run xp_regread gets NULL without
    /// a call, so nothing is denied and logged. One that may run it but is refused the key gets NULL
    /// too, not a failed batch.
    /// </summary>
    internal static string ServerTimeZoneSql(int engineEdition, string serverVersion)
    {
        var hasFunction = engineEdition is 5 or 8 or 12
            || (int.TryParse(serverVersion.Split('.')[0], out var major) && major >= 16);

        return hasFunction
            ? @"
SELECT
    time_zone_id = CURRENT_TIMEZONE_ID(),
    dynamic_daylight_time_disabled = CONVERT(integer, NULL);"
            : @"
DECLARE
    @time_zone_id nvarchar(256),
    @dynamic_daylight_time_disabled integer;

IF HAS_PERMS_BY_NAME(N'master.dbo.xp_regread', N'OBJECT', N'EXECUTE') = 1
BEGIN
    /*
    A login granted the procedure can still be refused the key. That gives NULL,
    and the second read is skipped.
    */
    BEGIN TRY
        EXECUTE master.dbo.xp_regread
            N'HKEY_LOCAL_MACHINE',
            N'SYSTEM\CurrentControlSet\Control\TimeZoneInformation',
            N'TimeZoneKeyName',
            @time_zone_id OUTPUT;

        /*
        The value is missing on some machines, and a failed read keeps the zone.
        */
        BEGIN TRY
            EXECUTE master.dbo.xp_regread
                N'HKEY_LOCAL_MACHINE',
                N'SYSTEM\CurrentControlSet\Control\TimeZoneInformation',
                N'DynamicDaylightTimeDisabled',
                @dynamic_daylight_time_disabled OUTPUT;
        END TRY
        BEGIN CATCH
            SET @dynamic_daylight_time_disabled = NULL;
        END CATCH;
    END TRY
    BEGIN CATCH
        SET @time_zone_id = NULL;
    END CATCH;
END;

SELECT
    time_zone_id = @time_zone_id,
    dynamic_daylight_time_disabled = @dynamic_daylight_time_disabled;";
    }

    private async Task FetchDatabaseMetadataAsync()
    {
        /* Before the early return: a pick whose login cannot be read has no connection string,
           and the fetch before it must still not land. The facts held now describe the database
           before this pick, so they go at once and a failed fetch leaves none (#819). */
        _databaseMetadataCts?.Cancel();
        if (_serverMetadata != null)
            _serverMetadata.Database = null;

        var facts = _serverMetadata;
        if (_connectionString == null || facts == null) return;

        /* The database picker can change again before this lands — Database_SelectionChanged
           calls this on every pick, and nothing stopped an older fetch from landing after a
           newer one and overwriting _serverMetadata.Database with the wrong database's rows
           (E7). Same shape as the Query Store grid's own database check
           (QueryStoreGridControl.QsDatabase_SelectionChanged). Cancelled, never disposed: the
           older fetch reads its own token when it wakes, and Token on a disposed source throws. */
        var cts = new CancellationTokenSource();
        _databaseMetadataCts = cts;

        try
        {
            var database = await DatabaseMetadataFetcher(
                _connectionString, facts, cts.Token);
            if (cts.Token.IsCancellationRequested) return; // superseded — the newer pick owns this

            facts.Database = database;
        }
        catch (OperationCanceledException)
        {
            // superseded — the newer pick owns this
        }
        catch
        {
            // Non-fatal — advice will just lack database context
        }
    }
}
