using System.Buffers;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace PlanViewer.Core.Services;

/// <summary>
/// Loads plan XML the same way everywhere. A plan can come from a file, the clipboard, a shared
/// link or an MCP call, so it is read with no DTD and no resolver, and within limits on its size
/// and nesting. A limit that is passed throws an <see cref="XmlException"/>, as malformed XML
/// does, so every caller already handles it.
/// </summary>
internal static class PlanXml
{
    /// <summary>The most characters plan XML can have.</summary>
    internal const int MaxCharacters = 16 * 1024 * 1024;

    /// <summary>
    /// How deep an element can be nested: 8 levels for each of the
    /// <see cref="ShowPlanParser.MaxParseDepth"/> levels the parser accepts. The deepest real
    /// plan measured nests 75 levels.
    /// </summary>
    internal const int MaxDepth = 8 * 1024;

    /// <summary>
    /// The most that the depths of all nodes can add up to. XDocument checks each node it adds
    /// against every ancestor, so its load time grows with this sum, not with the size of the
    /// XML: a few elements nested tens of thousands deep took minutes to load. At this limit a
    /// load takes under a second. The largest real plans measured come to about 100,000.
    /// </summary>
    internal const long MaxDepthSum = 1L << 29;

    /// <summary>
    /// The longest namespace URI that can be declared. XDocument looks a namespace up by its
    /// whole URI each time the namespace changes from one name to the next, so a long URI used
    /// by alternating names costs its length again at every change: a 1.4M-character document
    /// took 25 seconds. Real plans use three namespaces, the longest 55 characters.
    /// </summary>
    internal const int MaxNamespaceLength = 256;

    /// <summary>
    /// The most attributes one element can have. XmlReader reads a whole start tag before it
    /// can say how many attributes the tag has, and a tag with about a million of them took it
    /// 10 to 40 seconds, so they are counted in the text first (<see cref="CheckAttributeCounts"/>).
    /// Real plans have at most 20 on one element.
    /// </summary>
    internal const int MaxAttributes = 1024;

    private const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";

    /// <summary>What ends a step through a start tag: an attribute's "=", a quote, or the tag's end.</summary>
    private static readonly SearchValues<char> StartTagStops = SearchValues.Create("=\"'>");

    /// <summary>
    /// The largest plan file that is read at all, in bytes: three bytes for each of
    /// <see cref="MaxCharacters"/>, which is the most a character takes in UTF-8, and more than the
    /// two a character takes in UTF-16, the encoding SSMS saves plans in (16 MiB of characters is
    /// 32 MiB on disk), plus room for a byte order mark. Taking the MCP path's 16 MiB would refuse
    /// a plan SSMS wrote and this app opens today. The count of characters read is checked as well.
    /// </summary>
    internal const long MaxFileBytes = 3L * MaxCharacters + 4;

    private static XmlException TooLarge() => new(
        $"Plan XML exceeds the supported size limit of {MaxCharacters.ToString("N0", CultureInfo.InvariantCulture)} characters.");

    /// <summary>How many bytes at the start of a file <see cref="UnmarkedUtf16"/> looks at.</summary>
    private const int Utf16SniffBytes = 256;

    /// <summary>
    /// The encoding of UTF-16 text that has no byte order mark, or null when the bytes do not
    /// start as such text does (#924). Its first bytes, up to 256, are characters from U+0001 to
    /// U+00FF (ASCII and accented Latin letters) as UTF-16 writes them: every second byte is
    /// zero and the others are not, in either byte order. The encoding writes no byte order
    /// mark, so a file saved with it stays as it came.
    /// The .sql readers and the plan readers all ask here, and only those first bytes count, so
    /// the same file gets the same answer from both: a copy cut off after an odd byte is
    /// still UTF-16 (#933).
    /// </summary>
    /// <param name="bytes">The whole file, or at least its first 256 bytes.</param>
    internal static System.Text.UnicodeEncoding? UnmarkedUtf16(ReadOnlySpan<byte> bytes)
    {
        var start = bytes[..(Math.Min(bytes.Length, Utf16SniffBytes) & ~1)];
        if (start.Length < 2)
            return null;

        var littleEndian = true;
        var bigEndian = true;
        for (var i = 0; i < start.Length; i += 2)
        {
            littleEndian &= bytes[i] != 0 && bytes[i + 1] == 0;
            bigEndian &= bytes[i] == 0 && bytes[i + 1] != 0;
        }

        if (!littleEndian && !bigEndian)
            return null;

        return new System.Text.UnicodeEncoding(bigEndian, byteOrderMark: false);
    }

