using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using PlanViewer.Core.Models;

namespace PlanViewer.App.Services;

public class ConnectionStore
{
    // Not readonly only because RedirectForTestHost exists; nothing in the product assigns
    // these outside the static field initializers below (mirrors AppSettingsService).
    private static string ConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".planview");

    private static string ConfigFile = Path.Combine(ConfigDir, "connections.json");

    /// <summary>The file whose open handle is the save lock. It holds nothing and stays.</summary>
    internal static string SaveLockPath => Path.Combine(ConfigDir, "connections.lock");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// Set by <see cref="Load"/> when <see cref="ConfigFile"/> exists but could not even be read
    /// (locked, permissions), and cleared by the next Load that reads it. <see cref="Save"/>
    /// refuses to write while this is set — see <see cref="SettingsFileStore"/> for why.
    /// </summary>
    private static bool _saveBlocked;

    /// <summary>
    /// Points this store at a throwaway directory for the test host, the same way
    /// <see cref="AppSettingsService.RedirectStorageForTestHost"/> does for appsettings.json.
    /// Without it, a test that exercised a save path would write the developer's own saved
    /// server list — this store's path used to be a plain static readonly field under the real
    /// per-user profile, with no such seam.
    /// </summary>
    internal static void RedirectForTestHost(string directory)
    {
        ConfigDir = directory;
        ConfigFile = Path.Combine(directory, "connections.json");
        _saveBlocked = false;
    }

    /// <summary>
    /// The file connections are read from and written to right now. Exposed so the test suite
    /// can read and write it directly (mirrors <see cref="AppSettingsService.SettingsFilePath"/>).
    /// </summary>
    internal static string ConfigFilePath => ConfigFile;

    public virtual List<ServerConnection> Load() => Load(out _);

    private List<ServerConnection> Load(out bool unreadable)
    {
        var outcome = SettingsFileStore.Read<List<ServerConnection>>(
            ConfigFile,
            nameof(ConnectionStore),
            json => JsonSerializer.Deserialize<List<ServerConnection>>(json),
            out var parsed);

        unreadable = outcome == SettingsFileStore.ReadOutcome.Unreadable;
        _saveBlocked = unreadable;

        return parsed ?? new List<ServerConnection>();
    }

    /// <summary>
    /// Writes the list as given. Throws <see cref="IOException"/>, rather than overwriting the
    /// file, if the last <see cref="Load"/> found <see cref="ConfigFile"/> unreadable.
    ///
    /// <para>It takes no save lock. The app saves through <see cref="AddOrUpdate"/>, which holds
    /// the lock around its read and this write. Internal only so that tests can set up a list.</para>
    /// </summary>
    internal void Save(List<ServerConnection> connections)
    {
        if (_saveBlocked)
            throw SettingsFileStore.UnreadableSaveRefused(ConfigFile);

        Directory.CreateDirectory(ConfigDir);
        var json = JsonSerializer.Serialize(connections, JsonOptions);
        AtomicFile.WriteAllText(ConfigFile, json);
    }

    /// <summary>
    /// Adds or updates one connection in the list on disk. The read and the write are done under
    /// the save lock, so another copy's save cannot land between them and be lost.
    /// </summary>
    public void AddOrUpdate(ServerConnection connection)
    {
        Directory.CreateDirectory(ConfigDir);
        using var held = SettingsFileStore.TryLockForSave(SaveLockPath, nameof(ConnectionStore));

        // This call's own read decides, not _saveBlocked alone: a Load on another thread (the
        // MCP server's) can clear that flag between this read and the Save below.
        var connections = Load(out var unreadable);
        if (unreadable)
            throw SettingsFileStore.UnreadableSaveRefused(ConfigFile);

        var existing = connections.FirstOrDefault(c =>
            c.ServerName.Equals(connection.ServerName, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.AuthenticationType = connection.AuthenticationType;
            existing.EncryptMode = connection.EncryptMode;
            existing.TrustServerCertificate = connection.TrustServerCertificate;
            existing.ApplicationIntentReadOnly = connection.ApplicationIntentReadOnly;
            existing.DisplayName = connection.DisplayName;
            existing.DatabaseName = connection.DatabaseName;
            existing.LastConnected = DateTime.Now;
        }
        else
        {
            connection.CreatedDate = DateTime.Now;
            connection.LastConnected = DateTime.Now;
            connections.Add(connection);
        }

        Save(connections);
    }
}
