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
    /// <para>This changes the messages in <paramref name="result"/>, so write any JSON before it.</para>
    /// </summary>
    public static void Write(AnalysisResult result, TextWriter writer)
    {
        foreach (var statement in result.Statements)
        {
            PlainBullets(statement.Warnings);
            if (statement.OperatorWarnings != null)
                PlainBullets(statement.OperatorWarnings);

            var pending = new Stack<OperatorResult>();
            if (statement.OperatorTree != null)
                pending.Push(statement.OperatorTree);
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                PlainBullets(node.Warnings);
                foreach (var child in node.Children)
                    pending.Push(child);
            }
        }

        TextFormatter.WriteText(result, writer);
    }

    private static void PlainBullets(List<WarningResult> warnings)
    {
        foreach (var warning in warnings)
            warning.Message = warning.Message.Replace('\u2022', '-');
    }
}
