using System.Text.RegularExpressions;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Output;

namespace PlanViewer.Cli;

/// <summary>
/// Which server and database the Query Store export in a folder belongs to. Query and plan IDs are
/// counted per database, so two databases have files of the same name. The end of summary.txt
/// records both names.
/// </summary>
internal static partial class QueryStoreExportFolder
{
    private const string ServerLine = "Server: ";
    private const string DatabaseLine = "Database: ";

    /// <summary>The first line of summary.txt. Older versions wrote "queries" for "plans", and no record.</summary>
    [GeneratedRegex(@"^=== Query Store Analysis: (?<database>.*) \(\d+ (plans?|queries), top by ")]
    private static partial Regex Header();

    public static IEnumerable<string> Record(string server, string database) =>
        [ServerLine + server, DatabaseLine + database];

    /// <summary>What <see cref="QueryStoreCommand"/> writes to a summary before the first plan.</summary>
    public const string NotFinished = " Not finished: the run that writes this summary was stopped or is still running.";

    private const string PlanFiles = "query_*_plan_*";

    /// <summary>The plan files in the folder, with the time each was written.</summary>
    public static List<(string Name, DateTime Written)> Plans(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, PlanFiles).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList()
            : [];

    /// <summary>Throws when <paramref name="folder"/> cannot take this export. Writes nothing.</summary>
    public static Task CheckAsync(string folder, string server, string database) =>
        WithSummaryAsync(folder, summary =>
        {
            if (!File.Exists(summary))
            {
                Judge(folder, null, server, database);
                return true;
            }

            using var stream = new FileStream(summary, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Judge(folder, ReadLines(stream), server, database);
        });

    /// <summary>
    /// Checks again and writes the first summary, with the file held open for both. So of two exports
    /// started together, the second one finds the summary of the first and stops.
    /// </summary>
    /// <returns>False when the plans there are from a version that did not record the server.</returns>
    public static Task<bool> ClaimAsync(string folder, string server, string database, IEnumerable<string> lines) =>
        WithSummaryAsync(folder, summary =>
        {
            var isNew = !File.Exists(summary);
            if (isNew)
                Judge(folder, null, server, database);

            using var stream = new FileStream(
                summary, isNew ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var serverKnown = isNew || Judge(folder, ReadLines(stream), server, database);

            // Over the old text and then cut, so a full disk does not stop it when the old one was longer.
            stream.Position = 0;
            using (var writer = new StreamWriter(stream, leaveOpen: true))
            {
                foreach (var line in lines)
                    writer.WriteLine(line);
            }
            stream.SetLength(stream.Position);
            return serverKnown;
        });

    /// <summary>Called with the folder each time <see cref="FinishAsync"/> finds the summary in use. Only tests set it.</summary>
    internal static Action<string>? SummaryInUse { get; set; }

    /// <summary>
    /// Writes the last summary. Another export that checks the folder, or a virus scanner, can hold
    /// the file for a moment, so a failure is tried again for a second.
    /// </summary>
    public static async Task FinishAsync(string folder, IEnumerable<string> lines)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await OutputFile.WriteAsync(Path.Combine(folder, QueryStoreCommand.SummaryFileName), writer =>
                {
                    foreach (var line in lines)
                        writer.WriteLine(line);
                });
                return;
            }
            // Windows refuses to replace an open file with "access denied".
            catch (Exception ex) when (attempt < Attempts
                && (ex is IOException || (ex is UnauthorizedAccessException && OperatingSystem.IsWindows())))
            {
                SummaryInUse?.Invoke(folder);
                await Task.Delay(50);
            }
        }
    }

    private const int Attempts = 20;

    /// <summary>Another export holds the summary for a moment only, so a failure is tried again for a second.</summary>
    private static async Task<bool> WithSummaryAsync(string folder, Func<string, bool> use)
    {
        var path = Path.Combine(folder, QueryStoreCommand.SummaryFileName);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                    throw new UnauthorizedAccessException("It is a folder.");

                var summary = StagedFile.FinalTarget(path);
                return StagedFile.IsDevice(summary) ? Judge(folder, null, "", "") : use(summary);
            }
            catch (IOException) when (attempt < Attempts)
            {
                await Task.Delay(50);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ExportRefusedException(
                    $"Cannot use {path}: {ex.Message} It says which database the files in the folder are from, " +
                    "so nothing was written. Use --output-dir to name another folder.", ex);
            }
        }
    }

    private static string[] ReadLines(Stream stream)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        return reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
    }

    /// <summary>
    /// Throws when the folder holds the export of another server or database, or plans that no summary
    /// names. Without plan files it is free, unless another run has only just begun. False when the
    /// summary names this database and no server.
    /// </summary>
    private static bool Judge(string folder, string[]? lines, string server, string database)
    {
        var hasPlans = Plans(folder).Count > 0;
        if (lines is null || Header().Match(lines[0]) is not { Success: true } header)
        {
            return !hasPlans ? true : throw new ExportRefusedException(
                $"{folder} has Query Store plan files ({PlanFiles}) and no {QueryStoreCommand.SummaryFileName} that says " +
                "which database they are from, so nothing was written. Move those files away, or use --output-dir to name another folder.");
        }

        // The last ones: an error text above them can have any line.
        var ownServer = lines.LastOrDefault(l => l.StartsWith(ServerLine, StringComparison.Ordinal))?[ServerLine.Length..];
        var ownDatabase = lines.LastOrDefault(l => l.StartsWith(DatabaseLine, StringComparison.Ordinal))?[DatabaseLine.Length..]
            ?? header.Groups["database"].Value;

        if (ownDatabase.Equals(database, StringComparison.OrdinalIgnoreCase)
            && (ownServer is null || ownServer.Equals(server, StringComparison.OrdinalIgnoreCase)))
        {
            return ownServer is not null || !hasPlans;
        }

        var other = ownServer is null ? ownDatabase : $"{ownServer}/{ownDatabase}";
        if (hasPlans)
        {
            throw new ExportRefusedException(
                $"{folder} holds the Query Store export of {other}. The files of two databases can have the same names, " +
                "so nothing was written. Use --output-dir to name another folder.");
        }

        return !lines.Contains(NotFinished) ? true : throw new ExportRefusedException(
            $"An export of {other} to {folder} is running or was stopped, so nothing was written. Use --output-dir to name " +
            $"another folder. If that export was stopped, delete its {QueryStoreCommand.SummaryFileName}.");
    }
}

/// <summary>The folder cannot take this export. The message says how to go on.</summary>
internal sealed class ExportRefusedException(string message, Exception? inner = null) : Exception(message, inner);
