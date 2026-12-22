using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Mcp;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App;

public partial class MainWindow : Window
{
    /// <summary>
    /// The recent plan paths, most recent first — what the File menu lists, and what a query
    /// session's empty state offers as a way back into the last few plans.
    /// </summary>
    internal IReadOnlyList<string> RecentPlans => _appSettings.RecentPlans;

    /// <summary>
    /// Takes what another running copy has added, removed or cleared since, and rebuilds the
    /// menu (#970).
    /// </summary>
    internal void ReadRecentPlansAgain()
    {
        AppSettingsService.ReloadRecentPlans(_appSettings);
        RebuildRecentPlansMenu();
    }

    /// <summary>
    /// Adds a file path to the recent plans list, saves settings, and rebuilds the menu.
    /// </summary>
    private void TrackRecentPlan(string filePath)
    {
        AppSettingsService.AddRecentPlan(_appSettings, filePath);
        AppSettingsService.Save(_appSettings);
        RebuildRecentPlansMenu();
    }

    /// <summary>
    /// Rebuilds the Recent Plans submenu from the current settings.
    /// Shows a disabled "(empty)" item when the list is empty, plus a Clear Recent separator.
    /// </summary>
    private void RebuildRecentPlansMenu()
    {
        RecentPlansMenu.Items.Clear();

        if (_appSettings.RecentPlans.Count == 0)
        {
            var emptyItem = new MenuItem
            {
                Header = "(empty)",
                IsEnabled = false
            };
            RecentPlansMenu.Items.Add(emptyItem);
            return;
        }

        var texts = RecentPlanTexts(_appSettings.RecentPlans, FitsRecentPlanMenu());

        for (var i = 0; i < texts.Count; i++)
        {
            var path = _appSettings.RecentPlans[i];
            var item = new MenuItem
            {
                // A TextBlock, because a string header takes an underscore as an access key.
                Header = new TextBlock { Text = texts[i] },
                Tag = path
            };
            ToolTip.SetTip(item, path);

            item.Click += RecentPlanItem_Click;
            RecentPlansMenu.Items.Add(item);
        }

        RecentPlansMenu.Items.Add(new Separator());

        var clearItem = new MenuItem { Header = "Clear Recent Plans" };
        clearItem.Click += ClearRecentPlans_Click;
        RecentPlansMenu.Items.Add(clearItem);
    }

    /// <summary>What a menu item takes of the popup's width besides its header text.</summary>
    private const double RecentPlanItemChrome = 48;

    /// <summary>
    /// Whether a header text fits in the menu. The popup is no wider than the theme's
    /// FlyoutThemeMaxWidth, and a longer header is cut off there with nothing to say so.
    ///
    /// <para>The text to measure with is in no tree and inherits no font, so it takes the font
    /// the theme gives the menu.</para>
    /// </summary>
    private Func<string, bool> FitsRecentPlanMenu()
    {
        var maxWidth = this.TryFindResource("FlyoutThemeMaxWidth", out var width) && width is double w ? w : 456;
        var fontSize = this.TryFindResource("ControlContentThemeFontSize", out var size) && size is double s ? s : 14;
        var fontFamily = this.TryFindResource("ContentControlThemeFontFamily", out var font) && font is FontFamily f
            ? f
            : FontFamily.Default;
        var probe = new TextBlock { FontFamily = fontFamily, FontSize = fontSize };

        return text =>
        {
            probe.Text = text;
            probe.Measure(Size.Infinity);
            return probe.DesiredSize.Width <= maxWidth - RecentPlanItemChrome;
        };
    }

    /// <summary>
    /// The text of each entry, "file name  —  folder", so that same-named files can be told
    /// apart. A folder that does not fit is shortened in its middle (#924): the drive or share,
    /// "…", and as many of the last folders as fit. Entries that would then read the same also
    /// show the folder where they differ.
    /// </summary>
    private static List<string> RecentPlanTexts(IReadOnlyList<string> paths, Func<string, bool> fits)
    {
        var entries = paths.Select(path => new RecentPlanEntry(path)).ToList();
        var texts = entries.Select(entry => entry.Text(fits)).ToList();

        foreach (var same in Enumerable.Range(0, texts.Count).GroupBy(i => texts[i]).Where(g => g.Count() > 1))
        {
            foreach (var i in same)
            {
                foreach (var j in same)
                    entries[i].ShowWhereItDiffers(entries[j]);
            }

            foreach (var i in same)
                texts[i] = entries[i].Text(fits);
        }

        return texts;
    }

    /// <summary>One recent plan path, in the parts its menu text is made of.</summary>
    private sealed class RecentPlanEntry
    {
        private const string Gap = "…";

        /// <summary>The fewest characters a name shortened in its middle keeps.</summary>
        private const int FewestKept = 4;

