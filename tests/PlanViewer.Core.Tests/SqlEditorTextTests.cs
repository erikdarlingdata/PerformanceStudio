using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The query editor's text rules: where the caret is (code, comment or string), which decides
/// whether the keyword list may open, and what a GO batch-separator line looks like.
/// </summary>
public class SqlEditorTextTests
{
    /// <summary>The caret is where the "|" is; the marker is not part of the text.</summary>
    private static SqlCaretContext At(string textWithCaret)
    {
        var caret = textWithCaret.IndexOf('|');
        var text = textWithCaret.Remove(caret, 1);
        return SqlEditorText.ContextAt(text, caret);
    }

    [Theory]
    [InlineData("SELECT sel|", SqlCaretContext.Code)]
    [InlineData("|", SqlCaretContext.Code)]
    [InlineData("-- a note\nSELECT sel|", SqlCaretContext.Code)]
    [InlineData("-- a note\r\nSELECT sel|", SqlCaretContext.Code)]
    [InlineData("SELECT 1 -|", SqlCaretContext.Code)]
    [InlineData("SELECT 1 /|", SqlCaretContext.Code)]
    public void PlainCodeIsCode(string text, SqlCaretContext expected) =>
        Assert.Equal(expected, At(text));

    [Theory]
    [InlineData("-- some wo|")]
    [InlineData("SELECT 1 -- some wo|")]
    [InlineData("--|")]
    [InlineData("-- a\n-- b wo|")]
    public void AfterTwoDashesTheCaretIsInALineComment(string text) =>
        Assert.Equal(SqlCaretContext.LineComment, At(text));

    [Fact]
    public void ALineCommentEndsAtTheLineBreak()
    {
        Assert.Equal(SqlCaretContext.Code, At("-- note\n|"));
        Assert.Equal(SqlCaretContext.Code, At("-- note\r|"));
    }

    [Theory]
    [InlineData("/* some wo|")]
    [InlineData("SELECT 1 /* a\nb wo|")]
    [InlineData("/*|")]
    [InlineData("/* outer /* inner */ still wo|")]
    public void InsideAnOpenBlockCommentTheCaretIsInABlockComment(string text) =>
        Assert.Equal(SqlCaretContext.BlockComment, At(text));

    [Theory]
    [InlineData("/* done */ SELECT sel|")]
    [InlineData("/* done */|")]
    [InlineData("/* outer /* inner */ still */ sel|")]
    public void AClosedBlockCommentIsBehindTheCaret(string text) =>
        Assert.Equal(SqlCaretContext.Code, At(text));

    [Fact]
    public void ABlockCommentIsNotOpenUntilBothCharactersAreBeforeTheCaret() =>
        Assert.Equal(SqlCaretContext.Code, At("SELECT 1 /|*"));

    [Theory]
    [InlineData("SELECT 'some wo|")]
    [InlineData("SELECT '|")]
    [InlineData("SELECT 'it''s wo|")]
    [InlineData("SELECT 'a--b wo|")]
    [InlineData("SELECT 'a/*b wo|")]
    public void InsideAnOpenStringTheCaretIsInAString(string text) =>
        Assert.Equal(SqlCaretContext.String, At(text));

    [Theory]
    [InlineData("SELECT 'done' sel|")]
    [InlineData("SELECT '' sel|")]
    [InlineData("SELECT 'it''s' sel|")]
    public void AClosedStringIsBehindTheCaret(string text) =>
        Assert.Equal(SqlCaretContext.Code, At(text));

    [Theory]
    [InlineData("SELECT * FROM [O'Brien] WHERE sel|")]
    [InlineData("SELECT * FROM \"O'Brien\" WHERE sel|")]
    [InlineData("SELECT [a--b] sel|")]
    [InlineData("SELECT [a/*b] sel|")]
    [InlineData("SELECT [a]]'b] sel|")]
    [InlineData("SELECT \"a\"\"'b\" sel|")]
    public void AnApostropheOrCommentMarkerInsideAQuotedNameIsPartOfTheName(string text) =>
        Assert.Equal(SqlCaretContext.Code, At(text));

    [Theory]
    [InlineData("SELECT [O'Br|")]
    [InlineData("SELECT \"O'Br|")]
    [InlineData("SELECT [a]]b|")]
    public void InsideAnOpenQuotedNameTheCaretIsInAQuotedName(string text) =>
        Assert.Equal(SqlCaretContext.QuotedName, At(text));

    [Fact]
    public void ABracketInsideAStringOrCommentDoesNotOpenAName()
    {
        Assert.Equal(SqlCaretContext.Code, At("SELECT '[' sel|"));
        Assert.Equal(SqlCaretContext.Code, At("-- [\nSELECT sel|"));
        Assert.Equal(SqlCaretContext.Code, At("/* [ */ SELECT sel|"));
    }

    [Fact]
    public void TwoDashesInsideAStringAreNotAComment() =>
        Assert.Equal(SqlCaretContext.Code, At("SELECT 'a -- b' sel|"));

    [Fact]
    public void AQuoteInsideALineCommentDoesNotOpenAString() =>
        Assert.Equal(SqlCaretContext.Code, At("-- it's\nSELECT sel|"));

    [Fact]
    public void AQuoteInsideABlockCommentDoesNotOpenAString() =>
        Assert.Equal(SqlCaretContext.Code, At("/* it's */ SELECT sel|"));

    [Fact]
    public void AnOffsetPastTheEndOrBelowZeroIsClamped()
    {
        Assert.Equal(SqlCaretContext.LineComment, SqlEditorText.ContextAt("-- x", 500));
        Assert.Equal(SqlCaretContext.Code, SqlEditorText.ContextAt("-- x", -3));
        Assert.Equal(SqlCaretContext.Code, SqlEditorText.ContextAt(null, 4));
    }

    [Theory]
    [InlineData("GO", 0, 2)]
    [InlineData("go", 0, 2)]
    [InlineData("Go", 0, 2)]
    [InlineData("  GO  ", 2, 2)]
    [InlineData("\tGO", 1, 2)]
    [InlineData("GO 5", 0, 2)]
    [InlineData("GO -- done", 0, 2)]
    [InlineData("GO 3 -- twice", 0, 2)]
    public void ALineHoldingOnlyGoIsABatchSeparator(string line, int start, int length)
    {
        Assert.True(SqlEditorText.TryFindBatchSeparator(line, out var s, out var l));
        Assert.Equal(start, s);
        Assert.Equal(length, l);
    }

    [Theory]
    [InlineData("")]
    [InlineData("G")]
    [InlineData("GOTO done")]
    [InlineData("GOSELECT")]
    [InlineData("SELECT 1 GO")]
    [InlineData("GO SELECT 1")]
    [InlineData("GO 5x")]
    [InlineData("-- GO")]
    [InlineData("GO;")]
    public void AnythingElseIsNotABatchSeparator(string line) =>
        Assert.False(SqlEditorText.TryFindBatchSeparator(line, out _, out _));
}
