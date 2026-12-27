using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlanViewer.App.Services;

internal static class SettingsFile
{
    public static string Path { get; private set; } = DefaultPath();

    private static string DefaultPath() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".planview", "settings.json");

    /// <summary>
    /// Points this store at a throwaway directory for the test host, the same way
    /// <see cref="AppSettingsService.RedirectStorageForTestHost"/> does for appsettings.json.
    ///
    /// <para>This file holds the MCP port and the proxy configuration, which Settings &gt;
    /// Integrations writes. Without the redirect a test that exercised that save path would
    /// rewrite the developer's own settings.json — the failure mode that made the sibling
    /// redirect necessary in the first place. When this is never called the path keeps its
    /// default, so the real app is untouched.</para>
    /// </summary>
    internal static void RedirectForTestHost(string directory)
    {
        Path = System.IO.Path.Combine(directory, "settings.json");
    }

    /// <summary>The file whose open handle is the save lock. It holds nothing and stays.</summary>
    internal static string SaveLockPath =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "settings.lock");

    private static readonly JsonDocumentOptions ParseOptions = new() { AllowDuplicateProperties = false };

    public static JsonObject Read() => Read(out _);

    /// <param name="unreadable">True when <see cref="Path"/> exists but could not even be read
    /// (locked, permissions) — see <see cref="SettingsFileStore"/> for why that blocks a write.</param>
    private static JsonObject Read(out bool unreadable)
    {
        var outcome = SettingsFileStore.Read<JsonObject>(
            Path,
            nameof(SettingsFile),
            // A JsonArray (or any other non-object JSON value) casts to null here rather than
            // throwing, which is exactly the "valid JSON, wrong shape" case the shared helper
            // treats the same as a parse failure — see SettingsFileStore's doc comment.
            // A repeated key is refused here: JsonNode would otherwise throw at the first lookup.
            json => JsonNode.Parse(json, documentOptions: ParseOptions) as JsonObject,
            out var parsed);

        unreadable = outcome == SettingsFileStore.ReadOutcome.Unreadable;

        return parsed ?? new JsonObject();
    }

    /// <summary>
    /// Reads, mutates, and writes back. Throws <see cref="IOException"/>, rather than
    /// overwriting the file, if the read here finds <see cref="Path"/> unreadable or another copy
    /// keeps the save lock — callers
    /// (Settings &gt; Integrations) must catch it and tell the user, not let it crash the app.
    /// Only this call's own read decides, so a read elsewhere can't let it write over the file,
    /// and every Update is itself a retry. The read and the write are done under the save lock,
    /// so another copy's save cannot land between them and be lost. <paramref name="mutate"/>
    /// runs under the lock, so it must not wait for anything, such as a credential store.
    /// </summary>
    public static void Update(Action<JsonObject> mutate)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        using var held = SettingsFileStore.TryLockForSave(SaveLockPath, nameof(SettingsFile));
        var obj = Read(out var unreadable);
        if (unreadable)
            throw SettingsFileStore.UnreadableSaveRefused(Path);

        mutate(obj);
        var json = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllText(Path, json);
    }
}
