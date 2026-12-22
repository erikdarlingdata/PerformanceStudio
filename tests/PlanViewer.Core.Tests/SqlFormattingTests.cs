using System.Linq;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Format button replaces the editor text with what the script generator writes from the
/// parse tree. The tree holds no comments, so the formatted text has none: the count lets the
/// status line say so. The generator also ends its output with blank lines the input did not have.
/// </summary>
public class SqlFormattingTests
{
    [Theory]
    [InlineData("select 1", 0)]
    [InlineData("select 1 -- x", 1)]
    [InlineData("select /* x */ 1", 1)]
    [InlineData("-- a\nselect 1 /* b\nc */", 2)]
    [InlineData("select '-- not a comment' as a, '/* nor this */' as b", 0)]
    [InlineData("select 1 as [--x], 2 as [/* y */]", 0)]
    [InlineData("select '-- text' as a -- a real one", 1)]
    public void CountsTheCommentsInTheInput(string sql, int expected)
    {
        var (_, errors, commentCount) = SqlFormattingService.Format(sql);

        Assert.Null(errors);
        Assert.Equal(expected, commentCount);
    }

    [Fact]
    public void TheFormattedTextHasNoCommentsLeft()
    {
        var (formatted, _, commentCount) = SqlFormattingService.Format("select 1 -- x\n/* y */");

        Assert.Equal(2, commentCount);
        Assert.DoesNotContain("--", formatted);
        Assert.DoesNotContain("/*", formatted);
    }

    [Fact]
    public void InputWithoutATrailingLineBreakGetsNone()
    {
        var (formatted, _, _) = SqlFormattingService.Format("select 1 from dbo.t where a > 5");

        Assert.False(formatted.EndsWith('\n'));
        Assert.False(formatted.EndsWith('\r'));
        Assert.False(char.IsWhiteSpace(formatted[^1]));
    }

    [Theory]
    [InlineData("select 1 from dbo.t where a > 5\n", "\n")]
    [InlineData("select 1 from dbo.t where a > 5\r\n", "\r\n")]
    [InlineData("select 1 from dbo.t where a > 5\n\n\n", "\n")]
    [InlineData("select 1; select 2\r\n\r\n", "\r\n")]
    public void InputWithATrailingLineBreakGetsExactlyOne(string sql, string lineBreak)
    {
        var (formatted, _, _) = SqlFormattingService.Format(sql);

        Assert.EndsWith(lineBreak, formatted);
        var body = formatted[..^lineBreak.Length];
        Assert.False(body.Length == 0 || char.IsWhiteSpace(body[^1]));
    }

    [Fact]
    public void AGoWithACountIsKeptAndTheBatchesAroundItAreFormatted()
    {
        var (formatted, errors, commentCount) = SqlFormattingService.Format(
            "-- c\nselect 1\ngo\nselect 2\ngo 3 -- three times\nselect 3\n");

        Assert.Null(errors);
        Assert.Equal(1, commentCount);
        Assert.Equal(
            ["SELECT 1;", "go", "", "SELECT 2;", "go 3 -- three times", "", "SELECT 3;", ""],
            formatted.ReplaceLineEndings("\n").Split('\n'));
    }

    [Fact]
    public void AParseErrorInALaterBatchIsReportedAtItsLineInTheWholeScript()
    {
        const string sql = "select 1\r\ngo 2\r\nselect 2\r\nselect from\r\n";

        var (formatted, errors, _) = SqlFormattingService.Format(sql);

        Assert.Equal(sql, formatted);
        var error = Assert.Single(errors!);
        Assert.Equal(4, error.Line);
        Assert.Equal(sql.IndexOf("from", System.StringComparison.Ordinal), error.Offset);
    }

    [Fact]
    public void ABlockThatGoZeroSkipsIsLeftAsWritten()
    {
        var (formatted, errors, _) = SqlFormattingService.Format("this is not sql\ngo 0\nselect 1");

        Assert.Null(errors);
        Assert.Equal(
            ["this is not sql", "go 0", "", "SELECT 1;"],
            formatted.ReplaceLineEndings("\n").Split('\n'));
    }

    [Theory]
    // GO inside a string is text of its batch.
    [InlineData("select '\ngo 5\n' as a\ngo\n", "SELECT '\ngo 5\n' AS a;\ngo\n")]
    // GO lines with nothing between them, one of them first and one last.
    [InlineData("GO\nGO 2\nselect 1\nGO", "GO\n\nGO 2\n\nSELECT 1;\nGO")]
    // Indented, mixed case, the comment right against it.
    [InlineData("select 1\n\t Go--done\nselect 2", "SELECT 1;\nGo--done\n\nSELECT 2;")]
    // A lone carriage return ends a line.
    [InlineData("select 1\rgo 2\rselect 2\r", "SELECT 1;\ngo 2\n\nSELECT 2;\n")]
    public void GoLinesAreKeptWhereverTheyStand(string sql, string expected)
    {
        var (formatted, errors, _) = SqlFormattingService.Format(sql);

        Assert.Null(errors);
        Assert.Equal(expected, formatted.ReplaceLineEndings("\n"));
    }

    private static QuerySessionControl NewSession()
    {
        var window = new MainWindow();
        window.NewQuery_Click(window, new Avalonia.Interactivity.RoutedEventArgs());
        return window.FindControl<TabControl>("MainTabControl")!.Items
            .OfType<TabItem>()
            .Select(tab => tab.Content)
            .OfType<QuerySessionControl>()
            .Last();
    }

    private static string? Status(QuerySessionControl session) =>
        session.FindControl<TextBlock>("StatusText")!.Text;

    [Fact]
    public void StatusSaysHowManyCommentsWereRemovedAndUndoBringsThemBack()
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession();
            const string original = "select 1 -- x\n/* y */";
            session.QueryEditor.Text = original;

            var (formatted, _, commentCount) = SqlFormattingService.Format(original);
            Assert.True(session.ApplyFormattedText(original, formatted, commentCount));

            Assert.Equal(formatted, session.QueryEditor.Text);
            Assert.Equal("2 comments removed. Ctrl+Z undoes it.", Status(session));
            // The status strip is capped at 240 px: about 40 characters at its font size.
            Assert.True(Status(session)!.Length <= 40);

            // The replace is one undo step: a single undo restores the text with its comments.
            session.QueryEditor.Document.UndoStack.Undo();
            Assert.Equal(original, session.QueryEditor.Text);
        });
    }

    [Fact]
    public void StatusUsesTheSingularForOneComment()
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession();
            session.QueryEditor.Text = "select 1 -- x";

            Assert.True(session.ApplyFormattedText("select 1 -- x", "SELECT 1;", 1));

            Assert.Equal("1 comment removed. Ctrl+Z undoes it.", Status(session));
        });
    }

    [Fact]
    public void StatusStaysFormattedWhenThereWereNoComments()
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession();
            session.QueryEditor.Text = "select 1";

            Assert.True(session.ApplyFormattedText("select 1", "SELECT 1;", 0));

            Assert.Equal("Formatted", Status(session));
        });
    }
}
