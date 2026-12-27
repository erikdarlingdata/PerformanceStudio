using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PlanViewer.App.Controls;

namespace PlanViewer.App.Helpers;

/// <summary>
/// The names both Compare Plans pickers list, which the comparison then shows for its two plans. Tabs
/// with one name get what tells them apart: a file its folder, a captured plan its server, database or
/// time, and a number where that is not enough. A name no other tab has stays as it is.
/// </summary>
internal static class PlanPickerLabels
{
    /// <summary>How the parts of two paths compare. Off Windows, One and one can be two folders.</summary>
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>A tab's name and what it knows about where its plan came from.</summary>
    internal sealed record Source(
        string Label, string? Path = null, string? Server = null, string? Database = null, DateTime? Time = null);

    public static List<(string label, PlanViewerControl viewer)> Distinguish(
        IReadOnlyList<(string label, PlanViewerControl viewer)> tabs)
    {
        var labels = Distinguish(tabs.Select(tab => new Source(
            tab.label,
            tab.viewer.SourceFilePath,
            tab.viewer.Origin?.Connection.ServerName ?? tab.viewer.RunServer,
            tab.viewer.Origin?.Database ?? tab.viewer.RunDatabase ?? tab.viewer.SourceDatabase,
            tab.viewer.CapturedAt)).ToList());

        return tabs.Select((tab, index) => (labels[index], tab.viewer)).ToList();
    }

    internal static IReadOnlyList<string> Distinguish(IReadOnlyList<Source> sources)
    {
        var labels = sources.Select(source => source.Label).ToArray();
        var groups = Enumerable.Range(0, sources.Count)
            .GroupBy(index => sources[index].Label, StringComparer.Ordinal)
            .ToList();
        var used = groups.Where(group => group.Count() == 1).Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var group in groups.Where(group => group.Count() > 1))
        {
            var members = group.ToList();
            var details = new string[sources.Count];
            var files = members.Where(index => sources[index].Path != null).ToList();
            foreach (var index in files)
                details[index] = FolderOf(sources[index].Path!, files.Select(file => sources[file].Path!));

            var captured = members.Except(files).ToList();
            foreach (var index in captured)
                details[index] = CaptureOf(sources[index], captured.Select(other => sources[other]).ToList());

            foreach (var same in members.GroupBy(index => details[index], PathComparer))
            {
                var number = 0;
                foreach (var index in same)
                {
                    string label;
                    do
                    {
                        // A detail that only this tab has needs no number, unless the name is taken.
                        var parts = same.Count() == 1 && number == 0 && same.Key.Length > 0
                            ? same.Key
                            : string.Join(", ", new[] { same.Key, (number + 1).ToString(CultureInfo.CurrentCulture) }
                                .Where(part => part.Length > 0));
                        number++;
                        label = $"{group.Key} ({parts})";
                    }
                    while (!used.Add(label));

                    labels[index] = label;
                }
            }
        }

        return labels;
    }

    /// <summary>
    /// The end of the file's folder, as short as still differs from the other paths. Files with
    /// different names, whose tabs were renamed alike, show the file name too.
    /// </summary>
    private static string FolderOf(string path, IEnumerable<string> paths)
    {
        static string[] Parts(string path) => path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        var own = Parts(path);
        var others = paths.Select(Parts)
            .Where(other => !other.SequenceEqual(own, PathComparer))
            .ToList();
        var oneName = others.All(other => PathComparer.Equals(other[^1], own[^1]));

        var shown = oneName ? 2 : 1;
        while (shown < own.Length && others.Any(other =>
                   other.TakeLast(shown).SequenceEqual(own.TakeLast(shown), PathComparer)))
            shown++;

        var parts = own.TakeLast(shown);
        return string.Join(System.IO.Path.DirectorySeparatorChar, oneName ? parts.SkipLast(1) : parts);
    }

    /// <summary>
    /// What differs between the plans that came from no file: the server, then the database, then the
    /// time where those leave two alike. Empty when none of them does.
    /// </summary>
    private static string CaptureOf(Source source, IReadOnlyList<Source> group)
    {
        var parts = new List<string?>();
        if (group.Select(other => other.Server).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            parts.Add(source.Server);
        if (group.Select(other => other.Database).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            parts.Add(source.Database);

        var alike = group.Count(other =>
            string.Equals(other.Server, source.Server, StringComparison.OrdinalIgnoreCase)
            && string.Equals(other.Database, source.Database, StringComparison.OrdinalIgnoreCase)) > 1;
        if (alike || group.Count == 1)
        {
            var oneDay = group.Select(other => other.Time?.Date).Where(day => day != null).Distinct().Count() == 1;
            parts.Add(source.Time?.ToString(oneDay ? "T" : "G", CultureInfo.CurrentCulture));
        }

        return string.Join(", ", parts.Where(part => !string.IsNullOrEmpty(part)));
    }
}
