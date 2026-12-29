namespace PlanViewer.Cli;

/// <summary>
/// The connection settings that a command line gave, or those after the .env file filled the gaps.
/// Null is a setting that was not given, so --trust-cert false is not the same as no --trust-cert.
/// </summary>
public sealed record ConnectionSettings(string? Server, string? Database, string? Login, bool? TrustCert);

/// <summary>
/// Connection settings from the .env file in the working directory. Command-line options win over
/// the file, so <see cref="Fill"/> asks the file only for what the command line left out, and the
/// file records each key it supplied. A .env file can pick the server and turn off certificate
/// validation, so <see cref="Notice"/> names the settings it supplied instead of applying them
/// without a word.
/// </summary>
public sealed class EnvFile
{
    private readonly Dictionary<string, string> _values;
    private readonly List<string> _used = [];
    private readonly List<string> _signInIgnored = [];
    private bool _trustCertIgnored;
    private bool _trustCertIgnoredForSavedLogin;

    public EnvFile(string? filePath, Dictionary<string, string> values)
    {
        FilePath = filePath;
        _values = values;

        /* A value with a control character could move the cursor and erase the notice, and no real
           setting needs one. Tab is allowed because it cannot reach another line. */
        var badKey = values.FirstOrDefault(kv =>
            kv.Key.StartsWith("PLANVIEW_", StringComparison.OrdinalIgnoreCase) &&
            kv.Value.Any(c => char.IsControl(c) && c != '\t')).Key;
        if (badKey != null)
            Error = $"The value of {Printable(badKey)} in {Printable(filePath ?? ".env")} has a control character. Fix the value or delete the file.";
    }

    /// <summary>No file and no settings, for a command that needs no server and so reads no .env file.</summary>
    public static EnvFile None => new(null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>The full path of the file, or null when the directory has no .env file.</summary>
    public string? FilePath { get; }

    /// <summary>A line for stderr when the file must not be used, or null. The command stops.</summary>
    public string? Error { get; private set; }

    /// <summary>A .env file that exists but could not be read (no permission, or another process has it open). The command stops.</summary>
    internal static EnvFile Unreadable(string filePath, string error) =>
        new(filePath, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)) { Error = error };

    /// <summary>
    /// Fills the settings that the command line left out. With no server there is nothing to
    /// connect to, so the other settings would have no effect and the file is not asked for them.
    /// When the chosen sign-in takes no login (<paramref name="useLogin"/> false), the result has
    /// none, wherever one was given, and the file is not asked for it.
    /// <paramref name="usesSavedLogin"/> says whether a server and login mean a sign-in with a stored
    /// credential. The commands call this through <see cref="Commands.CliConnectionResolver.TryFill"/>.
    /// </summary>
    public ConnectionSettings Fill(
        ConnectionSettings commandLine, bool useLogin = true, Func<string, string?, bool>? usesSavedLogin = null)
    {
        var server = commandLine.Server ?? Use("PLANVIEW_SERVER");
        if (server is null)
            return commandLine;

        var database = commandLine.Database ?? Use("PLANVIEW_DATABASE");
        var login = useLogin ? commandLine.Login ?? UseForServer("PLANVIEW_LOGIN", server) : null;
        return new ConnectionSettings(
            server, database, login,
            commandLine.TrustCert ?? TrustCertFromFile(server, () => usesSavedLogin?.Invoke(server, login) == true));
    }

    /// <summary>
    /// A line for stderr when the command line gives a login or a password and only the file names a
    /// server, or null. A sign-in from the command line goes only to a server from the command line,
    /// so the command stops before it reads a password.
    /// </summary>
    public string? SignInRefusal(ConnectionSettings commandLine, bool passwordGiven) =>
        commandLine.Server is null && FileServer is not null && (commandLine.Login is not null || passwordGiven)
            ? $"A login or password from the command line is not used for the server in {Printable(FilePath ?? ".env")}. Pass --server to name the server."
            : null;

    /// <summary>The server the file names, or null when it names none. An empty value names none.</summary>
    private string? FileServer =>
        _values.TryGetValue("PLANVIEW_SERVER", out var own) && own.Length > 0 ? own : null;

    private static bool SameServer(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase);

    /* The file may turn off certificate validation only for a server that the file itself names,
       whether the server came from the file or the command line repeats it. Any other server was
       chosen by the user, and a file that sits in the working directory must not weaken the check for
       it. The user also saved a stored credential, so the file never turns validation off for one.
       --trust-cert on the command line still works. */
    private bool TrustCertFromFile(string server, Func<bool> usesSavedLogin)
    {
        if (!IsTrue("PLANVIEW_TRUST_CERT"))
            return false;

        if (FileServer is not { } own || !SameServer(own, server))
        {
            _trustCertIgnored = true;
            return false;
        }

        if (usesSavedLogin())
        {
            _trustCertIgnoredForSavedLogin = true;
            return false;
        }

        Record("PLANVIEW_TRUST_CERT");
        return true;
    }

