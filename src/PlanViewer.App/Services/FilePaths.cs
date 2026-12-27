using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PlanViewer.App.Services;

/// <summary>Whether two paths name the same file.</summary>
internal static class FilePaths
{
    /// <summary><see cref="Same"/> for lists and sets of paths.</summary>
    internal static readonly IEqualityComparer<string> Comparer = new SameFileComparer();

    /// <summary>
    /// On Windows, full paths compared ignoring case. Elsewhere one volume can ignore case and
    /// the next can keep it, so two paths that differ only in case are looked up on the disk.
    /// Text that cannot be a path, such as an empty entry in the settings file, equals only itself.
    /// </summary>
    internal static bool Same(string first, string second)
    {
        if (string.Equals(first, second, StringComparison.Ordinal))
            return true;
        if (FullOrNull(first) is not { } firstFull || FullOrNull(second) is not { } secondFull)
            return false;

        first = firstFull;
        second = secondFull;
        if (string.Equals(first, second, StringComparison.Ordinal))
            return true;

        return string.Equals(first, second, StringComparison.OrdinalIgnoreCase)
            && (OperatingSystem.IsWindows() || AreOneEntry(first, second));
    }

    private static string? FullOrNull(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// For two existing files whose full paths differ only in case: false when a folder on the
    /// way, or the file itself, has another entry of the same name in another case. When a file
    /// is missing or a folder cannot be listed the answer is no, so neither is taken for the other.
    /// </summary>
    internal static bool AreOneEntry(string first, string second)
    {
        if (!Path.Exists(first) || !Path.Exists(second))
            return false;

        try
        {
            while (Path.GetDirectoryName(first) is { } folder && Path.GetDirectoryName(second) is { } other)
            {
                var name = Path.GetFileName(first);
                if (!string.Equals(name, Path.GetFileName(second), StringComparison.Ordinal)
                    && EntriesNamed(folder, name) != 1)
                {
                    return false;
                }

                first = folder;
                second = other;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Normalized, because HFS+ lists an accented letter as two characters.
    private static int EntriesNamed(string folder, string name) =>
        Directory.EnumerateFileSystemEntries(folder).Count(entry => string.Equals(
            Path.GetFileName(entry).Normalize(), name.Normalize(), StringComparison.OrdinalIgnoreCase));

    private sealed class SameFileComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) =>
            ReferenceEquals(x, y) || (x != null && y != null && Same(x, y));

        public int GetHashCode(string path) =>
            StringComparer.OrdinalIgnoreCase.GetHashCode(FullOrNull(path) ?? path);
    }
}