    /// <summary>
    /// The one reader for the bytes of a plan: the encoding a byte order mark declares, else UTF-16
    /// by <see cref="UnmarkedUtf16"/>, else UTF-8, and nothing for the odd last byte of a UTF-16
    /// plan. The desktop app, the CLI, the MCP server, the REPL and the web page all read this way.
    /// </summary>
    /// <param name="input">The plan's bytes, seekable and at its start.</param>
    /// <param name="through">A stream over <paramref name="input"/> to read through, such as one
    /// that hashes the bytes. The encoding is still found in <paramref name="input"/>.</param>
    /// <param name="leaveOpen">Whether closing the reader leaves the stream open.</param>
    internal static TextReader PlanReader(Stream input, Stream? through = null, bool leaveOpen = false)
    {
        Span<byte> start = stackalloc byte[Utf16SniffBytes];
        var read = input.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        start = start[..read];
        input.Position = 0;

        var unmarked = UnmarkedUtf16(start);
        var utf16 = unmarked != null
            || start.StartsWith(System.Text.Encoding.Unicode.Preamble)
            || start.StartsWith(System.Text.Encoding.BigEndianUnicode.Preamble);

        var reader = new StreamReader(
            through ?? input,
            (System.Text.Encoding?)unmarked ?? System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 64 * 1024,
            leaveOpen: leaveOpen);

        return utf16 && input.Length % 2 == 1 ? new WithoutDanglingByteReader(reader) : reader;
    }

    /// <summary>
    /// A StreamReader reads the odd last byte of a UTF-16 file as one U+FFFD. This reader leaves it
    /// out, so a plan cut off there still parses, and reads the same as a query does (SqlFileText
    /// does the same for a .sql file).
    /// </summary>
    private sealed class WithoutDanglingByteReader(StreamReader inner) : TextReader
    {
        private int? _next;

        public override int Peek() => _next ??= Following();

        public override int Read()
        {
            var current = Peek();
            if (current >= 0)
                _next = null;
            return current;
        }

        public override int Read(char[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));

        public override int Read(Span<char> buffer)
        {
            var count = 0;
            while (count < buffer.Length && Read() is var next && next >= 0)
                buffer[count++] = (char)next;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<int>(Read(buffer.Span));
        }

        /* Peek answers -1 only at the end of the stream: .NET reads on after a short read (.NET Framework
           did not), so a U+FFFD that the text holds is not taken for the odd byte. */
        private int Following()
        {
            var next = inner.Read();
            return next == '\uFFFD' && inner.Peek() < 0 ? -1 : next;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Reads a plan file as text: UTF-8, unless a byte order mark says otherwise or the file is
    /// UTF-16 without one. Refuses a file that is too large before it reads any of it, and stops
    /// reading at <see cref="MaxCharacters"/> characters. Throws the same <see cref="XmlException"/>
    /// as <see cref="Parse"/> for a plan that is too large.
    /// </summary>
    internal static string ReadFile(string path)
    {
        if (new FileInfo(path).Length > MaxFileBytes)
            throw TooLarge();
        using var file = File.OpenRead(path);
        using var reader = PlanReader(file);
        return ReadLimited(reader);
    }

    /// <summary>The async form of <see cref="ReadFile"/>.</summary>
    internal static async Task<string> ReadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        if (new FileInfo(path).Length > MaxFileBytes)
            throw TooLarge();
        using var file = File.OpenRead(path);
        using var reader = PlanReader(file);
        return await ReadLimitedAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads plan XML from a stream that has no length to check first, such as standard input. It
    /// finds the encoding as <see cref="ReadFileAsync"/> does and keeps the same two limits.
    /// </summary>
    internal static async Task<string> ReadStreamAsync(Stream input, CancellationToken cancellationToken = default)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (bytes.Length + read > MaxFileBytes)
                throw TooLarge();
            bytes.Write(buffer, 0, read);
        }

        bytes.Position = 0;
        using var reader = PlanReader(bytes);
        return await ReadLimitedAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads <paramref name="reader"/> to its end, and throws the "too large" <see cref="XmlException"/>
    /// as soon as it has more than <see cref="MaxCharacters"/> characters, without reading the rest.
    /// For standard input, which has no length to check first.
    /// </summary>
    internal static string ReadLimited(TextReader reader)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (text.Length + read > MaxCharacters)
                throw TooLarge();
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    /// <summary>The async form of <see cref="ReadLimited"/>.</summary>
    internal static async Task<string> ReadLimitedAsync(TextReader reader, CancellationToken cancellationToken = default)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (text.Length + read > MaxCharacters)
                throw TooLarge();
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    internal static XDocument Parse(string xml)
    {
        CheckLimits(xml);
        using var reader = XmlReader.Create(new StringReader(xml), ReaderSettings(async: false));
        return XDocument.Load(reader);
    }

