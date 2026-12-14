using PlanViewer.Cli;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Server error text is printed to the terminal by the CLI. Control characters in it can move the
/// cursor or overwrite earlier lines, so they are replaced before printing.
/// </summary>
public class TerminalTextTests
{
    [Fact]
    public void ControlCharacters_AreReplaced()
    {
        /* ESC, CR, NUL, BEL, DEL, and the C1 controls U+0080 and U+009B. */
        var text = "a\u001bb\rc\0d\ae\u007ff\u0080g\u009bh";

        Assert.Equal("a?b?c?d?e?f?g?h", TerminalText.Safe(text));
    }

    [Fact]
    public void TabAndNewline_AndOrdinaryText_AreKept()
    {
        var text = "Msg 245\n\tConversion failed: 'abc' é 中";

        Assert.Equal(text, TerminalText.Safe(text));
    }

    [Fact]
    public void NullAndEmpty_AreEmpty()
    {
        Assert.Equal("", TerminalText.Safe(null));
        Assert.Equal("", TerminalText.Safe(""));
    }

    [Fact]
    public void ForTerminal_Redirected_ReturnsTheWriterItself()
    {
        var inner = new StringWriter();

        Assert.Same(inner, TerminalText.ForTerminal(inner, outputRedirected: true));
    }

    [Fact]
    public void ForTerminal_Terminal_ReplacesControlCharactersAndKeepsTabAndNewline()
    {
        var inner = new StringWriter();
        var writer = TerminalText.ForTerminal(inner, outputRedirected: false);

        writer.Write("a\u001bb\u009bc\td");
        writer.Write('\r');
        writer.WriteLine("e\rf");
        writer.WriteLine();
        writer.Write("g\nh");
        writer.Write("i\r\nj");

        Assert.Equal("a?b?c\td?e?f" + inner.NewLine + inner.NewLine + "g\nhi\nj", inner.ToString());
    }
}
