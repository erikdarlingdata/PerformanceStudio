using System;
using System.Linq;
using AvaloniaEdit.Document;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The GO colouring asks what a line starts inside of for every visible GO line. The answer
/// comes from kept line-start states instead of a scan of the whole script before the line: it
/// must equal the full scan, follow edits, and cost about one pass over the script in total.
/// </summary>
public class SqlLineStartContextCacheTests
{
    // Nested block comments, doubled quotes, quoted names holding ' and --, line comments, CRLF,
    // LF and a bare CR, and GO lines inside and outside comments, strings and names.
    private const string Sample =
        "SELECT 1;\r\n" +
        "GO\r\n" +
        "/* open /* nested\r\n" +
        "GO\r\n" +
        "*/ still comment\r\n" +
        "GO\r\n" +
        "*/ closed\r\n" +
        "GO\r\n" +
        "SELECT 'it''s\r\n" +
        "GO\r\n" +
        "still string' + 'x';\n" +
        "GO\n" +
        "SELECT [O'Brien], \"a -- b\", [x]]y], \"q\"\"r\" FROM t -- 'note\n" +
        "GO -- trailing\n" +
        "SELECT [open\n" +
        "GO\n" +
        "name]\n" +
        "SELECT \"dq\n" +
        "GO\n" +
        "dq\";\n" +
        "-- line /* comment\n" +
        "GO\n" +
        "/* c */ SELECT 1;\r\n" +
        "GO 5\r\n" +
        "SELECT 1;\rGO\r" +
        "/* never closed\n" +
        "GO\n";

    private static int[] LineStarts(TextDocument document) =>
        document.Lines.Select(line => line.Offset).ToArray();

