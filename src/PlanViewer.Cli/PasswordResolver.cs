namespace PlanViewer.Cli;

/// <summary>
/// Resolves a SQL Server password from the available CLI inputs:
///   1. --password-stdin (reads one line from redirected stdin)
///   2. --password      (inline CLI arg; emits a stderr warning because it's
///                       visible in process listings, shell history, and audit logs)
///   3. PLANVIEW_PASSWORD from the .env file (asked for only when neither option
///                       above gave a password, so the caller knows whether the file supplied it)
/// </summary>
internal static class PasswordResolver
{
    /// <summary>
    /// Reads a piped password, one line, and keeps every character of it, because a space can be
    /// part of a password. A space at the end gets a warning that does not show the password:
    /// `echo password | planview` in cmd.exe adds one.
    /// </summary>
    internal static string ReadPiped(TextReader input, TextWriter error)
    {
        var password = input.ReadLine() ?? "";
        if (password.EndsWith(' '))
        {
            error.WriteLine(
                "Warning: the password from stdin ends with a space, and the space is kept as part of it. " +
                "If you did not mean that, put no space before the pipe.");
        }

        return password;
    }

    /// <summary>
    /// Returns true with a resolved password (which may be null if no source provided
    /// one). Returns false on user error (mutual-exclusion violation or stdin not
    /// redirected when --password-stdin was requested). The caller is responsible
    /// for setting Environment.ExitCode on failure. Messages go to <paramref name="error"/>,
    /// or to stderr when it is null.
    /// </summary>
    public static bool TryResolve(
        string? inlinePassword,
        bool passwordFromStdin,
        bool stdinAlreadyClaimed,
        Func<string?> envPassword,
        out string? password,
        TextWriter? error = null)
    {
        password = null;
        var err = error ?? Console.Error;

        if (passwordFromStdin && !string.IsNullOrEmpty(inlinePassword))
        {
            err.WriteLine("--password and --password-stdin are mutually exclusive.");
            return false;
        }

        if (passwordFromStdin && stdinAlreadyClaimed)
        {
            err.WriteLine("--password-stdin can't be combined with --stdin (both read from stdin).");
            return false;
        }

        if (passwordFromStdin)
        {
            if (!Console.IsInputRedirected)
            {
                err.WriteLine("--password-stdin requires stdin to be redirected (pipe the password into the command).");
                return false;
            }
            password = ReadPiped(Console.In, err);
            return true;
        }

        if (!string.IsNullOrEmpty(inlinePassword))
        {
            err.WriteLine(
                "Warning: --password is visible in process listings and shell history. " +
                "Prefer --password-stdin, PLANVIEW_PASSWORD in a .env file, or the credential store.");
            password = inlinePassword;
            return true;
        }

        password = envPassword();
        return true;
    }
}
