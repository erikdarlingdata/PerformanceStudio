using System.Text;

namespace PlanViewer.Cli;

/// <summary>
/// The text format has non-ASCII characters in it (the micro sign in "µs", for one). A console that is
/// redirected to a file or a pipe still encodes with the console's own code page, which on Windows is
/// an OEM code page, so the file got one byte (0xE6 for the micro sign) that is not UTF-8. This writes
/// UTF-8 without a byte order mark when stdout or stderr is redirected.
///
/// <para>It replaces the writers and does not set <see cref="Console.OutputEncoding"/>: that call
/// changes the code page of the console window the command runs in, and the change stays after the
/// command ends. A console that is not redirected is left as it is.</para>
/// </summary>
internal static class RedirectedOutput
{
    internal static void UseUtf8()
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        if (Console.IsOutputRedirected)
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });

        if (Console.IsErrorRedirected)
            Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
    }
}