    internal static async Task<XDocument> ParseAsync(string xml, CancellationToken cancellationToken)
    {
        CheckLimits(xml);
        using var reader = XmlReader.Create(new StringReader(xml), ReaderSettings(async: true));
        return await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the XML once without building anything, which takes time in step with its length,
    /// and throws before XDocument starts on XML that is too large, too deeply nested, or that
    /// passes one of the limits on an element's attributes.
    /// </summary>
    private static void CheckLimits(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);

        if (xml.Length > MaxCharacters)
            throw TooLarge();

        CheckAttributeCounts(xml);

        using var reader = XmlReader.Create(new StringReader(xml), ReaderSettings(async: false));
        long depthSum = 0;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement)
                continue;

            if (reader.Depth > MaxDepth)
                throw new XmlException(
                    $"Plan XML exceeds the supported depth limit of {MaxDepth.ToString("N0", CultureInfo.InvariantCulture)} levels.");

            depthSum += reader.Depth;
            if (depthSum > MaxDepthSum)
                throw new XmlException("Plan XML has too many deeply nested elements.");

            if (reader.NodeType == XmlNodeType.Element && reader.HasAttributes)
                CheckAttributes(reader);
        }
    }

    /// <summary>
    /// Counts the attributes of each start tag in the text and throws at the first tag with more
    /// than <see cref="MaxAttributes"/>, in one pass and before XmlReader reads anything. Every
    /// attribute has exactly one "=" outside its quoted value, so the count is the number of "="
    /// between a start tag's "&lt;" and its "&gt;" that are not inside quotes. Comments, CDATA
    /// sections, processing instructions, declarations and end tags are stepped over. Text that is
    /// not well formed stops the count, and XmlReader reports it.
    /// </summary>
    internal static void CheckAttributeCounts(string xml)
    {
        var text = xml.AsSpan();
        var i = 0;

        while (true)
        {
            var open = text[i..].IndexOf('<');
            if (open < 0)
                return;
            i += open + 1;

            var rest = text[i..];
            if (rest.StartsWith("!--", StringComparison.Ordinal))
                i = SkipPast(text, i + 3, "-->");
            else if (rest.StartsWith("![CDATA[", StringComparison.Ordinal))
                i = SkipPast(text, i + 8, "]]>");
            else if (rest.StartsWith("?", StringComparison.Ordinal))
                i = SkipPast(text, i + 1, "?>");
            else if (rest.StartsWith("!", StringComparison.Ordinal) || rest.StartsWith("/", StringComparison.Ordinal))
                i = SkipPast(text, i + 1, ">");
            else
                i = SkipStartTag(text, i);

            if (i < 0)
                return;
        }
    }

    /// <summary>
    /// Steps through one start tag from just after its "&lt;", counting its attributes. Returns
    /// the index after the tag's "&gt;", or -1 at the end of the text.
    /// </summary>
    private static int SkipStartTag(ReadOnlySpan<char> text, int i)
    {
        var attributes = 0;

        while (true)
        {
            var stop = text[i..].IndexOfAny(StartTagStops);
            if (stop < 0)
                return -1;
            i += stop;

            switch (text[i])
            {
                case '>':
                    return i + 1;

                case '=':
                    if (++attributes > MaxAttributes)
                        throw TooManyAttributes();
                    i++;
                    break;

                default:
                    var close = text[(i + 1)..].IndexOf(text[i]);
                    if (close < 0)
                        return -1;
                    i += close + 2;
                    break;
            }
        }
    }

    /// <summary>The index after the first <paramref name="end"/> at or past <paramref name="i"/>, or -1.</summary>
    private static int SkipPast(ReadOnlySpan<char> text, int i, string end)
    {
        if (i > text.Length)
            return -1;

        var found = text[i..].IndexOf(end, StringComparison.Ordinal);
        return found < 0 ? -1 : i + found + end.Length;
    }

    private static XmlException TooManyAttributes() =>
        new($"Plan XML has an element with more than {MaxAttributes.ToString("N0", CultureInfo.InvariantCulture)} attributes.");

    private static void CheckAttributes(XmlReader reader)
    {
        if (reader.AttributeCount > MaxAttributes)
            throw TooManyAttributes();

        while (reader.MoveToNextAttribute())
        {
            if (reader.NamespaceURI == XmlnsNamespace && reader.Value.Length > MaxNamespaceLength)
                throw new XmlException(
                    $"Plan XML declares a namespace longer than {MaxNamespaceLength.ToString("N0", CultureInfo.InvariantCulture)} characters.");
        }

        reader.MoveToElement();
    }

    /// <summary>
    /// The settings XDocument.Parse uses, except that a DTD is refused rather than processed
    /// (plans never have one) and the size limit applies.
    /// </summary>
    private static XmlReaderSettings ReaderSettings(bool async) => new()
    {
        Async = async,
        DtdProcessing = DtdProcessing.Prohibit,
        IgnoreWhitespace = true,
        MaxCharactersInDocument = MaxCharacters,
        XmlResolver = null
    };
}
