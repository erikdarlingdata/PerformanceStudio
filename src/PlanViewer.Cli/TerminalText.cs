namespace PlanViewer.Cli;

/// <summary>
/// Makes text that came from a server safe to print. Error text from SQL Server can carry any
/// character, and a terminal reads escape sequences, carriage returns and C1 controls as commands
/// to move the cursor, rewrite earlier lines or set the window title.
/// </summary>
internal static class TerminalText
{
    /// <summary>
    /// Replaces every control character with '?': C0 (including carriage return and escape) and
    /// C1 (U+0080 to U+009F), plus DEL. Tab and line feed stay, so multi-line messages still read as
    /// multiple lines.
    /// </summary>
    internal static string Safe(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";

        var needsWork = false;
        foreach (var c in text)
        {
            if (IsUnsafe(c))
            {
                needsWork = true;
                break;
            }
        }

        if (!needsWork)
            return text;

        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (IsUnsafe(chars[i]))
                chars[i] = '?';
        }

        return new string(chars);
    }

    private static bool IsUnsafe(char c) => char.IsControl(c) && c != '\t' && c != '\n';
}
