using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.TextMate;
using TextMateSharp.Model;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The lines of a paste get their colours even when the tokenizer finishes them while the layout is
/// still building them, which is when the highlighter drops its own redraw. The test puts the
/// tokenizer exactly there: it holds it until the layout is at the last pasted line, then holds the
/// layout until the tokenizer has reported every line. No step depends on how fast either one is.
/// </summary>
public class EditorPasteColouringTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    private const int PastedOverLines = 15;

    /// <summary>
    /// Listens to the tokenizer after the highlighter does, so a line this has heard of, the
    /// highlighter has heard of. Can keep the tokenizer's thread from going on.
    /// </summary>
    private sealed class TokenizerGate : IModelTokensChangedListener
    {
        private readonly ManualResetEventSlim _open = new(initialState: true);
        private readonly ManualResetEventSlim _holding = new();
        private readonly HashSet<int> _reported = [];

        public void ModelTokensChanged(ModelTokensChangedEvent e)
        {
            lock (_reported)
            {
                foreach (var range in e.Ranges)
                {
                    for (var line = range.FromLineNumber; line <= range.ToLineNumber; line++)
                        _reported.Add(line);
                }
                Monitor.PulseAll(_reported);
            }

            // Only the tokenizer's own thread: a report can come on the UI thread too.
            if (_open.IsSet || Dispatcher.UIThread.CheckAccess()) return;

            _holding.Set();
            _open.Wait(Deadline);
        }

        /// <summary>The tokenizer stops at its next report, until <see cref="Release"/>.</summary>
        public void Hold() => _open.Reset();

        public bool WaitUntilHolding() => _holding.Wait(Deadline);

        /// <summary>Lets the tokenizer go, and waits until it has reported lines 1 to <paramref name="lines"/>.</summary>
        public bool Release(int lines)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            lock (_reported)
            {
                _reported.Clear();
                _open.Set();
                while (!Enumerable.Range(1, lines).All(_reported.Contains))
                {
                    var left = Deadline - waited.Elapsed;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(_reported, left)) return false;
                }
            }
            return true;
        }
    }

    /// <summary>Runs <paramref name="action"/> once, when the layout has coloured one line.</summary>
    private sealed class OnceAtLine(int lineNumber, Action action) : DocumentColorizingTransformer
    {
        private bool _ran;

        protected override void ColorizeLine(DocumentLine line)
        {
            if (_ran || line.LineNumber != lineNumber) return;
            _ran = true;
            action();
        }
    }

    /// <summary>Runs the UI's work until <paramref name="done"/> holds or the deadline passes.</summary>
    private static bool PumpUntil(Window window, Func<bool> done)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            if (done()) return true;
            if (waited.Elapsed > Deadline) return false;
            // Asleep, not spinning: the colours are another thread's work (#993).
            Thread.Sleep(1);
        }
    }

    /// <summary>
    /// The visible lines where the word "select" is not wholly in the keyword colour, each with the
    /// text that is in it.
    /// </summary>
    private static List<string> MiscolouredLines(TextView view)
    {
        var keyword = Color.Parse("#569CD6");
        var wrong = new List<string>();
        if (!view.VisualLinesValid) return ["no layout"];

        foreach (var visual in view.VisualLines)
        {
            var line = visual.FirstDocumentLine;
            var text = view.Document.GetText(line.Offset, line.Length);
            var at = text.IndexOf("select", StringComparison.Ordinal);
            if (at < 0) continue;

            var painted = visual.Elements
                .Where(e => (e.TextRunProperties.ForegroundBrush as ISolidColorBrush)?.Color == keyword)
                .SelectMany(e => Enumerable.Range(e.RelativeTextOffset, e.DocumentLength))
                .ToHashSet();
            if (Enumerable.Range(at, "select".Length).All(painted.Contains)) continue;

            var inColour = new string(text.Select((c, i) => painted.Contains(i) ? c : '.').ToArray());
            wrong.Add($"{line.LineNumber}: {inColour}");
        }
        return wrong;
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    public void EveryVisibleLineOfAPasteIsColoured(string lineBreak)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            var editor = session.QueryEditor;
            var view = editor.TextArea.TextView;

            // A line with colours of its own, which the paste goes in front of.
            editor.Document.Text = "select 'old' as was;";
            Assert.True(PumpUntil(window, () => MiscolouredLines(view).Count == 0), "no colours to start with");

            var highlighter = view.LineTransformers.OfType<TextMateColoringTransformer>().Single();
            /* No public member of the installation or of the highlighter gives out the tokenizer's
               model, so it is read from the highlighter's private field. */
            var model = typeof(TextMateColoringTransformer)
                .GetField("_model", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(highlighter) as TMModel;
            Assert.True(model != null,
                "AvaloniaEdit.TextMate's TextMateColoringTransformer has no TMModel in a field named _model, "
                + "which this test reads. Find where the library holds the model now.");
            var gate = new TokenizerGate();
            model.AddModelTokensChangedListener(gate);
            gate.Hold();
            editor.Document.Insert(editor.Document.TextLength, " ");
            Assert.True(gate.WaitUntilHolding(), "the tokenizer did not report the edit");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var reportedInTime = false;
            view.LineTransformers.Add(new OnceAtLine(PastedOverLines,
                () => reportedInTime = gate.Release(PastedOverLines)));

            /* The last pasted line joins the old one, so its keyword starts in the middle of the
               line, and the old line's colours are at the wrong places in it. */
            var pasted = string.Concat(Enumerable.Repeat("select 1 as a;" + lineBreak, PastedOverLines - 1))
                         + "declare @n int; ";
            editor.Document.Insert(0, pasted);
            window.UpdateLayout();
            Assert.True(reportedInTime, "the layout never reached the last line, or the tokenizer did not finish");
            Assert.Equal(PastedOverLines, view.VisualLines.Count);

            PumpUntil(window, () => MiscolouredLines(view).Count == 0);
            Assert.Empty(MiscolouredLines(view));
            window.Close();
        });
    }
}
