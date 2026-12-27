using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;

namespace PlanViewer.App.Services;

/// <summary>
/// Persists recent plans and open session state to a JSON file in the app's local data directory.
/// </summary>
internal sealed class AppSettingsService
{
    private const int MaxRecentPlans = 10;

    // Not readonly only because RedirectStorageForTestHost exists; nothing in the
    // product assigns these outside the static constructor.
    private static string SettingsDir;
    private static string SettingsPath;
    private static string OldFormatSettingsPath;
    private static string ScratchDir;
    private static string PastedPlanDir;

    private static AppSettings? _cached;

    /// <summary>
    /// The settings file's last write time and length when this process last had its recent plans:
    /// at a load, at a reload, and after a save that found no other write. Null when unknown.
    /// </summary>
    private static (DateTime Written, long Length)? _seen;

    /// <summary>
    /// Set by <see cref="Load"/> when <see cref="SettingsPath"/> exists but could not even be
    /// read (locked, permissions) — as opposed to missing, or present but unparseable, both of
    /// which are fine to overwrite. <see cref="Save"/> consults this so a transient read failure
    /// can never cost the user their file.
    ///
    /// <para>It lifts at the first <see cref="Load"/> that reads the file, and a blocked
    /// <see cref="Save"/> tries one. The callers still hold the defaults that the failed Load gave
    /// them, so <see cref="TakeOver"/> first puts the file's values into every setting they did
    /// not change (#1048).</para>
    /// </summary>
    private static bool _saveBlocked;

    /// <summary>
    /// The one object that every <see cref="Load"/> returns while the file cannot be read. The
    /// Load that reads the file fills it in, so everyone who holds it has the user's settings.
    /// </summary>
    private static AppSettings? _unread;

    /// <summary>The saved tabs of a file that was read only after the start, see <see cref="TakeTabsReadLate"/>.</summary>
    private static (List<string> Tabs, Dictionary<string, string> Names)? _tabsReadLate;

    /// <summary>
    /// Set by <see cref="Load"/> when the settings file was there and could not be used: locked,
    /// or not parseable and moved aside. The open-tab list of that start is then empty because it
    /// is unknown, so nothing may be deleted for being absent from it (#813). It stays set for
    /// the rest of the process.
    /// </summary>
    private static bool _savedTabsUnknown;

