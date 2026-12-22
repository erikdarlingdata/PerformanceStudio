using Microsoft.Data.SqlClient;

namespace PlanViewer.Cli;

public static class ConnectionHelper
{
    public static string BuildConnectionString(
        string server, string database, string login, string password,
        bool trustCert, bool multipleActiveResultSets = false)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = database,
            UserID = login,
            Password = password,
            ApplicationName = "PlanViewer",
            ConnectTimeout = 15,
            TrustServerCertificate = trustCert,
            // Keep encryption mandatory regardless of --trust-cert. --trust-cert only
            // skips certificate *validation* (for self-signed certs); it must not also
            // drop the connection to optional/plaintext, which would allow a MITM.
            Encrypt = SqlConnectionEncryptOption.Mandatory
        };

        if (multipleActiveResultSets)
            builder.MultipleActiveResultSets = true;

        return builder.ConnectionString;
    }

    public static EnvFile LoadEnvFile() => LoadEnvFile(Directory.GetCurrentDirectory());

    public static EnvFile LoadEnvFile(string directory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var envPath = Path.GetFullPath(Path.Combine(directory, ".env"));

        if (!File.Exists(envPath))
            return new EnvFile(null, result);

        string[] lines;
        try
        {
            lines = File.ReadAllLines(envPath);
        }
        catch (Exception ex) when (FileReadError.Is(ex))
        {
            return EnvFile.Unreadable(envPath, FileReadError.Describe(envPath, ex));
        }

        foreach (var line in lines)
        {
            if (ParseEnvLine(line) is { } entry)
                result[entry.Key] = entry.Value;
        }

        return new EnvFile(envPath, result);
    }

    /// <summary>
    /// Reads one line of a .env file. Returns null for a blank line, a comment line or a line with no key.
    /// A line may start with "export ". A value in quotes ends at the closing quote, and text after the
    /// closing quote may only be a comment. A value with no quotes ends at the first "#" that follows a
    /// space or tab, so a "#" inside a password (with no space before it) stays part of the value. A value
    /// that is only such a comment ("KEY= # note") is empty.
    /// </summary>
    internal static KeyValuePair<string, string>? ParseEnvLine(string line)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            return null;

        if (trimmed.Length > "export".Length &&
            trimmed.StartsWith("export", StringComparison.Ordinal) &&
            char.IsWhiteSpace(trimmed["export".Length]))
        {
            trimmed = trimmed["export".Length..].TrimStart();
        }

        var eqIndex = trimmed.IndexOf('=');
        if (eqIndex <= 0)
            return null;

        var key = trimmed[..eqIndex].Trim();
        var afterEquals = trimmed[(eqIndex + 1)..];
        var value = afterEquals.Trim();

        // Only a comment: the "#" follows a space or tab, as the one after a value does.
        if (value.StartsWith('#') && afterEquals[0] is ' ' or '\t')
            return new KeyValuePair<string, string>(key, "");

        if (value.Length > 0 && (value[0] == '"' || value[0] == '\''))
        {
            // The first closing quote that is followed by nothing or by a comment ends the value.
            for (var i = 1; i < value.Length; i++)
            {
                if (value[i] != value[0])
                    continue;

                var rest = value[(i + 1)..].TrimStart();
                if (rest.Length == 0 || rest[0] == '#')
                    return new KeyValuePair<string, string>(key, value[1..i]);
            }
        }

        // No quotes, or a quote that never closes: the value ends at " #" (a "#" after a space or tab).
        for (var i = 1; i < value.Length; i++)
        {
            if (value[i] == '#' && (value[i - 1] == ' ' || value[i - 1] == '\t'))
            {
                value = value[..i].TrimEnd();
                break;
            }
        }

        return new KeyValuePair<string, string>(key, value);
    }

    /// <summary>
    /// True when the plan input needs no server: a file that exists and is not a .sql file, or plan XML on stdin (the
    /// --stdin option, or piped text with no file and no --query). A server from a .env file must not
    /// turn these into a connection. The caller still goes live when --server was given on the command line.
    /// </summary>
    internal static bool PlanInputNeedsNoServer(
        FileInfo? file, bool stdin, string? query, bool passwordFromStdin, bool inputRedirected)
    {
        if (!string.IsNullOrEmpty(query))
            return false;

        if (stdin)
            return true;

        if (file == null)
            return inputRedirected && !passwordFromStdin;

        // Only a .sql file holds a query to run. Any other file is read as plan XML, whatever its name.
        return file.Exists &&
               !string.Equals(file.Extension, ".sql", StringComparison.OrdinalIgnoreCase);
    }
}
