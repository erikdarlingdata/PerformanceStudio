using System;
using System.IO;

namespace PlanViewer.App.Services;

/// <summary>A file's last-write time and length at one moment (#925).</summary>
internal readonly record struct FileStamp(DateTime LastWriteUtc, long Length)
{
    /// <summary>The stamp of the file at <paramref name="path"/>, through a link, or null when there is none to read.</summary>
    internal static FileStamp? Of(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.LinkTarget != null && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
                file = target;

            return file.Exists ? new FileStamp(file.LastWriteTimeUtc, file.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