    /// <summary>
    /// Where the app keeps its settings when nothing has moved them. DoNotVerify: without it
    /// .NET answers an empty string on Linux while <c>~/.local/share</c> does not exist yet, which
    /// would make this a folder under the working directory.
    /// </summary>
    internal static string DefaultSettingsDirectory => Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "PerformanceStudio");

    /// <summary>The settings folder in use now. Off Windows the single-instance slot is kept in it.</summary>
    internal static string SettingsDirectory => SettingsDir;

    static AppSettingsService()
    {
        SettingsDir = DefaultSettingsDirectory;
        SettingsPath = Path.Combine(SettingsDir, "appsettings.json");
        OldFormatSettingsPath = Path.Combine(SettingsDir, "perfstudio_format_settings.json");
        ScratchDir = Path.Combine(SettingsDir, "scratch");
        PastedPlanDir = Path.Combine(SettingsDir, "pasted");
    }

    /// <summary>
    /// The file settings are read from and written to right now — the real per-user path
    /// unless <see cref="RedirectStorageForTestHost"/> moved it. Exposed so the test suite
    /// can pin that the redirection actually happened (#451) instead of trusting it.
    /// </summary>
    internal static string SettingsFilePath => SettingsPath;

    /// <summary>
    /// Where scratch query buffers live (#496): one file per never-saved query tab, so an
    /// abnormal exit does not take typed-but-unsaved work with it. Beside the settings file
    /// rather than anywhere fancier because it is the same class of state — and, exactly like
    /// <see cref="SettingsFilePath"/>, it rides <see cref="RedirectStorageForTestHost"/>, so
    /// tests that exercise the real buffer writes land them in the run-scoped temp root
    /// instead of the developer's profile (#487's pattern, same reasoning as #451).
    /// </summary>
    internal static string ScratchDirectory => ScratchDir;

    /// <summary>Where pasted plans are kept across a restart (#925), see <see cref="PastedPlanStore"/>.</summary>
    internal static string PastedPlanDirectory => PastedPlanDir;

    /// <summary>
    /// Points every settings read and write at <paramref name="directory"/> instead of the
    /// real per-user profile. Exists for exactly one caller: the test harness (#451). Its
    /// MainWindow-driving tests run the real settings code — RestoreOpenPlans clears and
    /// saves the open-tab list, LoadPlanFile saves Recent Plans — and were doing all of it
    /// against the developer's actual appsettings.json: fixture paths evicted real recent
    /// entries and the saved session-restore list was destroyed, confirmed live. When this
    /// is never called, the paths keep their static-constructor defaults byte for byte, so
    /// the real app is untouched.
    /// </summary>
    internal static void RedirectStorageForTestHost(string directory)
    {
        SettingsDir = directory;
        SettingsPath = Path.Combine(directory, "appsettings.json");
        OldFormatSettingsPath = Path.Combine(directory, "perfstudio_format_settings.json");
        ScratchDir = Path.Combine(directory, "scratch");
        PastedPlanDir = Path.Combine(directory, "pasted");

        // Anything cached was loaded from the old location; drop it so the first Load
        // after the redirect reads the new one. A block belongs to the old path too — the
        // new one hasn't been read yet, let alone failed to read.
        _cached = null;
        _baseline = null;
        _seen = null;
        _saveBlocked = false;
        _savedTabsUnknown = false;
        _unread = null;
        _tabsReadLate = null;
    }

    /// <summary>
    /// The settings as this process had them at its last <see cref="Load"/> or successful
    /// <see cref="Save"/>, as JSON. Save writes only what differs from it.
    /// </summary>
    private static string? _baseline;

    /// <summary>The recent plans of <see cref="_baseline"/>, kept so that
    /// <see cref="ReloadRecentPlans"/> does not parse it to compare them.</summary>
    private static List<string> _baselinePlans = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Options used by <see cref="AppSettings.Clone"/> — includes nulls so the roundtrip is lossless.
    /// </summary>
    internal static readonly JsonSerializerOptions CloneOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>
    /// Loads settings from disk. Returns default settings if the file is missing, corrupt, or
    /// unreadable. Migrates legacy format settings from the old standalone file if present.
    /// </summary>
    /// <remarks>
    /// Returns the in-process cached instance — callers must not mutate it without immediately
    /// <see cref="Save"/>ing it back (mutate-then-Save is how the rest of this class persists
    /// state; see <see cref="AppSettings.Clone"/> instead when the edit must stay a draft, e.g.
    /// the Settings dialog's Cancel button). A file that could not be read (as opposed to missing
    /// or unparseable — see <see cref="SettingsFileStore"/>) is never cached: every call keeps
    /// retrying the disk, so a caller that loads after a transient lock clears still gets the
    /// user's settings. <see cref="Save"/> is refused until then; see <see cref="_saveBlocked"/>.
    /// </remarks>
    public static AppSettings Load()
    {
        if (_cached != null)
            return _cached;

        var settings = LoadFile();
        // Once the settings are in place, because what listens may load them.
        if (settings.UnreadDefaults == null)
            settings.TellReadLate();
        return settings;
    }

    private static AppSettings LoadFile()
    {
        try
        {
            // Before the read, so that a write during it is read again.
            var stamp = FileStamp();
            var outcome = SettingsFileStore.Read<AppSettings>(
                SettingsPath,
                nameof(AppSettingsService),
                json => JsonSerializer.Deserialize<AppSettings>(json, JsonOptions),
                out var parsed);

            if (outcome == SettingsFileStore.ReadOutcome.Unreadable)
            {
                return Unread();
            }

            if (outcome == SettingsFileStore.ReadOutcome.Malformed)
                _savedTabsUnknown = true;

            var settings = parsed ?? new AppSettings();

            // Clamp numeric values to valid ranges
            settings.QueryStoreSlicerDays = Math.Clamp(settings.QueryStoreSlicerDays, 1, 365);
            settings.QueryStoreTopLimit = Math.Clamp(settings.QueryStoreTopLimit, 1, 200);
            settings.MultiQsTopDbCount = Math.Clamp(settings.MultiQsTopDbCount, 2, 20);
            settings.QueryHistoryMaxPlans = Math.Clamp(settings.QueryHistoryMaxPlans, 1, 100);
            settings.FormatOptions?.ClampNumbers();

            // Migrate installs still on the old default palette to the validated
            // colorblind-safe ramp. Only touches settings that exactly match the
            // legacy defaults, so any user-customized colors are left untouched.
            if (settings.MultiQsTopDbColors.SequenceEqual(LegacyTopDbColors, StringComparer.OrdinalIgnoreCase))
                settings.MultiQsTopDbColors = new List<string>(DefaultTopDbColors);

            ReplaceRepeatedTopDbColors(settings.MultiQsTopDbColors);
            ReplaceRetiredTopDbColor(settings.MultiQsTopDbColors);

            /* After the clamps and the colour repairs, so that a value only counts as this
               process's change when its user changes it. Written by the next save otherwise,
               it would go over what another copy saved since (#934). So a clamped value stays
               as it is in the file until its user changes it, and the old palette is changed
               over in memory at each start until a palette edit writes it. Before the
               migrations, which move data to new places and have to be written. */
            _baseline = JsonSerializer.Serialize(settings, JsonOptions);
            _baselinePlans = [.. settings.RecentPlans];
            _seen = stamp;

            // Settings written before the open-tab list held queries use the old key.
            // Ahead of MigrateFormatSettings, which can Save mid-load and would otherwise
            // write the old key straight back out.
            MigrateOpenTabs(settings);

            if (_unread is { } held)
            {
                if (settings.OpenTabs.Count > 0)
                    _tabsReadLate = ([.. settings.OpenTabs], new(settings.OpenTabNames));

                TakeOver(held, settings);
                settings = held;
            }

            _unread = null;
            _saveBlocked = false;

            // Migrate legacy format settings file into unified settings
            MigrateFormatSettings(settings);

            _cached = settings;
            return settings;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AppSettings: failed to load settings: {ex.Message}");
            // The file is there and holds something, so it is no more to be saved over than a locked one.
            return Unread();
        }
    }

    /// <summary>What <see cref="Load"/> returns while the file cannot be used, with the saves blocked.</summary>
    private static AppSettings Unread()
    {
        _saveBlocked = true;
        _savedTabsUnknown = true;
        if (_unread == null)
        {
            _unread = new AppSettings();
            _unread.UnreadDefaults = JsonSerializer.SerializeToNode(_unread, CloneOptions)!.AsObject();
        }

        return _unread;
    }

    /// <summary>
    /// Fills <paramref name="mine"/>, which began as defaults because the file could not be read,
    /// from what the file holds. A setting that is no longer its default was changed in this
    /// session and stays, and so does one that was reset (<see cref="AppSettings.CountAsChanged"/>).
    /// The format options and the colours count one by one. The other lists get the entries of
    /// both, so that no save drops the file's. Does nothing for settings that came from the file.
    /// </summary>
    internal static void TakeOver(AppSettings mine, AppSettings saved)
    {
        if (mine.UnreadDefaults is not { } before)
            return;

        saved = saved.Clone(); // no list may be shared between the two
        var now = JsonSerializer.SerializeToNode(mine, CloneOptions)!.AsObject();

        var plans = mine.RecentPlans.Concat(saved.RecentPlans).Distinct(FilePaths.Comparer).ToList();
        mine.RecentPlans = plans.Take(MaxRecentPlans).ToList();
        mine.RecentPlanChanges.Trimmed.UnionWith(plans.Skip(MaxRecentPlans));
        mine.OpenTabs = mine.OpenTabs.Union(saved.OpenTabs).ToList();
        foreach (var (entry, name) in saved.OpenTabNames)
            mine.OpenTabNames.TryAdd(entry, name);

        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name is not { } name
                || name is "recent_plans" or "open_tabs" or "open_tab_names"
                || !before.TryGetPropertyValue(name, out var was))
            {
                continue;
            }

            if (JsonNode.DeepEquals(now[name], was))
                property.SetValue(mine, property.GetValue(saved));
            else if (name == "format_options" && mine.FormatOptions != null && saved.FormatOptions != null)
                KeepChangedOptions(mine.FormatOptions, saved.FormatOptions);
            else if (name == "multi_qs_top_db_colors")
                mine.MultiQsTopDbColors = WithChangedColors(saved.MultiQsTopDbColors, mine.MultiQsTopDbColors);
        }

        mine.UnreadDefaults = null;
    }

    /// <summary>Takes <paramref name="saved"/>'s value for each option that has its default in <paramref name="mine"/>.</summary>
    private static void KeepChangedOptions(SqlFormatSettings mine, SqlFormatSettings saved)
    {
        var defaults = new SqlFormatSettings();
        foreach (var option in typeof(SqlFormatSettings).GetProperties().Where(p => p is { CanRead: true, CanWrite: true }))
        {
            if (Equals(option.GetValue(mine), option.GetValue(defaults)))
                option.SetValue(mine, option.GetValue(saved));
        }
    }

    /// <summary>
    /// <paramref name="saved"/> with each colour of <paramref name="mine"/> that is not the default
    /// of its place. A shorter saved list grows only as far as the last of those.
    /// </summary>
    private static List<string> WithChangedColors(List<string> saved, List<string> mine)
    {
        for (var i = 0; i < mine.Count; i++)
        {
            if (string.Equals(mine[i], DefaultTopDbColors.ElementAtOrDefault(i), StringComparison.OrdinalIgnoreCase))
                continue;

            while (saved.Count <= i)
                saved.Add(DefaultTopDbColors[saved.Count % DefaultTopDbColors.Count]);
            saved[i] = mine[i];
        }

        return saved;
    }

    /// <summary>
    /// The saved tabs of a file that could not be read at the start and was read since, null when
    /// there are none. Given once: the caller has to keep them on the list it writes.
    /// </summary>
    internal static (List<string> Tabs, Dictionary<string, string> Names)? TakeTabsReadLate()
    {
        var tabs = _tabsReadLate;
        _tabsReadLate = null;
        return tabs;
    }

    /// <summary>
    /// Clears the in-process settings cache so the next <see cref="Load"/> re-reads from disk.
    /// </summary>
    public static void Invalidate() => _cached = null;

    /// <summary>
    /// True from a <see cref="Load"/> that found the settings file unreadable until one that reads
    /// it, which blocks every save (see <see cref="_saveBlocked"/>). The main window checks it
    /// to read the file again before it uses or writes the open-tab list.
    /// </summary>
    internal static bool SaveBlocked => _saveBlocked;

    /// <summary>
    /// True once a <see cref="Load"/> could not use the settings file, so the saved open-tab list
    /// is not known. The startup sweep of scratch buffers must not run then.
    /// </summary>
    internal static bool SavedTabsUnknown => _savedTabsUnknown;

    /// <summary>What the Settings window shows when <see cref="_saveBlocked"/> is set.</summary>
    internal static string SaveBlockedMessage =>
        $"Settings were not saved. {SettingsPath} could not be read, and saving now could replace it with default settings. Another program may be using the file. Try again in a moment.";

    /// <summary>
    /// Saves settings to disk. Silently ignores write failures — including a save attempted
    /// while <see cref="Load"/> found the file unreadable, which would otherwise overwrite
    /// content this process has never actually seen. The Settings window uses
    /// <see cref="TrySave"/>, which reports them.
    ///
    /// <para>Only the top-level settings this process changed since its last <see cref="Load"/>
    /// or save are written, over what is on disk now. Two instances share the file, and the whole
    /// object would put back every value the other one has saved in the meantime. What this build
    /// does not know about, a newer version's settings, stays too. A list, such as the colours,
    /// and a nested object, such as format_options, each count as one setting: when both
    /// instances edit one, the last writer's stays, also when they edited different format
    /// options. Of what the other one saved, a running instance reads only the recent plans again
    /// (<see cref="ReloadRecentPlans"/>).</para>
    ///
    /// <para>The recent plans are merged entry by entry: see <see cref="MergeRecentPlans"/>.</para>
    ///
    /// <para>The open-tab list, and the tab names with it, follow their own rule: the owner
    /// always writes its own, and a secondary instance
    /// (<see cref="SingleInstance.IsSecondaryInstance"/>) never writes them.</para>
    ///
    /// <para>The read, the merge and the write are done while this process holds the settings
    /// lock (<see cref="SettingsFileStore.TryLockForSave"/>), so a save by another copy cannot land between them.
    /// With no file, or one that will not parse (it is moved aside), the whole object is written.
    /// A file that stays unreadable for a few tries is left alone: what it holds is unknown, and
    /// this process's changes go out with its next save.</para>
    /// </summary>
    public static void Save(AppSettings settings) => TrySave(settings, out _);

    /// <summary><see cref="Save"/> for the last save of the process, which waits longer for
    /// another copy's: no later save would write its changes.</summary>
    internal static void SaveAtExit(AppSettings settings) =>
        TrySave(settings, out _, TimeSpan.FromSeconds(10));

    /// <summary>Whether a setting other than the open tabs was changed and is not in the file yet.</summary>
    internal static bool HasUnsavedChanges(AppSettings settings)
    {
        if (settings.UnreadDefaults != null)
            Load(); // the file may be free by now
        if (_saveBlocked)
            return false;
        if (_baseline == null || settings.RecentPlanChanges.Opened.Count > 0)
            return true;

        return !JsonNode.DeepEquals(WithoutTabs(JsonSerializer.Serialize(settings, JsonOptions)), WithoutTabs(_baseline));

        static JsonObject WithoutTabs(string json)
        {
            var values = JsonNode.Parse(json)!.AsObject();
            values.Remove("open_tabs");
            values.Remove("open_tab_names");
            values.Remove("open_plans"); // the old key for the tabs, in the baseline of an older file
            return values;
        }
    }

    /// <summary>
    /// <see cref="Save"/> for a caller that tells the user. False when nothing was written, with
    /// the text to show in <paramref name="error"/>.
    /// </summary>
    /// <param name="lockWait">How long to wait for another copy's save, when not the usual time.</param>
    internal static bool TrySave(AppSettings settings, out string error, TimeSpan? lockWait = null)
    {
        if (settings.UnreadDefaults != null)
        {
            // Fills in the object of the failed Load. A clone of it (the Settings window) is filled here.
            var live = Load();
            if (!_saveBlocked)
                TakeOver(settings, live);
        }

        error = SaveBlockedMessage;
        if (_saveBlocked)
            return false;

        error = $"Settings were not saved. {SettingsPath} could not be read.";
        try
        {
            if (WriteChanges(settings, _baseline, out var seen, lockWait) is { } written)
            {
                _seen = seen;
                // This process's own values, not the merged file: a value the other instance
                // changed would otherwise look like a change of this one at the next save, and
                // be put back.
                _baseline = written;
                _baselinePlans = [.. settings.RecentPlans ?? []];
                _cached = settings;
                return true;
            }
        }
        catch (Exception ex)
        {
            // Best-effort persistence — don't crash the app
            error = SettingsFileStore.NotSaved("Settings", SettingsPath, ex);
        }

        return false;
    }

    /// <summary>
    /// The write of <see cref="Save"/>: what <paramref name="settings"/> has changed since
    /// <paramref name="baseline"/> goes onto the file. Returns the baseline for the next save,
    /// or null when nothing was written. The baseline is a parameter so that a test can be two
    /// copies of the app at once.
    /// </summary>
    internal static string? WriteChanges(AppSettings settings, string? baseline) =>
        WriteChanges(settings, baseline, out _);

    /// <summary>
    /// <paramref name="seen"/> is what <see cref="_seen"/> becomes when the writer is this process:
    /// the written file's stamp, or null when another copy had written since, because what it wrote
    /// is now in the file and not in <paramref name="settings"/>. Null too without the settings
    /// lock, where another copy can write between the stamp and the read.
    /// </summary>
    private static string? WriteChanges(
        AppSettings settings, string? baseline, out (DateTime, long)? seen, TimeSpan? lockWait = null)
    {
        seen = null;
        var current = JsonSerializer.Serialize(settings, JsonOptions);
        Directory.CreateDirectory(SettingsDir);

        var sameFile = new RememberedComparer(SameFile);
        CompareRecentPlans(current, baseline, settings.RecentPlanChanges, sameFile);

        using var held = SettingsFileStore.TryLockForSave(SaveLockPath, nameof(AppSettingsService), lockWait);
        var untouched = FileStamp() == _seen;
        if (!TryReadForSave(out var onDisk))
            return null;

        AtomicFile.WriteAllText(
            SettingsPath, ContentToWrite(onDisk, current, baseline, settings.RecentPlanChanges, sameFile));
        settings.RecentPlanChanges.Clear();
        if (untouched && held != null)
            seen = FileStamp();
        return current;
    }

    /// <summary>
    /// Replaces the recent plans with the list on disk, which another instance may have changed.
    /// A change of this process that no save has written yet is saved first; while it cannot be,
    /// the list stays as it is. So does a list that cannot be read. A file with the last write time
    /// and length it had when this process last had its list is not read: this runs on each
    /// opening of the File menu and each filling of a query tab's empty state. True when the list
    /// changed.
    /// </summary>
    public static bool ReloadRecentPlans(AppSettings settings)
    {
        if (_baseline == null)
            return false;

        bool Pending() => settings.RecentPlanChanges.Opened.Count > 0
            || !settings.RecentPlans.SequenceEqual(_baselinePlans);

        if (Pending())
        {
            Save(settings);
            if (Pending())
                return false;
        }

        var stamp = FileStamp();
        if (stamp != null && stamp == _seen)
            return false;

        try
        {
            if (ParseSettingsObject(File.ReadAllText(SettingsPath))?["recent_plans"] is not JsonArray onDisk)
                return false;

            var read = onDisk.Select(n => (string?)n).OfType<string>().ToList();
            _seen = stamp;
            if (read.SequenceEqual(settings.RecentPlans))
                return false;

            settings.RecentPlans.Clear();
            settings.RecentPlans.AddRange(read);

            // Seen now, so the next save does not take these for changes of its own.
            var baseline = JsonNode.Parse(_baseline)!.AsObject();
            baseline["recent_plans"] = JsonSerializer.SerializeToNode(read);
            _baseline = baseline.ToJsonString(JsonOptions);
            _baselinePlans = read;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"AppSettings: failed to read the recent plans again: {ex.Message}");
            return false;
        }
    }

    /// <summary>The settings file's last write time and length, a link's from its target. Null
    /// when there is no file to ask.</summary>
    private static (DateTime, long)? FileStamp()
    {
        try
        {
            var file = new FileInfo(SettingsPath);
            if (file.LinkTarget != null)
                file = file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
            return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The file whose open handle is the settings lock. It holds nothing and stays.</summary>
    internal static string SaveLockPath => Path.Combine(SettingsDir, "appsettings.lock");

    /// <summary>
    /// Reads the settings file for <see cref="Save"/>, null when there is none to keep. Another
    /// program can hold the file for a moment (the other instance, antivirus), so a failed read
    /// is tried again. False when it stays unreadable.
    /// </summary>
    private static bool TryReadForSave(out JsonObject? onDisk)
    {
        const int tries = 3;
        for (var attempt = 1; ; attempt++)
        {
            var outcome = SettingsFileStore.Read(
                SettingsPath, nameof(AppSettingsService), ParseSettingsObject, out onDisk);
            if (outcome != SettingsFileStore.ReadOutcome.Unreadable)
                return true;
            if (attempt == tries)
                return false;
            Thread.Sleep(30);
        }
    }

    /// <summary>
    /// What <see cref="Save"/> writes: <paramref name="onDisk"/> with this process's changes on
    /// it, or the whole of <paramref name="current"/> when there is nothing on disk to keep.
    /// </summary>
    private static string ContentToWrite(
        JsonObject? onDisk, string current, string? baseline, RecentPlanChanges recent,
        IEqualityComparer<string> sameFile)
    {
        var mine = JsonNode.Parse(current)!.AsObject();

        if (onDisk == null)
        {
            if (!SingleInstance.IsSecondaryInstance)
                return current;

            // No list on disk to keep, and an empty one is truer than this process's stale one.
            mine["open_tabs"] = new JsonArray();
            mine["open_tab_names"] = new JsonObject();
            return mine.ToJsonString(JsonOptions);
        }

        MoveLegacyOpenTabs(onDisk);

        var before = baseline == null ? new JsonObject() : JsonNode.Parse(baseline)!.AsObject();
        foreach (var name in mine.Select(p => p.Key).Union(before.Select(p => p.Key)).ToList())
        {
            if (name is not ("open_tabs" or "open_tab_names" or "recent_plans")
                && !JsonNode.DeepEquals(mine[name], before[name]))
            {
                Put(onDisk, name, mine[name]);
            }
        }

        MergeRecentPlans(onDisk, mine["recent_plans"], before["recent_plans"], recent, sameFile);

        if (!SingleInstance.IsSecondaryInstance)
        {
            Put(onDisk, "open_tabs", mine["open_tabs"]);
            Put(onDisk, "open_tab_names", mine["open_tab_names"]);
        }

        return onDisk.ToJsonString(JsonOptions);

        // A null is not serialized, so a setting with no value here leaves the file.
        static void Put(JsonObject target, string name, JsonNode? value)
        {
            if (value == null)
                target.Remove(name);
            else
                target[name] = value.DeepClone();
        }
    }

    /// <summary>Whether two recent plans are one file. Only tests set it.</summary>
    internal static IEqualityComparer<string> SameFile { get; set; } = FilePaths.Comparer;

    /// <summary>
    /// Does the merge of <see cref="MergeRecentPlans"/> once before the save lock is taken, so that
    /// <paramref name="sameFile"/> has its answers by then. Off Windows a comparison can list
    /// folders, and a slow one would keep the lock from another copy. On Windows it only
    /// compares text, and a read without the lock could stop another copy's write.
    /// </summary>
    private static void CompareRecentPlans(
        string current, string? baseline, RecentPlanChanges changes, RememberedComparer sameFile)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            if (ParseSettingsObject(File.ReadAllText(SettingsPath)) is { } onDisk)
            {
                MergeRecentPlans(onDisk, JsonNode.Parse(current)!["recent_plans"],
                    baseline == null ? null : JsonNode.Parse(baseline)!["recent_plans"], changes, sameFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The save reads the file again and says what is wrong with it.
        }
    }

    /// <summary>Asks <paramref name="inner"/> once for each pair.</summary>
    private sealed class RememberedComparer(IEqualityComparer<string> inner) : IEqualityComparer<string>
    {
        private readonly Dictionary<(string?, string?), bool> _answers = new();

        public bool Equals(string? x, string? y)
        {
            if (string.Equals(x, y, StringComparison.Ordinal))
                return true;
            if (!_answers.TryGetValue((x, y), out var same))
                _answers[(x, y)] = _answers[(y, x)] = same = inner.Equals(x, y);
            return same;
        }

        public int GetHashCode(string path) => inner.GetHashCode(path);
    }

    /// <summary>
    /// Writes this process's changes to the recent plans onto the list on disk, which the other
    /// instance may have changed since (#957). What this one added or opened since its last load or
    /// save goes first, in its own order; what it removed or cleared leaves; the rest of the list
    /// on disk follows in its order. With no change of its own the list on disk is not touched.
    /// </summary>
    private static void MergeRecentPlans(
        JsonObject onDisk, JsonNode? mine, JsonNode? before, RecentPlanChanges changes,
        IEqualityComparer<string> sameFile)
    {
        var kept = Paths(mine);
        var was = Paths(before);

        var first = kept.Where(p => changes.Opened.Contains(p, sameFile) || !was.Contains(p, sameFile)).ToList();
        // An entry that fell off the end of the full list was not removed by the user.
        var removed = was.Where(p => !kept.Contains(p, sameFile) && !changes.Trimmed.Contains(p, sameFile)).ToList();
        if (first.Count == 0 && removed.Count == 0)
            return;

        var merged = first
            .Concat(Paths(onDisk["recent_plans"]).Where(p => !removed.Contains(p, sameFile)))
            .Distinct(sameFile)
            .Take(MaxRecentPlans);
        onDisk["recent_plans"] = new JsonArray(merged.Select(p => (JsonNode?)p).ToArray());

        static List<string> Paths(JsonNode? list) =>
            list is JsonArray array ? array.Select(n => (string?)n).OfType<string>().ToList() : new();
    }

    /// <summary>
    /// The settings file as raw properties, so that a save can keep the ones it does not change.
    /// Throws for content <see cref="Load"/> could not use either, which moves the file aside.
    /// </summary>
    private static JsonObject? ParseSettingsObject(string json)
    {
        if (JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) == null)
            return null;

        // One property at a time: a repeated key then takes the last value, as it does in Load.
        var properties = new JsonObject();
        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
            properties[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        return properties;
    }

    /// <summary>
    /// <see cref="MigrateOpenTabs"/> for the file's own properties: the old key leaves the file
    /// and its list is not lost, also when a secondary, which writes no list, is the one saving.
    /// </summary>
    private static void MoveLegacyOpenTabs(JsonObject onDisk)
    {
        if (onDisk["open_plans"] is JsonArray { Count: > 0 } legacy && onDisk["open_tabs"] is not JsonArray { Count: > 0 })
            onDisk["open_tabs"] = legacy.DeepClone();

        onDisk.Remove("open_plans");
    }

    /// <summary>
    /// Moves an "open_plans" list written by an older version onto <see cref="AppSettings.OpenTabs"/>,
    /// so upgrading does not cost the user the tabs they had open. Only fills an empty OpenTabs:
    /// if both keys are somehow present, the current one wins.
    /// </summary>
    /// <remarks>
    /// Nothing is written here. The old key disappears from disk on the next ordinary save, which
    /// happens on the first restore, so a downgrade before that point still finds its list.
    /// </remarks>
    internal static void MigrateOpenTabs(AppSettings settings)
    {
        if (settings.LegacyOpenPlans is { Count: > 0 } legacy && settings.OpenTabs.Count == 0)
            settings.OpenTabs = legacy;

        settings.LegacyOpenPlans = null;
    }

    /// <summary>
    /// If the old perfstudio_format_settings.json exists, migrate it into AppSettings
    /// (when FormatOptions is not yet set) and delete the old file.
    /// Note: this intentionally calls <see cref="TrySave"/> inside <see cref="Load"/> as a
    /// one-time migration step. If it fails, the old file remains and migration retries
    /// on the next Load — acceptable because the window is small and self-healing.
    /// </summary>
    private static void MigrateFormatSettings(AppSettings settings)
    {
        try
        {
            if (!File.Exists(OldFormatSettingsPath))
                return;

            if (settings.FormatOptions == null)
            {
                var json = File.ReadAllText(OldFormatSettingsPath);
                var legacy = JsonSerializer.Deserialize<SqlFormatSettings>(json, JsonOptions);
                if (legacy != null)
                {
                    // Before the save, so that a later clamp is not taken for the user's change.
                    legacy.ClampNumbers();
                    settings.FormatOptions = legacy;
                    if (!TrySave(settings, out _))
                        return;
                }
            }

            // Delete the old file whether we migrated or FormatOptions was already set
            File.Delete(OldFormatSettingsPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AppSettingsService: failed to migrate format settings: {ex.Message}");
        }
    }

    /// <summary>
    /// Adds a file path to the recent plans list (most recent first).
    /// Deduplicates by file, see <see cref="FilePaths"/>.
    /// </summary>
    public static void AddRecentPlan(AppSettings settings, string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);

        // Remove any existing entry for this path
        settings.RecentPlans.RemoveAll(p => FilePaths.Comparer.Equals(p, fullPath));

        // Insert at the front
        settings.RecentPlans.Insert(0, fullPath);

        // Also when it was at the front already, where the list shows no change.
        settings.RecentPlanChanges.Opened.Add(fullPath);
        settings.RecentPlanChanges.Trimmed.Remove(fullPath);

        // Trim to max size
        if (settings.RecentPlans.Count > MaxRecentPlans)
        {
            var extra = settings.RecentPlans.Count - MaxRecentPlans;
            settings.RecentPlanChanges.Trimmed.UnionWith(settings.RecentPlans.GetRange(MaxRecentPlans, extra));
            settings.RecentPlans.RemoveRange(MaxRecentPlans, extra);
        }
    }

    /// <summary>
    /// Removes a specific path from the recent plans list.
    /// </summary>
    public static void RemoveRecentPlan(AppSettings settings, string filePath)
    {
        settings.RecentPlans.RemoveAll(p => FilePaths.Comparer.Equals(p, filePath));
    }

    /// <summary>How many of <see cref="DefaultTopDbColors"/> are the original ramp.</summary>
    private const int BaseTopDbColorCount = 8;

    /// <summary>
    /// Default color palette for the Query Store Overview's top databases, one for each database that
    /// "Number of top databases" can name. The first eight are the validated colorblind-safe
    /// categorical ramp (dark surface), in fixed CVD order. The other twelve are picked to differ
    /// from those, from each other and from the grey of "Others" (#911); they are not all safe for
    /// every kind of color vision.
    /// </summary>
    internal static readonly List<string> DefaultTopDbColors = new()
    {
        "#3987E5", "#199E70", "#C98500", "#008300",
        "#9085E9", "#E66767", "#D55181", "#D95926",
        "#CCE442", "#7EEAFC", "#FCBAE4", "#00FC9C",
        "#FCD29C", "#0096A8", "#9C9C60", "#F06CEA",
        "#5ABA30", "#96C0FC", "#B800FC", "#00D2BA",
    };

    /// <summary>
    /// A slot after the eighth that holds the base color at its place in the cycle of eight is a
    /// repeat, so two databases would share a color. It gets a default that is not in the list:
    /// the one at its own index when free, else the first free one. Every other color stays.
    /// </summary>
    private static void ReplaceRepeatedTopDbColors(List<string> colors)
    {
        bool IsFree(string color) => !colors.Contains(color, StringComparer.OrdinalIgnoreCase);

        for (var i = BaseTopDbColorCount; i < Math.Min(colors.Count, DefaultTopDbColors.Count); i++)
        {
            if (!string.Equals(colors[i], DefaultTopDbColors[i % BaseTopDbColorCount], StringComparison.OrdinalIgnoreCase))
                continue;

            colors[i] = IsFree(DefaultTopDbColors[i])
                ? DefaultTopDbColors[i]
                : DefaultTopDbColors.FirstOrDefault(IsFree) ?? colors[i];
        }
    }

    /// <summary>
    /// The nineteenth default was a salmon that looked like the peach of the thirteenth (#920). A
    /// saved list holds every default, so one that still has it there gets the colour that took its
    /// place. The same colour in another slot was chosen, and stays.
    /// </summary>
    private static void ReplaceRetiredTopDbColor(List<string> colors)
    {
        const int slot = 18;
        if (colors.Count > slot && string.Equals(colors[slot], "#FCAE9C", StringComparison.OrdinalIgnoreCase)
            && !colors.Contains(DefaultTopDbColors[slot], StringComparer.OrdinalIgnoreCase))
            colors[slot] = DefaultTopDbColors[slot];
    }

    /// <summary>
    /// The pre-dataviz default palette. Retained only so <see cref="Load"/> can
    /// detect an installation still on the old defaults and migrate it to
    /// <see cref="DefaultTopDbColors"/> without clobbering a user's custom colors.
    /// </summary>
    private static readonly List<string> LegacyTopDbColors = new()
    {
        "#2EAEF1", "#F2994A", "#27AE60", "#9B51E0", "#EB5757",
        "#F2C94C", "#56CCF2", "#BB6BD9", "#E91E63", "#00BCD4",
    };
}

/// <summary>
/// What adding recent plans did that the list itself does not show, kept for the next save's
/// merge: see <see cref="AppSettingsService.Save"/>. Two plain sets with no lock: the app uses
/// them from the UI thread only.
/// </summary>
internal sealed class RecentPlanChanges
{
    /// <summary>Added or opened again, so they go to the top of the list on disk.</summary>
    public HashSet<string> Opened { get; } = new(FilePaths.Comparer);

    /// <summary>Fell off the end of the full list, which is not a removal by the user.</summary>
    public HashSet<string> Trimmed { get; } = new(FilePaths.Comparer);

    public void Clear()
    {
        Opened.Clear();
        Trimmed.Clear();
    }
}

/// <summary>
/// Serializable settings model for the application.
/// </summary>
internal sealed class AppSettings
{
    // ── App State ────────────────────────────────────────────────────

    [JsonPropertyName("recent_plans")]
    public List<string> RecentPlans
    {
        get => _recentPlans;
        set => _recentPlans = value ?? new();
    }

    // The file can hold a null for any of the lists.
    private List<string> _recentPlans = new();

    /// <summary>What <see cref="AppSettingsService.AddRecentPlan"/> did since the last save.</summary>
    [JsonIgnore]
    internal RecentPlanChanges RecentPlanChanges { get; set; } = new();

    /// <summary>
    /// The defaults this object began as, as JSON, while it stands in for a settings file that
    /// could not be read. Null for settings that came from the file.
    /// </summary>
    [JsonIgnore]
    internal JsonObject? UnreadDefaults { get; set; }

    /// <summary>
    /// Raised once, when a stand-in for a file that could not be read has the file's settings. A
    /// clone has listeners of its own and is not filled in with the original.
    /// </summary>
    internal event Action? ReadLate;

    internal void TellReadLate()
    {
        var tell = ReadLate;
        ReadLate = null;
        tell?.Invoke();
    }

    /// <summary>
    /// Makes these settings the user's own while the file cannot be read, also where they are the
    /// default. For a reset, which otherwise looks like no change.
    /// </summary>
    /// <param name="properties">The names of the properties.</param>
    internal void CountAsChanged(params string[] properties)
    {
        foreach (var property in properties)
        {
            UnreadDefaults?.Remove(
                typeof(AppSettings).GetProperty(property)!.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name);
        }
    }

    /// <summary>
    /// Paths of the tabs that were open when the app last closed, reopened on the next start.
    /// Holds queries as well as plans, which is why it is no longer named for plans.
    /// </summary>
    [JsonPropertyName("open_tabs")]
    public List<string> OpenTabs
    {
        get => _openTabs;
        set => _openTabs = value ?? new();
    }

    private List<string> _openTabs = new();

    /// <summary>
    /// The names the user gave tabs, keyed by their <see cref="OpenTabs"/> entry. A field of its
    /// own so that the list stays a list of strings, which an older version reads (#924).
    /// </summary>
    [JsonPropertyName("open_tab_names")]
    public Dictionary<string, string> OpenTabNames
    {
        get => _openTabNames;
        set => _openTabNames = value ?? new();
    }

    private Dictionary<string, string> _openTabNames = new();

    /// <summary>
    /// What <see cref="OpenTabs"/> was called before it held queries too. Read on load so an
    /// upgrade does not throw away the tabs the previous version wrote down, then nulled —
    /// nulls are not serialized, so the old key drops out of the file on the next save.
    /// </summary>
    [JsonPropertyName("open_plans")]
    public List<string>? LegacyOpenPlans { get; set; }

    /// <summary>
    /// Divergence limit for accuracy ratio coloring on plan links. Default 10.
    /// Links with accuracy ratio between 1/limit and limit keep the default edge color.
    /// </summary>
    [JsonPropertyName("accuracy_ratio_divergence_limit")]
    public double AccuracyRatioDivergenceLimit { get; set; } = 10;

    // ── Query Store Settings ─────────────────────────────────────────

    /// <summary>
    /// Number of days of Query Store data to load in the time-range slicer. Default 30.
    /// </summary>
    [JsonPropertyName("query_store_slicer_days")]
    public int QueryStoreSlicerDays { get; set; } = 30;

    /// <summary>
    /// Default metric for the top queries grid. Default "cpu" (= Total CPU).
    /// Values: cpu, avg-cpu, duration, avg-duration, reads, avg-reads,
    /// writes, avg-writes, physical-reads, avg-physical-reads, memory, avg-memory, executions.
    /// </summary>
    [JsonPropertyName("query_store_default_metric")]
    public string QueryStoreDefaultMetric { get; set; } = "cpu";

    /// <summary>
    /// Default number of top elements/groups shown in the grid. Default 25.
    /// </summary>
    [JsonPropertyName("query_store_top_limit")]
    public int QueryStoreTopLimit { get; set; } = 25;

    /// <summary>
    /// Default time range quick-filter selection (hours as string).
    /// Options: "3" (3h), "24" (24h), "48" (48h), "168" (7d), "720" (30d).
    /// </summary>
    [JsonPropertyName("query_store_default_time_range")]
    public string QueryStoreDefaultTimeRange { get; set; } = "24";

    /// <summary>
    /// Default time display mode: "Local", "Utc", or "Server".
    /// </summary>
    [JsonPropertyName("query_store_default_time_display")]
    public string QueryStoreDefaultTimeDisplay { get; set; } = "Local";

    /// <summary>
    /// Default group-by mode: "None", "QueryHash", or "Module".
    /// </summary>
    [JsonPropertyName("query_store_default_group_by")]
    public string QueryStoreDefaultGroupBy { get; set; } = "QueryHash";

    /// <summary>
    /// Whether the Query Store server-filter panel is expanded. Default false (collapsed).
    /// </summary>
    [JsonPropertyName("query_store_filter_panel_expanded")]
    public bool QueryStoreFilterPanelExpanded { get; set; }

    // ── Query Store Overview Settings ────────────────────────────────

    /// <summary>
    /// Number of top databases shown in the overview. Default 5, min 2, max 20.
    /// </summary>
    [JsonPropertyName("multi_qs_top_db_count")]
    public int MultiQsTopDbCount { get; set; } = 5;

    /// <summary>
    /// Hex color codes for top databases in the overview chart.
    /// </summary>
    [JsonPropertyName("multi_qs_top_db_colors")]
    public List<string> MultiQsTopDbColors
    {
        get => _multiQsTopDbColors;
        set => _multiQsTopDbColors = value ?? new(AppSettingsService.DefaultTopDbColors);
    }

    private List<string> _multiQsTopDbColors = new(AppSettingsService.DefaultTopDbColors);

    // ── Query History Settings ───────────────────────────────────────

    /// <summary>
    /// How many of a query's plans the history chart and legend give a colour of their own; every
    /// other plan is still drawn, in grey. Every plan is fetched whatever this says. The chart uses
    /// at most as many as it has palette colours (8), so a stored larger value is harmless.
    /// Default 8, min 1.
    /// </summary>
    [JsonPropertyName("query_history_max_plans")]
    public int QueryHistoryMaxPlans { get; set; } = 8;

    // ── Script Options (Format) ──────────────────────────────────────

    /// <summary>
    /// SQL format options. Null means use <see cref="SqlFormatSettings"/> defaults.
    /// </summary>
    [JsonPropertyName("format_options")]
    public SqlFormatSettings? FormatOptions { get; set; }

    /// <summary>
    /// Creates a deep copy via JSON roundtrip so mutations don't leak to callers.
    /// </summary>
    internal AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, AppSettingsService.CloneOptions);
        var clone = JsonSerializer.Deserialize<AppSettings>(json, AppSettingsService.CloneOptions) ?? new AppSettings();
        clone.UnreadDefaults = UnreadDefaults?.DeepClone().AsObject();
        return clone;
    }
}
