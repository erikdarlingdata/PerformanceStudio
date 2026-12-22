/*
 * Copyright (c) 2026 Erik Darling, Darling Data LLC
 *
 * This file is part of the SQL Server Performance Monitor.
 *
 * Licensed under the MIT License. See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
using System.Linq;

namespace PlanViewer.Core.Services;

/// <summary>
/// One batch of a script, as the client tools (SSMS, sqlcmd) cut it at GO.
/// </summary>
/// <param name="Text">The batch text, without the GO line. Never empty or whitespace.</param>
/// <param name="Repeat">How many times to run it: the count of the GO line that ends it, 1 without one.</param>
/// <param name="StartOffset">Offset of the batch's first character in the script.</param>
/// <param name="EndOffset">Offset just past the batch's last character, before the GO line.</param>
/// <param name="SeparatorEndOffset">
/// Offset just past the GO line that ends the batch, or the script length for the last batch.
/// A caret from <paramref name="StartOffset"/> up to, not including, here belongs to this batch:
/// this offset is the first of the next line.
/// </param>
/// <param name="StartLine">1-based line of the batch's first character.</param>
public sealed record SqlBatch(
    string Text,
    int Repeat,
    int StartOffset,
    int EndOffset,
    int SeparatorEndOffset,
    int StartLine)
{
    /// <summary>The first non-blank line of the batch, trimmed and cut for a message.</summary>
    public string FirstLine
    {
        get
        {
            foreach (var line in Text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                return trimmed.Length <= 80 ? trimmed : TextCut.Head(trimmed, 80) + "...";
            }
            return "";
        }
    }
}

/// <summary>
/// Splits a script into batches at GO lines, the way SSMS and sqlcmd do, because the server
/// does not know GO: sent through, it is a syntax error, or, after a statement with no
/// terminator, an alias, and the batches run as one.
///
/// <para>A separator is a line that holds only GO (any case), an optional count, and an optional
/// trailing line comment. A GO line inside a block comment, a string literal, a quoted
/// identifier or a bracketed identifier is text, not a separator. Empty batches are dropped.</para>
/// </summary>
public static class SqlBatchSplitter
{
    private enum Mode { Normal, LineComment, BlockComment, SingleQuote, DoubleQuote, Bracket }

    public static IReadOnlyList<SqlBatch> Split(string? script) => Split(script, keepSkipped: false);

    /// <summary>
    /// The same cut, with the stretches that <see cref="Split(string?)"/> drops (blank ones and
    /// GO 0 blocks) kept in place with an empty text, so that every offset has its own entry.
    /// </summary>
    internal static IReadOnlyList<SqlBatch> SplitWithSkipped(string? script) => Split(script, keepSkipped: true);

    /// <summary>
    /// The GO lines that <see cref="Split(string?)"/> cuts at, in order: where each starts, where
    /// its text ends (before the line break) and the count on it.
    /// </summary>
    internal static IReadOnlyList<(int Start, int End, int Repeat)> GoLines(string? script)
    {
        var goLines = new List<(int Start, int End, int Repeat)>();
        Split(script, keepSkipped: false, goLines);
        return goLines;
    }

    private static IReadOnlyList<SqlBatch> Split(string? script, bool keepSkipped,
        List<(int Start, int End, int Repeat)>? goLines = null)
    {
        var batches = new List<SqlBatch>();
        if (string.IsNullOrEmpty(script)) return batches;

        var mode = Mode.Normal;
        var blockDepth = 0;
        var batchStart = 0;
        var batchStartLine = 1;
        var line = 1;
        var atLineStart = true;
        var i = 0;

        while (i < script.Length)
        {
            if (atLineStart && mode == Mode.Normal)
            {
                var lineEnd = LineEnd(script, i);
                if (TryParseGo(script.AsSpan(i, lineEnd - i), out var repeat))
                {
                    var next = SkipLineBreak(script, lineEnd);
                    goLines?.Add((i, lineEnd, repeat));
                    Add(batches, script, batchStart, i, next, repeat, batchStartLine, keepSkipped);
                    if (next > lineEnd) line++;
                    batchStart = next;
                    batchStartLine = line;
                    i = next;
                    atLineStart = true;
                    continue;
                }
            }

            atLineStart = false;
            var c = script[i];

            if (c == '\r' || c == '\n')
            {
                var next = SkipLineBreak(script, i);
                line++;
                i = next;
                atLineStart = true;
                if (mode == Mode.LineComment) mode = Mode.Normal;
                continue;
            }

            var peek = i + 1 < script.Length ? script[i + 1] : '\0';
            switch (mode)
            {
                case Mode.Normal:
                    if (c == '-' && peek == '-') { mode = Mode.LineComment; i += 2; continue; }
                    if (c == '/' && peek == '*') { mode = Mode.BlockComment; blockDepth = 1; i += 2; continue; }
                    if (c == '\'') mode = Mode.SingleQuote;
                    else if (c == '"') mode = Mode.DoubleQuote;
                    else if (c == '[') mode = Mode.Bracket;
                    break;
                case Mode.BlockComment:
                    if (c == '/' && peek == '*') { blockDepth++; i += 2; continue; }
                    if (c == '*' && peek == '/')
                    {
                        blockDepth--;
                        if (blockDepth == 0) mode = Mode.Normal;
                        i += 2;
                        continue;
                    }
                    break;
                case Mode.SingleQuote:
                    /* A doubled quote is an escaped quote: leaving and re-entering the
                       string on consecutive characters gives the same result. */
                    if (c == '\'') mode = Mode.Normal;
                    break;
                case Mode.DoubleQuote:
                    if (c == '"') mode = Mode.Normal;
                    break;
                case Mode.Bracket:
                    if (c == ']') mode = Mode.Normal;
                    break;
            }
            i++;
        }

        Add(batches, script, batchStart, script.Length, script.Length, 1, batchStartLine, keepSkipped);
        return batches;
    }

    private static void Add(List<SqlBatch> batches, string script, int start, int end,
        int separatorEnd, int repeat, int startLine, bool keepSkipped)
    {
        var text = script.Substring(start, end - start);
        if (repeat < 1 || string.IsNullOrWhiteSpace(text)) /* GO 0 runs nothing */
        {
            if (keepSkipped) batches.Add(new SqlBatch("", repeat, start, end, separatorEnd, startLine));
            return;
        }

        /* Trim the leading blank lines out of the span, so StartLine and the offsets point at
           the first real character. */
        var lead = 0;
        while (lead < text.Length && char.IsWhiteSpace(text[lead]))
        {
            if (text[lead] == '\n') startLine++;
            lead++;
        }
        var trimmed = text.TrimEnd();
        batches.Add(new SqlBatch(trimmed[lead..], repeat, start + lead, start + trimmed.Length, separatorEnd, startLine));
    }

    private static int LineEnd(string s, int from)
    {
        var i = from;
        while (i < s.Length && s[i] != '\r' && s[i] != '\n') i++;
        return i;
    }

    private static int SkipLineBreak(string s, int at)
    {
        if (at >= s.Length) return at;
        if (s[at] == '\r' && at + 1 < s.Length && s[at + 1] == '\n') return at + 2;
        if (s[at] == '\r' || s[at] == '\n') return at + 1;
        return at;
    }

    private static bool IsLineComment(ReadOnlySpan<char> s) => s.Length >= 2 && s[0] == '-' && s[1] == '-';

    /// <summary>
    /// True when the line is GO, optionally followed by a count, optionally followed by a
    /// line comment.
    /// </summary>
    private static bool TryParseGo(ReadOnlySpan<char> line, out int repeat)
    {
        repeat = 1;
        var s = line.Trim();
        if (s.Length < 2 || (s[0] != 'G' && s[0] != 'g') || (s[1] != 'O' && s[1] != 'o')) return false;
        s = s[2..];
        if (s.Length == 0) return true;
        if (!char.IsWhiteSpace(s[0]) && !IsLineComment(s)) return false;

        s = s.TrimStart();
        if (s.Length == 0 || IsLineComment(s)) return true;

        var digits = 0;
        while (digits < s.Length && s[digits] >= '0' && s[digits] <= '9') digits++;
        if (digits == 0 || !int.TryParse(s[..digits], out repeat)) return false;

        s = s[digits..].TrimStart();
        return s.Length == 0 || IsLineComment(s);
    }
}

