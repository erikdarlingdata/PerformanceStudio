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
/// The lines that a taller window brings into view are held to the same (#993).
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

    /// <summary>
    /// The tokenizer's model. No public member of the installation or of the highlighter gives it
    /// out, so it is read from the highlighter's private field.
    /// </summary>
    private static TMModel ModelOf(TextView view)
    {
        var highlighter = view.LineTransformers.OfType<TextMateColoringTransformer>().Single();
        var model = typeof(TextMateColoringTransformer)
            .GetField("_model", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(highlighter) as TMModel;
        Assert.True(model != null,
            "AvaloniaEdit.TextMate's TextMateColoringTransformer has no TMModel in a field named _model, "
            + "which this test reads. Find where the library holds the model now.");
        return model;
    }

    public enum Editor
    {
        Query,
        SessionSchemaTab,
        PlanSchemaWindow
    }

    [Theory]
    [InlineData(Editor.Query)]
    [InlineData(Editor.SessionSchemaTab)]
    [InlineData(Editor.PlanSchemaWindow)]
    public void EveryLineATallerEditorShowsIsColoured(Editor kind)
    {
        const int lines = 12;
        var text = string.Join("\n", Enumerable.Repeat("select 1 as a;", lines));

        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            var editor = session.QueryEditor;
            Window shownIn = window;
            if (kind == Editor.Query)
            {
                editor.Document.Text = text;
            }
            else if (kind == Editor.SessionSchemaTab)
            {
                session.AddSchemaTab("dbo.t", text, isSql: true);
                editor = (AvaloniaEdit.TextEditor)((TabItem)SessionHarness.Strip(session).SelectedItem!).Content!;
            }
            else
            {
                var viewer = new PlanViewer.App.Controls.PlanViewerControl();
                window.Content = viewer;
                window.UpdateLayout();
                viewer.ShowSchemaResult("dbo.t", text);
                shownIn = window.OwnedWindows.Single();
                editor = (AvaloniaEdit.TextEditor)shownIn.Content!;
            }

            var view = editor.TextArea.TextView;
            editor.Height = editor.FontSize * 5;
            Assert.True(PumpUntil(shownIn, () => MiscolouredLines(view).Count == 0), "no colours to start with");
            Assert.InRange(view.VisualLines.Count, 1, lines - 3);

            var model = ModelOf(view);
            var gate = new TokenizerGate();
            model.AddModelTokensChangedListener(gate);
            gate.Hold();
            model.InvalidateLine(0);
            Assert.True(gate.WaitUntilHolding(), "the tokenizer did not start again");
            Dispatcher.UIThread.RunJobs();

            // As in a script that has just opened: no line has its colours yet, and all are waiting.
            for (var line = 0; line < lines; line++)
            {
                model.GetLines().Get(line).Tokens = null;
                model.InvalidateLine(line);
            }

            // The taller layout builds its new lines plain, and the tokenizer finishes before it does.
            var reportedInTime = false;
            view.LineTransformers.Add(new OnceAtLine(lines, () => reportedInTime = gate.Release(lines)));
            editor.Height = editor.FontSize * 4 * lines;
            shownIn.UpdateLayout();
            Assert.True(reportedInTime, "the layout never reached the last line, or the tokenizer did not finish");
            Assert.Equal(lines, view.VisualLines.Count);

            PumpUntil(shownIn, () => MiscolouredLines(view).Count == 0);
            Assert.Empty(MiscolouredLines(view));
            if (shownIn != window) shownIn.Close();
            window.Close();
        });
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

            var gate = new TokenizerGate();
            ModelOf(view).AddModelTokensChangedListener(gate);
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
