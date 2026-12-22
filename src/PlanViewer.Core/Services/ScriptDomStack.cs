using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace PlanViewer.Core.Services;

/// <summary>
/// Runs ScriptDom work on a thread whose stack is sized for the text.
///
/// <para>ScriptDom calls itself for each level of a long expression (a or a or ..., a + a + ...,
/// nested parentheses), and so do its visitors and its script generators. A stack overflow cannot
/// be caught: it ends the process. On a stack of 1.5 MB, which the UI thread and the pool threads
/// have on Windows, about 700 open parentheses or 8,000 terms of a long expression do it. Reading
/// tokens (GetTokenStream) does not recurse and needs none of this.</para>
/// </summary>
internal static class ScriptDomStack
{
    /* Measured with ScriptDom 180.154 before the code is optimized, on Windows x64, Linux x64 and
       macOS arm64. Windows takes the most: 456 bytes a character for a run of "case~", 414 for
       "case ", and with parentheses 2.1 KB for "(", 2.7 KB for "f(" and 4.4 KB for "(select ".
       Each shape gets at least 1.5 times what it took. The room is reserved, and only what is
       used is committed. */
    private const long BytesPerChar = 700;
    private const long BytesPerOpenParenthesis = 3000;
    private const long BaseStackBytes = 4 * 1024 * 1024;

    /* Holds about 950,000 characters, or 180,000 parentheses that are all open at once. */
    private const long MaxStackBytes = 640 * 1024 * 1024;

    /// <summary>
    /// The most nesting for a caller that waits on the UI thread: about a second of parsing at worst.
    /// It allows about 14,000 parentheses inside each other, or 500 around the tables of a FROM.
    /// A flat script of any length is far below it.
    /// </summary>
    internal const long MaxNestingOnUiThread = 100_000_000;

    /// <summary>
    /// The longest text a caller that waits on the UI thread has parsed: about 0.1 seconds for this many characters of
    /// ordinary SQL, and about 4 seconds for the most nesting RunWarning reads.
    /// </summary>
    internal const int MaxParsedLengthOnUiThread = 50_000;

    /// <summary>
    /// Gives what <paramref name="work"/> returns, run on a thread with room for <paramref name="sql"/>.
    /// An exception from it is thrown again here. False when the text is too long or too deeply
    /// nested, or there is not enough memory for it: the caller gives its safe answer instead.
    /// </summary>
    internal static bool TryRun<T>(string sql, Func<T> work, [MaybeNullWhen(false)] out T result,
        long maxNesting = long.MaxValue)
    {
        result = default;
        /* Before the tokens are read, because this alone refuses the longest texts */
        var stackBytes = BaseStackBytes + sql.Length * BytesPerChar;
        if (stackBytes > MaxStackBytes)
            return false;

        var (deepest, nesting) = Nesting(sql);
        stackBytes += deepest * BytesPerOpenParenthesis;
        if (stackBytes > MaxStackBytes || nesting > maxNesting)
            return false;

        T? made = default;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                made = work();
            }
            catch (Exception ex)
            {
                // Unhandled on this thread, it would end the process
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, (int)stackBytes)
        {
            IsBackground = true,
            Name = "ScriptDom"
        };

        try
        {
            /* Throws when the stack cannot be reserved */
            thread.Start();
            thread.Join();
            failure?.Throw();
        }
        catch (OutOfMemoryException)
        {
            return false;
        }

        result = made!;
        return true;
    }

    /// <summary>
    /// <c>Deepest</c> is the most parentheses open at once. <c>Nesting</c> follows the time the parser
    /// takes, about 9 ns a unit at most: it reads the text inside a parenthesis again for each one
    /// around it, and around the tables of a FROM again for each pair of them.
    ///
    /// <para>Counted from the parser's own tokens, so a parenthesis in a string, a comment or a
    /// quoted name is not one. The tokens end at a string or comment that is never closed, and
    /// there the parser stops too.</para>
    /// </summary>
    internal static (int Deepest, long Nesting) Nesting(string sql)
    {
        /* One version's tokens serve every caller, whatever version parses the text after: they all
           read parentheses, strings, comments and quoted names the same way. */
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        var open = new Stack<bool>(); // for each open parenthesis, whether tables can be in it
        var deepest = 0;
        long aroundTables = 0;
        long nesting = 0;
        TSqlParserToken? before = null;

        foreach (var token in tokens)
        {
            if (token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment)
                continue;

            if (token.TokenType == TSqlTokenType.LeftParenthesis)
            {
                var tables = before?.TokenType == TSqlTokenType.LeftParenthesis ? open.Peek() : TablesFollow(before);
                open.Push(tables);
                deepest = Math.Max(deepest, open.Count);
                if (tables) aroundTables++;
            }
            else if (token.TokenType == TSqlTokenType.RightParenthesis && open.TryPop(out var tables) && tables)
            {
                aroundTables--;
            }

            nesting += open.Count + aroundTables * aroundTables;
            before = token;
        }

        return (deepest, nesting);
    }

    /* A comma can be one in a FROM. Counting every comma so costs nothing: elsewhere the
       parentheses after it are few. */
    private static bool TablesFollow(TSqlParserToken? token) =>
        token?.TokenType is TSqlTokenType.From or TSqlTokenType.Join or TSqlTokenType.Comma
        || (token?.TokenType == TSqlTokenType.Identifier
            && (token.Text.Equals("apply", StringComparison.OrdinalIgnoreCase)
                || token.Text.Equals("using", StringComparison.OrdinalIgnoreCase)));
}