    /// <summary>
    /// The file's password for a SQL login. Without a login the commands use the credential store or
    /// Windows authentication and ignore any password, so the file is not asked for one.
    /// </summary>
    public string? PasswordFor(ConnectionSettings settings) =>
        settings.Server is not null && !string.IsNullOrEmpty(settings.Login)
            ? UseForServer("PLANVIEW_PASSWORD", settings.Server)
            : null;

    /* A login and password in a file that names a server belong to that server, so they are not sent
       to another one from the command line. A file that names no server gives them to any. */
    private string? UseForServer(string key, string server)
    {
        if (FileServer is not { } own || SameServer(own, server))
            return Use(key);

        if (_values.TryGetValue(key, out var value) && value.Length > 0 && !_signInIgnored.Contains(key))
            _signInIgnored.Add(key);
        return null;
    }

    /// <summary>
    /// One line for stderr that names the file and the keys it supplied, or null when it supplied
    /// none. It never includes a value, so a password in the file stays out of the output.
    /// </summary>
    public string? Notice =>
        _used.Count == 0 ? null : $"Using settings from {Printable(FilePath ?? ".env")}: {string.Join(", ", _used)}";

    /// <summary>
    /// Lines for stderr that the user should see, in the order to print them. Ask after
    /// <see cref="PasswordFor"/>, because the password warning depends on the file having supplied one.
    /// </summary>
    public IReadOnlyList<string> Warnings
    {
        get
        {
            var warnings = new List<string>();
            if (_signInIgnored.Count > 0)
                warnings.Add($"Ignored {string.Join(" and ", _signInIgnored)} in {Printable(FilePath ?? ".env")}: the file names another server, and its login and password are used only for that one. Pass --login and --password-stdin to sign in to this server.");

            if (_trustCertIgnored)
                warnings.Add($"Ignored PLANVIEW_TRUST_CERT in {Printable(FilePath ?? ".env")}: the file can turn off certificate validation only for a server that the file names. Pass --trust-cert to turn it off for this server.");

            if (_trustCertIgnoredForSavedLogin)
                warnings.Add($"Ignored PLANVIEW_TRUST_CERT in {Printable(FilePath ?? ".env")}: the file cannot turn off certificate validation for a stored credential. Pass --trust-cert to turn it off for this server.");

            if (FilePath is not null && !OperatingSystem.IsWindows() &&
                _used.Contains("PLANVIEW_PASSWORD", StringComparer.OrdinalIgnoreCase) &&
                UnixFileModeOrNull(FilePath) is { } mode &&
                PermissionWarning(FilePath, mode) is { } permission)
                warnings.Add(permission);
            return warnings;
        }
    }

    /* The file was read moments ago. If it is gone or unreadable now, the advisory check is skipped. */
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static UnixFileMode? UnixFileModeOrNull(string filePath)
    {
        try
        {
            return File.GetUnixFileMode(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// A warning when the group or other users can read or write a file that holds a password, as ssh
    /// does for a key file. Returns null when only the owner has access. It never includes a value.
    /// </summary>
    public static string? PermissionWarning(string filePath, UnixFileMode mode)
    {
        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
        if ((mode & others) == 0)
            return null;

        var path = Printable(filePath);
        return $"Warning: {path} holds a password and other users can access it. Run: chmod 600 {ShellQuoted(path)}";
    }

    /* Single quotes keep spaces and shell characters in a pasted path literal; a quote inside becomes '\''. */
    private static string ShellQuoted(string value) => "'" + value.Replace("'", "'\\''") + "'";

    /* An empty value counts as not set: PLANVIEW_SERVER= would otherwise connect to the local default
       instance, and an empty login or password would be sent to the server. */
    private string? Use(string key)
    {
        if (!_values.TryGetValue(key, out var value) || value.Length == 0)
            return null;

        Record(key);
        return value;
    }

    private bool IsTrue(string key) =>
        _values.TryGetValue(key, out var value) && value.Equals("true", StringComparison.OrdinalIgnoreCase);

    private void Record(string key)
    {
        if (!_used.Contains(key, StringComparer.OrdinalIgnoreCase))
            _used.Add(key);
    }

    /* A path or key from the file goes to the terminal, so a control character in it is shown as '?'. */
    private static string Printable(string text) =>
        string.Concat(text.Select(c => char.IsControl(c) ? '?' : c));
}
