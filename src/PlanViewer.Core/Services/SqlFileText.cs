using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlanViewer.Core.Services;

/// <summary>
/// Reads the text of a .sql file by the rules the desktop app uses (MainWindow.ReadSqlText). A byte
/// order mark decides the encoding. A file with no mark that starts as UTF-16 text does is UTF-16.
/// Any other file with no mark is UTF-8 when its bytes are valid UTF-8.
/// Otherwise it is read with the system ANSI code page, which older SSMS and other Windows tools
/// write. Reading such a file as UTF-8 turns every accented letter into U+FFFD.
/// </summary>
internal static class SqlFileText
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The file's text. <c>AnsiEncoding</c> is the code page the file was read with when it was
    /// not UTF-8 or UTF-16 and had no byte order mark, and null otherwise.
    /// </summary>
    internal static async Task<(string Text, Encoding? AnsiEncoding)> ReadAsync(
        string path, CancellationToken cancellationToken = default) =>
        Decode(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), SystemAnsiCodePage());

    internal static (string Text, Encoding? AnsiEncoding) Decode(byte[] bytes, int ansiCodePage)
    {
        bytes = WithoutDanglingByte(bytes);

        // UTF-16 without a mark is valid UTF-8 with a NUL between all letters, so it is asked first (#924).
        if (PlanXml.UnmarkedUtf16(bytes) is { } utf16)
            return (utf16.GetString(bytes), null);

        try
        {
            // A byte order mark replaces the strict UTF-8 given here, so only unmarked bytes can throw.
            using var reader = new StreamReader(new MemoryStream(bytes), StrictUtf8, detectEncodingFromByteOrderMarks: true);
            return (reader.ReadToEnd(), null);
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8: fall through to the ANSI reading below.
        }

        var ansi = AnsiEncoding(ansiCodePage);
        try
        {
            return (ansi.GetString(bytes), ansi);
        }
        catch (DecoderFallbackException)
        {
            // A byte the code page leaves undefined. Latin-1 maps every byte to a character.
            return (Encoding.Latin1.GetString(bytes), Encoding.Latin1);
        }
    }

    /// <summary>
    /// UTF-16 text is a whole number of pairs of bytes. A file cut off after an odd one, with a
    /// byte order mark or without, loses that byte, so it does not read as U+FFFD and a save does
    /// not write two bytes where the file had one. Any other file comes back as it is.
    /// </summary>
    internal static byte[] WithoutDanglingByte(byte[] bytes)
    {
        if (bytes.Length % 2 == 0)
            return bytes;

        // FF FE 00 00 is UTF-32's mark, which starts as UTF-16's does.
        var marked = (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            || (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE
                && !(bytes.Length >= 4 && bytes[2] == 0 && bytes[3] == 0));

        return marked || PlanXml.UnmarkedUtf16(bytes) != null ? bytes[..^1] : bytes;
    }

    private static Encoding AnsiEncoding(int codePage)
    {
        // Registering the same provider again is harmless.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 0 is "none"; 65001 is a system set to UTF-8 (and the file is not valid UTF-8); the
        // 12xx/20127 pages cannot hold the bytes of an ANSI file either.
        if (codePage <= 0 || codePage >= 65000 || codePage is 1200 or 1201 or 12000 or 12001 or 20127)
            codePage = 1252;

        try
        {
            return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetACP();

    /* The ANSI code page is a Windows setting. macOS and Linux have none, so the culture's is used. */
    private static int SystemAnsiCodePage()
    {
        if (OperatingSystem.IsWindows())
            return (int)GetACP();

        return CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
    }
}