/// <summary>
/// A batch of a multi-batch script failed. The message names the batch by its number and first
/// line, then carries the server's own message; the server's exception is the inner one.
/// </summary>
public sealed class BatchExecutionException : Exception
{
    public int BatchNumber { get; }
    public int BatchCount { get; }
    public string FirstLine { get; }

    public BatchExecutionException(int batchNumber, int batchCount, SqlBatch batch, Exception inner)
        : base($"Batch {batchNumber} of {batchCount} failed (line {batch.StartLine}: {batch.FirstLine}): {inner.Message}", inner)
    {
        BatchNumber = batchNumber;
        BatchCount = batchCount;
        FirstLine = batch.FirstLine;
    }
}

/// <summary>
/// The statements sent ahead of a script's batches (USE, SET options) failed. The message names
/// the statement, then carries the server's own message; the server's exception is the inner one.
/// </summary>
public sealed class SessionSetupException : Exception
{
    public string Statement { get; }

    /// <param name="settings">What was sent, one statement to a line.</param>
    /// <param name="lineNumber">The line the server blames, or 0 when it names none.</param>
    /// <param name="inner">The server's exception.</param>
    public SessionSetupException(string settings, int lineNumber, Exception inner)
        : base($"Session setup failed ({StatementAt(settings, lineNumber)}): {inner.Message}", inner)
    {
        Statement = StatementAt(settings, lineNumber);
    }

    /* The blamed line. Without one, every statement that was sent. */
    private static string StatementAt(string settings, int lineNumber)
    {
        var lines = settings.Split('\n');
        if (lineNumber >= 1 && lineNumber <= lines.Length && !string.IsNullOrWhiteSpace(lines[lineNumber - 1]))
            return lines[lineNumber - 1].Trim();

        return string.Join(" ", lines.Select(l => l.Trim()).Where(l => l.Length > 0));
    }
}
