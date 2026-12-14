using System;
using System.Text.RegularExpressions;

namespace PlanViewer.App.Services;

/// <summary>What the caret is inside of, read from the text before it.</summary>
public enum SqlCaretContext
{
    /// <summary>Plain code: keyword completion belongs here.</summary>
    Code,

    /// <summary>After a "--" on the caret's line.</summary>
    LineComment,

    /// <summary>Inside a "/* ... */" comment that is still open at the caret. These nest in T-SQL.</summary>
    BlockComment,

    /// <summary>Inside a single-quoted string literal that is still open at the caret.</summary>
    String,

    /// <summary>Inside a bracketed or double-quoted name ([O'Brien], "O'Brien") that is still open at the caret.</summary>
    QuotedName,
}

/// <summary>Where a scan of SQL text stands: what it is inside of, how deep the block comments nest, and the closing character of an open quoted name.</summary>
internal readonly record struct SqlScanState(SqlCaretContext Mode, int BlockDepth, char NameClose)
{
    /// <summary>The state at the top of a text.</summary>
    public static SqlScanState Start { get; } = new(SqlCaretContext.Code, 0, ']');
}

/// <summary>
/// Small, editor-independent text rules for the query editor: where the caret is (code, comment
/// or string) and what a GO batch-separator line looks like.
/// </summary>
public static class SqlEditorText
{
    /// <summary>
    /// What the caret is inside of when it sits at <paramref name="offset"/>: a scan of the text
    /// before it. A "--" inside a string is text, a doubled quote inside a string is an escaped
    /// quote and the string goes on, a bracketed or double-quoted name is one span whatever it
    /// holds, and block comments nest, the way the T-SQL lexer and
    /// <c>SqlBatchSplitter</c> read them.
    /// </summary>
    public static SqlCaretContext ContextAt(string? text, int offset)
    {
        if (string.IsNullOrEmpty(text)) return SqlCaretContext.Code;
        var end = Math.Clamp(offset, 0, text.Length);
        return Scan(SqlScanState.Start, text.AsSpan(0, end)).Mode;
    }

    /// <summary>
    /// Scans <paramref name="segment"/> from <paramref name="state"/> and returns the state at its
    /// end. A segment that starts at a line start, resumed from the state at that line start,
    /// gives the same result as a scan from the top of the text: no state at a line start is a
    /// line comment, and no two-character token spans a line break.
    /// </summary>
    internal static SqlScanState Scan(SqlScanState state, ReadOnlySpan<char> segment)
    {
        var mode = state.Mode;
        var blockDepth = state.BlockDepth;
        var nameClose = state.NameClose;
        var end = segment.Length;
        var i = 0;
        while (i < end)
        {
            var c = segment[i];
            // The second character may sit at or past the caret: a "--" or "/*" is only a
            // comment once both characters are before the caret.
            var peek = i + 1 < end ? segment[i + 1] : '\0';

            switch (mode)
            {
                case SqlCaretContext.Code:
                    if (c == '-' && peek == '-') { mode = SqlCaretContext.LineComment; i += 2; continue; }
                    if (c == '/' && peek == '*') { mode = SqlCaretContext.BlockComment; blockDepth = 1; i += 2; continue; }
                    if (c == '\'') mode = SqlCaretContext.String;
                    // A quoted name is one opaque span: an apostrophe or a "--" inside [O'Brien]
                    // or "O'Brien" is part of the name, and must not open a string or a comment.
                    else if (c == '[') { mode = SqlCaretContext.QuotedName; nameClose = ']'; }
                    else if (c == '"') { mode = SqlCaretContext.QuotedName; nameClose = '"'; }
                    break;

                case SqlCaretContext.QuotedName:
                    if (c == nameClose)
                    {
                        // A doubled closing character ("]]", two double quotes) is an escaped one: the name goes on.
                        if (peek == nameClose) { i += 2; continue; }
                        mode = SqlCaretContext.Code;
                    }
                    break;

                case SqlCaretContext.LineComment:
                    if (c == '\r' || c == '\n') mode = SqlCaretContext.Code;
                    break;

                case SqlCaretContext.BlockComment:
                    if (c == '/' && peek == '*') { blockDepth++; i += 2; continue; }
                    if (c == '*' && peek == '/')
                    {
                        blockDepth--;
                        if (blockDepth == 0) mode = SqlCaretContext.Code;
                        i += 2;
                        continue;
                    }
                    break;

                case SqlCaretContext.String:
                    // A doubled quote is an escaped quote: leaving and re-entering the string on
                    // consecutive characters gives the same result.
                    if (c == '\'') mode = SqlCaretContext.Code;
                    break;
            }

            i++;
        }

        return new SqlScanState(mode, blockDepth, nameClose);
    }

    // GO, an optional count, an optional trailing line comment: the line SqlBatchSplitter cuts at.
    private static readonly Regex BatchSeparator = new(
        @"^[ \t]*(?<go>GO)(?:[ \t]+[0-9]+)?[ \t]*(?:--.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// When <paramref name="line"/> holds only a GO batch separator (any case, an optional count,
    /// an optional trailing line comment), the start and length of the GO word within it.
    /// </summary>
    public static bool TryFindBatchSeparator(string line, out int start, out int length)
    {
        start = 0;
        length = 0;
        var match = BatchSeparator.Match(line);
        if (!match.Success) return false;

        var go = match.Groups["go"];
        start = go.Index;
        length = go.Length;
        return true;
    }
}
