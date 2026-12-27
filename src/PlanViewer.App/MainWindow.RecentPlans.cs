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
    /// menu when that changed the list (#970).
    /// </summary>
    internal void ReadRecentPlansAgain()
    {
        if (AppSettingsService.ReloadRecentPlans(_appSettings))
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
        var muted = this.FindResource("ForegroundMutedBrush") as IBrush;

        for (var i = 0; i < texts.Count; i++)
        {
            var path = _appSettings.RecentPlans[i];
            // TextBlocks, because a string header takes an underscore as an access key.
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = RecentPlanGap };
            header.Children.Add(new TextBlock { Text = texts[i].Name });
            if (texts[i].Folder.Length > 0)
                header.Children.Add(new TextBlock { Text = texts[i].Folder, Foreground = muted });

            var item = new MenuItem { Header = header, Tag = path };
            ToolTip.SetTip(item, path);
            // A screen reader gets the whole folder, however much of it the menu has room for.
            var folder = Path.GetDirectoryName(path);
            Avalonia.Automation.AutomationProperties.SetName(item,
                string.IsNullOrEmpty(folder) ? Path.GetFileName(path) : $"{Path.GetFileName(path)} in {folder}");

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

    /// <summary>The room between a file name and its folder.</summary>
    private const double RecentPlanGap = 12;

    /// <summary>What an entry shows: the file name, and its folder or as much of it as fits.</summary>
    internal readonly record struct RecentPlanText(string Name, string Folder);

    /// <summary>
    /// Whether an entry's two texts fit in the menu. The popup is no wider than the theme's
    /// FlyoutThemeMaxWidth, and a longer header is cut off there with nothing to say so.
    ///
    /// <para>The text to measure with is in no tree and inherits no font, so it takes the font
    /// the theme gives the menu.</para>
    /// </summary>
    private Func<RecentPlanText, bool> FitsRecentPlanMenu()
    {
        var maxWidth = this.TryFindResource("FlyoutThemeMaxWidth", out var width) && width is double w ? w : 456;
        var fontSize = this.TryFindResource("ControlContentThemeFontSize", out var size) && size is double s ? s : 14;
        var fontFamily = this.TryFindResource("ContentControlThemeFontFamily", out var font) && font is FontFamily f
            ? f
            : FontFamily.Default;
        var probe = new TextBlock { FontFamily = fontFamily, FontSize = fontSize };

        double WidthOf(string text)
        {
            probe.Text = text;
            probe.Measure(Size.Infinity);
            return probe.DesiredSize.Width;
        }

        return text =>
        {
            var width = WidthOf(text.Name);
            if (text.Folder.Length > 0)
                width += RecentPlanGap + WidthOf(text.Folder);
            return width <= maxWidth - RecentPlanItemChrome;
        };
    }

    /// <summary>
    /// The texts of each entry, the file name and its folder, so that same-named files can be
    /// told apart. A folder that does not fit is shortened in its middle (#924): the drive or share,
    /// "…", and as many of the last folders as fit. Entries that would then read the same also
    /// show the folder where they differ.
    /// </summary>
    internal static List<RecentPlanText> RecentPlanTexts(IReadOnlyList<string> paths, Func<RecentPlanText, bool> fits)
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

            // After every pair is marked, each takes the others' places: all of the group cut a
            // name at the same places.
            foreach (var i in same)
            {
                foreach (var j in same)
                    entries[i].CutWhere(entries[j]);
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
        /// The names that tell this entry from others, each with the places in the name where
        /// the differences are. The key counts from the file, which is 0: 1 is the folder that
        /// holds it, and so on up. Those folders must show.
        /// </summary>
        private readonly Dictionary<int, SortedSet<int>> _differing = new();

        public RecentPlanEntry(string path)
        {
            _fileName = Path.GetFileName(path);
            _directory = Path.GetDirectoryName(path) ?? "";
            _root = Path.GetPathRoot(_directory) ?? "";
            _folders = _directory[_root.Length..].Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// Marks where the file name is not the other's, and the last folder, counting from the
        /// file, that is not the other's.
        /// </summary>
        public void ShowWhereItDiffers(RecentPlanEntry other)
        {
            Mark(0, _fileName, other._fileName);

            for (var back = 1; back <= _folders.Length; back++)
            {
                if (Mark(back, _folders[^back], back <= other._folders.Length ? other._folders[^back] : ""))
                    return;
            }
        }

        private bool Mark(int back, string mine, string theirs)
        {
            if (mine == theirs)
                return false;

            if (!_differing.TryGetValue(back, out var places))
                _differing[back] = places = new SortedSet<int>();

            places.Add(mine.Zip(theirs).TakeWhile(pair => pair.First == pair.Second).Count());
            return true;
        }

        /// <summary>
        /// Takes the other's places for the names both have marked. With three or more entries
        /// one name can differ at several places, and each entry has to show all of them.
        /// </summary>
        public void CutWhere(RecentPlanEntry other)
        {
            foreach (var (back, places) in _differing)
            {
                if (other._differing.TryGetValue(back, out var theirs))
                    places.UnionWith(theirs);
            }
        }

        public RecentPlanText Text(Func<RecentPlanText, bool> fits)
        {
            var whole = new RecentPlanText(_fileName, _directory);
            if (fits(whole) || _folders.Length == 0)
                return whole;

            var shown = new SortedSet<int>(_differing.Keys.Where(back => back > 0).Select(back => _folders.Length - back))
            {
                _folders.Length - 1
            };
            var names = (string[])_folders.Clone();

            // More of the last folders, for as long as they fit.
            for (var i = _folders.Length - 2; i >= 0; i--)
            {
                if (!shown.Add(i))
                    continue;

                if (!fits(Join(_fileName, names, shown)))
                {
                    shown.Remove(i);
                    break;
                }
            }

            if (fits(Join(_fileName, names, shown)))
                return Join(_fileName, names, shown);

            /* Folder names too long for the menu on their own are shortened in their middle, all
               to the longest length that fits, and after them the file name. */
            string[] Shortened(int keep)
            {
                var cut = (string[])_folders.Clone();
                foreach (var i in shown)
                    cut[i] = ShortenName(_folders[i], keep, _differing.GetValueOrDefault(_folders.Length - i));
                return cut;
            }

            var cap = LongestThatFits(
                shown.Max(i => _folders[i].Length), keep => fits(Join(_fileName, Shortened(keep), shown)));
            names = Shortened(cap);
            if (fits(Join(_fileName, names, shown)))
                return Join(_fileName, names, shown);

            string ShortFileName(int keep) => ShortenName(_fileName, keep, _differing.GetValueOrDefault(0));

            var keptOfFileName = LongestThatFits(
                _fileName.Length, keep => fits(Join(ShortFileName(keep), names, shown)));
            return Join(ShortFileName(keptOfFileName), names, shown);
        }

        /// <summary>
        /// The most characters, from <see cref="FewestKept"/> to <paramref name="most"/>, that
        /// <paramref name="fitsWith"/> takes, or <see cref="FewestKept"/> when it takes none.
        /// Halves the range each time: every try measures a text, and the menu is rebuilt on
        /// every plan open.
        /// </summary>
        private static int LongestThatFits(int most, Func<int, bool> fitsWith)
        {
            var low = FewestKept;
            var high = Math.Max(most, FewestKept);
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (fitsWith(middle))
                    low = middle;
                else
                    high = middle - 1;
            }

            return low;
        }

        private RecentPlanText Join(string fileName, string[] names, SortedSet<int> shown)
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
            return new RecentPlanText(fileName, root + string.Join(Path.DirectorySeparatorChar, parts));
        }

        /// <summary>
        /// <paramref name="name"/> with all but <paramref name="keep"/> of its characters taken
        /// out of the middle. The differences at <paramref name="differsAt"/> stay in view, each
        /// with at least one character, so many of them can take more than
        /// <paramref name="keep"/>.
        /// </summary>
        private static string ShortenName(string name, int keep, SortedSet<int>? differsAt)
        {
            if (keep >= name.Length)
                return name;

            /* The cuts count UTF-16 units, so each one moves off the middle of a two-unit
               character. */
            bool Splits(int at) => at > 0 && at < name.Length
                && char.IsHighSurrogate(name[at - 1]) && char.IsLowSurrogate(name[at]);
            int Before(int at) => Splits(at) ? at - 1 : at;
            int After(int at) => Splits(at) ? at + 1 : at;

            var head = Before((keep + 1) / 2);
            var tail = name.Length - Before(name.Length - (keep - (keep + 1) / 2));
            var places = differsAt?.Where(at => at >= head && at < name.Length).ToList() ?? new List<int>();
            if (places.All(at => at >= name.Length - tail))
                return name[..head] + Gap + name[^tail..];

            var each = Math.Max(1, (keep - (keep + 1) / 2) / places.Count);
            var text = new System.Text.StringBuilder(name[..head]);
            var end = head;
            for (var i = 0; i < places.Count; i++)
            {
                var next = i + 1 < places.Count ? places[i + 1] : name.Length;
                var start = Math.Max(end, Before(places[i]));
                var stop = After(places[i] + Math.Min(each, next - places[i]));
                if (start >= stop)
                    continue;
                if (start > end)
                    text.Append(Gap);
                text.Append(name, start, stop - start);
                end = stop;
            }

            if (end < name.Length)
                text.Append(Gap);
            return text.ToString();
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
