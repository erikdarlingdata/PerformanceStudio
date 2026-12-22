using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

/// <summary>
/// Formats T-SQL text using Microsoft.SqlServer.TransactSql.ScriptDom.
/// Inspired by https://github.com/madskristensen/SqlFormatter (MIT license).
/// </summary>
internal static class SqlFormattingService
{
    /// <summary>
    /// Formats the given T-SQL text. Returns the formatted text, or the original text
    /// with an error message if parsing fails. <c>commentCount</c> is the number of
    /// comments in the input: the generator writes from the parse tree, which holds no
    /// comments, so none of them are in the formatted text.
    /// </summary>
    public static (string formattedText, IList<ParseError>? errors, int commentCount) Format(string sql, SqlFormatSettings? settings = null)
    {
        settings ??= new SqlFormatSettings();

        var goLines = SqlBatchSplitter.GoLines(sql);
        return goLines.Count == 0 ? FormatBatch(sql, settings) : FormatBatches(sql, goLines, settings);
    }

    /// <summary>
    /// Formats the text between the GO lines one stretch at a time and keeps each GO line as
    /// written: GO is a client-tool command, and the parser does not know the count after it.
    /// A block that GO 0 skips stays as written too. With a parse error anywhere, the whole text
    /// comes back unchanged, and each error is placed by its line and offset in the whole text.
    /// </summary>
    private static (string formattedText, IList<ParseError>? errors, int commentCount) FormatBatches(
        string sql, IReadOnlyList<(int Start, int End, int Repeat)> goLines, SqlFormatSettings settings)
    {
        var blocks = new List<string>();
        var allErrors = new List<ParseError>();
        var commentCount = 0;
        var start = 0;

        for (var i = 0; i <= goLines.Count; i++)
        {
            var last = i == goLines.Count;
            var segment = sql[start..(last ? sql.Length : goLines[i].Start)];
            var block = new List<string>(2);

            if (!string.IsNullOrWhiteSpace(segment))
            {
                if (!last && goLines[i].Repeat == 0)
                {
                    block.Add(segment.Trim('\r', '\n'));
                }
                else
                {
                    var (formatted, errors, comments) = FormatBatch(segment, settings);
                    if (errors != null)
                    {
                        var linesBefore = CountLineBreaks(sql, start);
                        foreach (var e in errors)
                        {
                            allErrors.Add(new ParseError(
                                e.Number, e.Offset + start, e.Line + linesBefore, e.Column, e.Message));
                        }
                    }
                    commentCount += comments;
                    if (!string.IsNullOrWhiteSpace(formatted))
                        block.Add(formatted.TrimEnd());
                }
            }

            if (!last)
            {
                block.Add(sql[goLines[i].Start..goLines[i].End].Trim());
                start = goLines[i].End;
            }

            if (block.Count > 0)
                blocks.Add(string.Join(Environment.NewLine, block));
        }

        if (allErrors.Count > 0)
            return (sql, allErrors, 0);

        var text = string.Join(Environment.NewLine + Environment.NewLine, blocks) + TrailingLineBreak(sql);
        return (text, null, commentCount);
    }

    private static int CountLineBreaks(string text, int end)
    {
        var count = 0;
        for (var i = 0; i < end; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n')))
                count++;
        }
        return count;
    }

    internal const string TooLongMessage =
        "The text is too long to format. Put GO between its parts, then format it again.";

    /* The parse and the generator both call themselves for each level of a long expression */
    private static (string formattedText, IList<ParseError>? errors, int commentCount) FormatBatch(
        string sql, SqlFormatSettings settings)
    {
        /* The thread does not start when its stack cannot be reserved */
        try
        {
            if (ScriptDomStack.Fits(sql))
                return ScriptDomStack.Run(sql, () => FormatParsed(sql, settings));
        }
        catch (OutOfMemoryException)
        {
        }

        return (sql, new List<ParseError> { new(0, 0, 1, 1, TooLongMessage) }, 0);
    }

    private static (string formattedText, IList<ParseError>? errors, int commentCount) FormatParsed(
        string sql, SqlFormatSettings settings)
    {
        var parser = GetParser(settings.SqlVersion);

        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out var errors);

        if (fragment == null)
            return (sql, errors, 0);

        var generator = GetGenerator(settings);
        generator.GenerateScript(fragment, out var formatted);

        // The generator ends its output with blank lines. End the text the way the input ended.
        formatted = formatted.TrimEnd() + TrailingLineBreak(sql);

        // Return any non-fatal parse errors alongside the formatted output
        var hasErrors = errors != null && errors.Count > 0;
        return (formatted, hasErrors ? errors : null, CountComments(fragment));
    }

    /// <summary>
    /// The line break the text ends with, or an empty string when it does not end with one.
    /// </summary>
    private static string TrailingLineBreak(string text)
    {
        if (text.EndsWith("\r\n", System.StringComparison.Ordinal))
            return "\r\n";
        if (text.EndsWith('\n'))
            return "\n";
        if (text.EndsWith('\r'))
            return "\r";
        return "";
    }

    /// <summary>
    /// Counts the line and block comments in the tokens the parser read. A comment marker
    /// inside a string literal or a quoted name is part of that token, so it is not counted.
    /// </summary>
    private static int CountComments(TSqlFragment fragment)
    {
        var tokens = fragment.ScriptTokenStream;
        if (tokens == null)
            return 0;

        var count = 0;
        foreach (var token in tokens)
        {
            if (token.TokenType == TSqlTokenType.SingleLineComment
                || token.TokenType == TSqlTokenType.MultilineComment)
                count++;
        }
        return count;
    }

    private static TSqlParser GetParser(int version)
    {
        return version switch
        {
            80 => new TSql80Parser(true),
            90 => new TSql90Parser(true),
            100 => new TSql100Parser(true),
            110 => new TSql110Parser(true),
            120 => new TSql120Parser(true),
            130 => new TSql130Parser(true),
            140 => new TSql140Parser(true),
            150 => new TSql150Parser(true),
            160 => new TSql160Parser(true),
            _ => new TSql170Parser(true),
        };
    }

    private static SqlScriptGenerator GetGenerator(SqlFormatSettings settings)
    {
        var options = settings.ToGeneratorOptions();

        return settings.SqlVersion switch
        {
            80 => new Sql80ScriptGenerator(options),
            90 => new Sql90ScriptGenerator(options),
            100 => new Sql100ScriptGenerator(options),
            110 => new Sql110ScriptGenerator(options),
            120 => new Sql120ScriptGenerator(options),
            130 => new Sql130ScriptGenerator(options),
            140 => new Sql140ScriptGenerator(options),
            150 => new Sql150ScriptGenerator(options),
            160 => new Sql160ScriptGenerator(options),
            _ => new Sql170ScriptGenerator(options),
        };
    }
}
