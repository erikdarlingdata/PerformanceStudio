using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace PlanViewer.Core.Services;

/// <summary>
/// Runs ScriptDom work on a thread whose stack is sized for the text.
///
/// <para>ScriptDom calls itself for each level of a long expression (a or a or ..., a + a + ...,
/// nested parentheses), and so do its visitors and its script generators. A stack overflow cannot
/// be caught: it ends the process. On a stack of 1.5 MB, which the UI thread and the pool threads
/// have on Windows, about 750 open parentheses or 8,000 terms of a long expression do it. Reading
/// tokens (GetTokenStream) does not recurse and needs none of this.</para>
/// </summary>
internal static class ScriptDomStack
{
    /* The most a level costs before the code is optimized: about 2.1 KB for a parenthesis, which
       is one character, and about 420 bytes a character for everything else (a run of "case ").
       Each has some room over that. The room is reserved, and only what is used is committed. */
    private const long BytesPerChar = 600;
    private const long BytesPerParenthesis = 2600;
    private const long BaseStackBytes = 4 * 1024 * 1024;

    /* Holds about 890,000 characters with no parentheses, or 160,000 that are all parentheses. */
    private const long MaxStackBytes = 512 * 1024 * 1024;

    /// <summary>False for a text too long to parse: the caller gives its safe answer instead.</summary>
    internal static bool Fits(string sql) => StackBytes(sql) <= MaxStackBytes;

    /// <summary>
    /// What <paramref name="work"/> returns, run on a thread with room for <paramref name="sql"/>.
    /// An exception from it is thrown again here. The caller asks <see cref="Fits"/> first.
    /// </summary>
    internal static T Run<T>(string sql, Func<T> work)
    {
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                // Unhandled on this thread, it would end the process
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, (int)Math.Min(StackBytes(sql), MaxStackBytes))
        {
            IsBackground = true
        };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    private static long StackBytes(string sql) =>
        BaseStackBytes + sql.Length * BytesPerChar + sql.AsSpan().Count('(') * BytesPerParenthesis;
}