        private readonly string _fileName;
        private readonly string _directory;
        private readonly string _root;
        private readonly string[] _folders;

        /// <summary>
        /// The folders that must show to tell this entry from another, by index, each with the
        /// place in its name where the difference is.
        /// </summary>
        private readonly Dictionary<int, int> _differing = new();

        public RecentPlanEntry(string path)
        {
            _fileName = Path.GetFileName(path);
            _directory = Path.GetDirectoryName(path) ?? "";
            _root = Path.GetPathRoot(_directory) ?? "";
            _folders = _directory[_root.Length..].Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>Marks the last folder, counting from the file, that is not the other's.</summary>
        public void ShowWhereItDiffers(RecentPlanEntry other)
        {
            for (var back = 1; back <= _folders.Length; back++)
            {
                var mine = _folders[^back];
                var theirs = back <= other._folders.Length ? other._folders[^back] : "";
                if (mine == theirs)
                    continue;

                _differing[_folders.Length - back] = mine.Zip(theirs).TakeWhile(pair => pair.First == pair.Second).Count();
                return;
            }
        }

        public string Text(Func<string, bool> fits)
        {
            var whole = _directory.Length == 0 ? _fileName : $"{_fileName}  —  {_directory}";
            if (fits(whole) || _folders.Length == 0)
                return whole;

            var shown = new SortedSet<int>(_differing.Keys) { _folders.Length - 1 };
            var names = (string[])_folders.Clone();
            var fileName = _fileName;

            // More of the last folders, for as long as they fit.
            for (var i = _folders.Length - 2; i >= 0; i--)
            {
                if (!shown.Add(i))
                    continue;

                if (!fits(Join(fileName, names, shown)))
                {
                    shown.Remove(i);
                    break;
                }
            }

            /* Folder names too long for the menu on their own are shortened in their middle, the
               longest first, and after them the file name. */
            var kept = shown.ToDictionary(i => i, i => _folders[i].Length);
            var keptOfFileName = _fileName.Length;
            while (!fits(Join(fileName, names, shown)))
            {
                var longest = kept.Where(k => k.Value > FewestKept).OrderByDescending(k => k.Value).ToList();
                if (longest.Count > 0)
                {
                    var i = longest[0].Key;
                    kept[i] = longest[0].Value - 1;
                    names[i] = ShortenName(_folders[i], kept[i], _differing.GetValueOrDefault(i, -1));
                }
                else if (keptOfFileName > FewestKept)
                {
                    fileName = ShortenName(_fileName, --keptOfFileName, -1);
                }
                else
                {
                    break;
                }
            }

            return Join(fileName, names, shown);
        }

        private string Join(string fileName, string[] names, SortedSet<int> shown)
        {
            var parts = new List<string>();
            for (var i = 0; i < names.Length; i++)
            {
                if (shown.Contains(i))
                    parts.Add(names[i]);
                else if (parts.Count == 0 || parts[^1] != Gap)
                    parts.Add(Gap);
            }

            var root = _root.Length == 0 || Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;
            return $"{fileName}  —  {root}{string.Join(Path.DirectorySeparatorChar, parts)}";
        }

        /// <summary>
        /// <paramref name="name"/> with all but <paramref name="keep"/> of its characters taken
        /// out of the middle. A difference at <paramref name="differsAt"/> stays in view.
        /// </summary>
        private static string ShortenName(string name, int keep, int differsAt)
        {
            var head = (keep + 1) / 2;
            var tail = keep - head;
            if (differsAt < head || differsAt >= name.Length - tail)
                return name[..head] + Gap + name[^tail..];

            var from = Math.Min(differsAt, name.Length - tail);
            return name[..head] + Gap + name.Substring(from, tail) + Gap;
        }
    }

    private void RecentPlanItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string path)
            return;

        OpenRecentPlan(path);
    }

    /// <summary>
    /// Opens one remembered plan, or explains why it cannot and forgets it.
    ///
    /// <para>Split out of the menu handler because the empty state on a fresh query tab offers
    /// the same list: a file that has been moved or deleted has to be reported and dropped there
    /// too, not silently do nothing.</para>
    /// </summary>
    internal void OpenRecentPlan(string path)
    {
        if (!File.Exists(path))
        {
            // File was moved or deleted — remove from the list and notify the user
            AppSettingsService.RemoveRecentPlan(_appSettings, path);
            AppSettingsService.Save(_appSettings);
            RebuildRecentPlansMenu();

            ShowError($"The file no longer exists and has been removed from recent plans:\n\n{path}");
            return;
        }

        LoadPlanFile(path);
    }

    private void ClearRecentPlans_Click(object? sender, RoutedEventArgs e)
    {
        _appSettings.RecentPlans.Clear();
        AppSettingsService.Save(_appSettings);
        RebuildRecentPlansMenu();
    }
}
