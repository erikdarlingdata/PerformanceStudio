using System.Text.RegularExpressions;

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

    /// <summary>
    /// The other server and database whose export <paramref name="folder"/> holds, or null when it holds
    /// none, or one of the same database. The summary of an older version names only the database, so
    /// only that is compared.
    /// </summary>
    public static string? OtherExport(string folder, string summaryFileName, string server, string database)
    {
        var path = Path.Combine(folder, summaryFileName);
        if (!File.Exists(path))
            return null;

        var lines = File.ReadAllLines(path);
        if (lines.Length == 0 || Header().Match(lines[0]) is not { Success: true } header)
            return null;

        // The last ones: an error text above them can have any line.
        var ownServer = lines.LastOrDefault(l => l.StartsWith(ServerLine, StringComparison.Ordinal))?[ServerLine.Length..];
        var ownDatabase = lines.LastOrDefault(l => l.StartsWith(DatabaseLine, StringComparison.Ordinal))?[DatabaseLine.Length..]
            ?? header.Groups["database"].Value;

        var same = ownDatabase.Equals(database, StringComparison.OrdinalIgnoreCase)
            && (ownServer is null || ownServer.Equals(server, StringComparison.OrdinalIgnoreCase));
        return same ? null : ownServer is null ? ownDatabase : $"{ownServer}/{ownDatabase}";
    }
}
