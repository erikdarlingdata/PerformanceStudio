using PlanViewer.Core.Output;

namespace PlanViewer.Cli;

/// <summary>
/// The text report as the command line writes it, to the console and to .analysis.txt files.
/// </summary>
internal static class CliTextReport
{
    /// <summary>
    /// Writes the report with "-" where a warning message has a bullet (U+2022). Redirected output is
    /// written in the console's code page, and code page 437 turns that bullet into the BEL character.
    /// The desktop and web apps keep the bullet, and so does JSON, which escapes it.
    ///
    /// <para>The messages in <paramref name="result"/> are changed while the report is written and put
    /// back before this returns, so a caller can still write JSON from it.</para>
    /// </summary>
    public static void Write(AnalysisResult result, TextWriter writer)
    {
        var changed = new List<(WarningResult Warning, string Message)>();
        try
        {
            foreach (var statement in result.Statements)
            {
                PlainBullets(statement.Warnings, changed);
                if (statement.OperatorWarnings != null)
                    PlainBullets(statement.OperatorWarnings, changed);

                var pending = new Stack<OperatorResult>();
                if (statement.OperatorTree != null)
                    pending.Push(statement.OperatorTree);
                while (pending.Count > 0)
                {
                    var node = pending.Pop();
                    PlainBullets(node.Warnings, changed);
                    foreach (var child in node.Children)
                        pending.Push(child);
                }
            }

            TextFormatter.WriteText(result, writer);
        }
        finally
        {
            foreach (var (warning, message) in changed)
                warning.Message = message;
        }
    }

    private static void PlainBullets(
        List<WarningResult> warnings, List<(WarningResult Warning, string Message)> changed)
    {
        foreach (var warning in warnings)
        {
            if (!warning.Message.Contains('\u2022'))
                continue;

            changed.Add((warning, warning.Message));
            warning.Message = warning.Message.Replace('\u2022', '-');
        }
    }
}
