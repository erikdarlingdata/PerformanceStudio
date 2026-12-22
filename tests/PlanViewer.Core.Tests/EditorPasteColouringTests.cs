using System;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace PlanViewer.Core.Tests;

/// <summary>
/// After a paste over several lines some lines stayed uncoloured. The highlighter redraws only
/// inside the lines that were visible at the last finished layout, so colours that were ready
/// while the layout was still building the pasted lines were never drawn.
/// </summary>
public class EditorPasteColouringTests
{
    /// <summary>
    /// Holds the layout on one line, long enough for the background tokenizer to finish the
    /// visible lines while the editor still says only line 1 is visible.
    /// </summary>
    private sealed class SlowOnce(int lineNumber) : DocumentColorizingTransformer
    {
        public bool Ran { get; private set; }

        protected override void ColorizeLine(DocumentLine line)
        {
            if (Ran || line.LineNumber != lineNumber) return;
            Ran = true;
            Thread.Sleep(1500);
        }
    }

    private static void Settle(Avalonia.Controls.Window window)
    {
        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(25);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    [Theory]
    [InlineData(200)]
    [InlineData(20_000)]
    public void EveryVisibleLineOfAPasteIsColoured(int lines)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            Settle(window);
            var view = session.QueryEditor.TextArea.TextView;
            var slow = new SlowOnce(20);
            view.LineTransformers.Add(slow);

            var text = new StringBuilder();
            for (var i = 0; i < lines; i++)
                text.Append("select ").Append(i).Append(" as a;\n");

            session.QueryEditor.Document.Insert(0, text.ToString());
            window.UpdateLayout();
            Settle(window);

            Assert.True(slow.Ran, "the layout never built line 20");
            var keyword = Color.Parse("#569CD6");
            var uncoloured = view.VisualLines
                .Where(line => line.FirstDocumentLine.Length > 0)
                .Where(line => (line.Elements[0].TextRunProperties.ForegroundBrush as ISolidColorBrush)?.Color != keyword)
                .Select(line => line.FirstDocumentLine.LineNumber)
                .ToList();
            Assert.Empty(uncoloured);
            window.Close();
        });
    }
}