    private static string BuildScript(int lines, int goEvery)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < lines; i++)
            sb.Append(i % goEvery == goEvery - 1 ? "GO" : "SELECT " + i + " /* c */ ; -- note").Append("\r\n");
        return sb.ToString();
    }

    [Theory]
    [InlineData(0)] // ascending
    [InlineData(1)] // descending
    [InlineData(2)] // shuffled, fixed seed
    public void EveryLineStartMatchesAFullScan(int order)
    {
        HeadlessUi.Run(() =>
        {
            var document = new TextDocument(Sample);
            var offsets = LineStarts(document);
            if (order == 1) Array.Reverse(offsets);
            if (order == 2)
            {
                var random = new Random(12345);
                for (var i = offsets.Length - 1; i > 0; i--)
                {
                    var j = random.Next(i + 1);
                    (offsets[i], offsets[j]) = (offsets[j], offsets[i]);
                }
            }

            var cache = new SqlLineStartContextCache();
            foreach (var offset in offsets)
                Assert.Equal(SqlEditorText.ContextAt(Sample, offset), cache.ContextAtLineStart(document, offset));

            // The sample really does cover every state a line can start in.
            var seen = LineStarts(document).Select(o => SqlEditorText.ContextAt(Sample, o)).Distinct().ToHashSet();
            Assert.Contains(SqlCaretContext.Code, seen);
            Assert.Contains(SqlCaretContext.BlockComment, seen);
            Assert.Contains(SqlCaretContext.String, seen);
            Assert.Contains(SqlCaretContext.QuotedName, seen);
        });
    }

    [Fact]
    public void AnAnswerAskedTwiceIsNotScannedTwice()
    {
        HeadlessUi.Run(() =>
        {
            var document = new TextDocument(Sample);
            var cache = new SqlLineStartContextCache();
            var offset = LineStarts(document)[10];

            var first = cache.ContextAtLineStart(document, offset);
            var scanned = cache.CharactersScanned;
            Assert.Equal(first, cache.ContextAtLineStart(document, offset));
            Assert.Equal(scanned, cache.CharactersScanned);
        });
    }

    [Fact]
    public void OpeningACommentNearTheTopChangesTheLinesBelowIt()
    {
        HeadlessUi.Run(() =>
        {
            var document = new TextDocument("SELECT 1;\nGO\nSELECT 2;\nGO\n");
            var cache = new SqlLineStartContextCache();
            var below = LineStarts(document)[3];

            Assert.Equal(SqlCaretContext.Code, cache.ContextAtLineStart(document, below));

            document.Insert(0, "/*");
            below = LineStarts(document)[3];
            Assert.Equal(SqlCaretContext.BlockComment, cache.ContextAtLineStart(document, below));

            document.Remove(0, 2);
            below = LineStarts(document)[3];
            Assert.Equal(SqlCaretContext.Code, cache.ContextAtLineStart(document, below));
        });
    }

    [Fact]
    public void AChangeAtACheckpointKeepsThatCheckpointAndDropsTheOnesAfterIt()
    {
        HeadlessUi.Run(() =>
        {
            var document = new TextDocument("SELECT 1;\nGO\nSELECT 2;\nGO\nSELECT 3;\n");
            var cache = new SqlLineStartContextCache();
            var starts = LineStarts(document);
            foreach (var offset in starts)
                cache.ContextAtLineStart(document, offset);

            // Typing "/*" at the start of line 2 does not change what line 2 starts inside of.
            document.Insert(starts[2], "/*");
            var after = LineStarts(document);
            var scanned = cache.CharactersScanned;
            Assert.Equal(SqlCaretContext.Code, cache.ContextAtLineStart(document, after[2]));
            Assert.Equal(scanned, cache.CharactersScanned);

            // The lines below it are now inside the comment, as a full scan says.
            var text = document.Text;
            foreach (var offset in after)
                Assert.Equal(SqlEditorText.ContextAt(text, offset), cache.ContextAtLineStart(document, offset));
            Assert.Equal(SqlCaretContext.BlockComment, cache.ContextAtLineStart(document, after[3]));
        });
    }

    [Fact]
    public void AnEditInTheMiddleDoesNotRescanTheLinesAboveIt()
    {
        HeadlessUi.Run(() =>
        {
            var document = new TextDocument(BuildScript(2000, 4));
            var cache = new SqlLineStartContextCache();
            foreach (var offset in LineStarts(document))
                cache.ContextAtLineStart(document, offset);

            var middle = LineStarts(document)[1000];
            document.Insert(middle + 2, "'");

            var scanned = cache.CharactersScanned;
            var starts = LineStarts(document);
            var text = document.Text;
            foreach (var offset in starts.Take(1001))
                Assert.Equal(SqlEditorText.ContextAt(text, offset), cache.ContextAtLineStart(document, offset));
            Assert.Equal(scanned, cache.CharactersScanned);

            // Below the edit the answer resumes from the last line start the edit left alone.
            var below = starts[1500];
            Assert.Equal(SqlEditorText.ContextAt(text, below), cache.ContextAtLineStart(document, below));
            Assert.Equal(below - middle, cache.CharactersScanned - scanned);
        });
    }

    [Fact]
    public void AnotherDocumentDoesNotReuseTheFirstOnesAnswers()
    {
        HeadlessUi.Run(() =>
        {
            var commented = new TextDocument("/* open\nGO\nGO\n");
            var plain = new TextDocument("SELECT 1;\nGO\nGO\n");
            var cache = new SqlLineStartContextCache();

            var offset = LineStarts(commented)[2];
            Assert.Equal(SqlCaretContext.BlockComment, cache.ContextAtLineStart(commented, offset));
            Assert.Equal(SqlCaretContext.Code, cache.ContextAtLineStart(plain, LineStarts(plain)[2]));
            Assert.Equal(SqlCaretContext.BlockComment, cache.ContextAtLineStart(commented, offset));
        });
    }

    [Fact]
    public void AllTheLineStartsOfALargeScriptCostAboutOnePassOverIt()
    {
        HeadlessUi.Run(() =>
        {
            var script = BuildScript(5000, 4);
            var document = new TextDocument(script);
            var cache = new SqlLineStartContextCache();

            foreach (var offset in LineStarts(document))
                cache.ContextAtLineStart(document, offset);

            // A scan from the top for each line would be about 5,000 x half the script.
            Assert.True(cache.CharactersScanned <= 2L * script.Length,
                $"scanned {cache.CharactersScanned} characters for a {script.Length} character script");
        });
    }

    [Fact]
    public void JumpingToTheEndThenGoingUpScansAtMostOneChunkPerAsk()
    {
        HeadlessUi.Run(() =>
        {
            var script = BuildScript(20000, 4);
            var document = new TextDocument(script);
            var cache = new SqlLineStartContextCache();
            var starts = LineStarts(document);

            // Ctrl+End, then page up: the first answer is far from any checkpoint, the later ones are above it.
            cache.ContextAtLineStart(document, starts[^1]);
            foreach (var line in new[] { starts.Length / 2, 1000 })
            {
                var before = cache.CharactersScanned;
                Assert.Equal(SqlEditorText.ContextAt(script, starts[line]), cache.ContextAtLineStart(document, starts[line]));
                var scanned = cache.CharactersScanned - before;
                Assert.True(scanned <= SqlLineStartContextCache.ChunkLength,
                    $"scanned {scanned} characters for one ask, the chunk is {SqlLineStartContextCache.ChunkLength}");
            }

            Assert.True(cache.CharactersScanned <= 2L * script.Length,
                $"scanned {cache.CharactersScanned} characters for a {script.Length} character script");
        });
    }

    [Fact]
    public void ALineLongerThanTwoChunksStillAnswersLikeAFullScan()
    {
        HeadlessUi.Run(() =>
        {
            var longLine = "SELECT '" + new string('x', 3 * SqlLineStartContextCache.ChunkLength) + "\r\n";
            var script = longLine + BuildScript(20, 4) + "end'\r\n" + BuildScript(20, 4);
            var document = new TextDocument(script);
            var cache = new SqlLineStartContextCache();

            var starts = LineStarts(document);
            foreach (var offset in starts.Reverse().Concat(starts))
                Assert.Equal(SqlEditorText.ContextAt(script, offset), cache.ContextAtLineStart(document, offset));
            Assert.Contains(SqlCaretContext.String, starts.Select(o => SqlEditorText.ContextAt(script, o)));
        });
    }
}
