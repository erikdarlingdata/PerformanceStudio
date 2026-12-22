using System.Text;

namespace PlanViewer.Cli;

/// <summary>
/// Makes text that came from a server safe to print. Error text from SQL Server can carry any
/// character, and a terminal reads escape sequences, carriage returns and C1 controls as commands
/// to move the cursor, rewrite earlier lines or set the window title.
/// </summary>
internal static class TerminalText
{
    /// <summary>
    /// Replaces every control character with '?': C0 (including escape and a carriage return on its
    /// own) and C1 (U+0080 to U+009F), plus DEL. Tab and line feed stay, so multi-line messages still
    /// read as multiple lines, and a CR LF pair becomes a line feed: SQL Server error text has those.
    /// </summary>
    internal static string Safe(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";

        text = text.Replace("\r\n", "\n");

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

    /// <summary>
    /// The writer to hand to a report that carries plan or server text. On a terminal it is a
    /// filtering wrapper; when the output is redirected or piped it is <paramref name="writer"/>
    /// itself, so files and scripts get the text byte for byte.
    /// </summary>
    internal static TextWriter ForTerminal(TextWriter writer, bool outputRedirected) =>
        outputRedirected ? writer : new SafeTextWriter(writer);

    private static bool IsUnsafe(char c) => char.IsControl(c) && c != '\t' && c != '\n';
}

/// <summary>
/// Passes everything to the inner writer through <see cref="TerminalText.Safe"/>, which writes a
/// CR LF pair as LF: a plan's statement text often has Windows line ends. Line ends the formatter
/// writes itself go straight to the inner writer, so they are not touched.
/// </summary>
internal sealed class SafeTextWriter : TextWriter
{
    private readonly TextWriter _inner;

    internal SafeTextWriter(TextWriter inner) => _inner = inner;

    public override Encoding Encoding => _inner.Encoding;

    public override IFormatProvider FormatProvider => _inner.FormatProvider;

    public override void Write(char value) => _inner.Write(Clean(value.ToString()));

    public override void Write(char[] buffer, int index, int count) =>
        _inner.Write(Clean(new string(buffer, index, count)));

    public override void Write(string? value) => _inner.Write(Clean(value));

    public override void Write(ReadOnlySpan<char> buffer) => _inner.Write(Clean(new string(buffer)));

    public override void WriteLine() => _inner.WriteLine();

    public override void WriteLine(string? value) => _inner.WriteLine(Clean(value));

    public override void WriteLine(ReadOnlySpan<char> buffer) => _inner.WriteLine(Clean(new string(buffer)));

    public override void Flush() => _inner.Flush();

    private static string Clean(string? text) => TerminalText.Safe(text);
}
