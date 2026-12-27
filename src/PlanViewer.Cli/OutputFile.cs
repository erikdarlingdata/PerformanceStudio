namespace PlanViewer.Cli;

/// <summary>
/// Writes an output file as a new file in the same folder and then moves it over the old one, so a
/// write that fails (a full disk) leaves the old file as it was.
/// </summary>
internal static class OutputFile
{
    public static Task WriteAsync(string path, string text) =>
        WriteAsync(path, writer => writer.Write(text));

    public static async Task WriteAsync(string path, Action<TextWriter> write)
    {
        // A move over a link would replace the link and leave the file it points at unchanged.
        var target = new FileInfo(path).LinkTarget == null
            ? path
            : File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows() && File.Exists(target))
        {
            // A rename ignores the file's own permissions, so a file the user cannot write is refused here.
            using (new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { }
            mode = File.GetUnixFileMode(target);
            options.UnixCreateMode = mode;
        }

        // A short name of its own: a long file name has no room for a suffix.
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(target))!, $"planview-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, options))
            {
                await using var writer = new StreamWriter(stream);
                write(writer);
                await writer.FlushAsync();
                stream.Flush(flushToDisk: true);
            }

            // The umask can take bits away when the file is created.
            if (!OperatingSystem.IsWindows() && mode is { } bits)
                File.SetUnixFileMode(temporary, bits);

            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the first failure is the one to report */ }
            throw;
        }
    }
}
