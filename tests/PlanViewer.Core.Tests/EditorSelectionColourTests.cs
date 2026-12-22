using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Rendering;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The editor's selection keeps the syntax colours, so its fill has to leave each of them readable
/// and still stand out from the editor's background. The colours are the ones the editor paints,
/// so a theme that changes them is checked as it then is.
/// </summary>
public class EditorSelectionColourTests
{
    /* Plain names, variables, temporary tables, functions, types, strings, numbers, operators and
       both kinds of comment. */
    private const string Sample =
        "select col, count(*), upper(N'x'), cast(1 as int), @n, @@rowcount, [a b]\n"
        + "from sys.objects as o where o.name like 'x%' and 1.5 <> 0x1F;\n"
        + "declare @t table (id bigint identity primary key, d datetime2);\n"
        + "create function dbo.f() returns int as begin return 1 end;\n"
        + "/* block */\n"
        + "GO\n"
        + "select * from #t join ##g on 1 = 1;\n"
        + "-- last";

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var x = v / 255.0;
            return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static double Contrast(Color a, Color b) =>
        (Math.Max(Luminance(a), Luminance(b)) + 0.05) / (Math.Min(Luminance(a), Luminance(b)) + 0.05);

    /// <summary>Every painted run of the visible lines that is not blank, with its colour.</summary>
    private static List<(string Text, Color Colour)> Painted(TextView view)
    {
        if (!view.VisualLinesValid) return [];

        return view.VisualLines
            .SelectMany(line => line.Elements.Select(element => (
                Text: view.Document.GetText(
                    line.FirstDocumentLine.Offset + element.RelativeTextOffset, element.DocumentLength),
                Colour: ((ISolidColorBrush)element.TextRunProperties.ForegroundBrush!).Color)))
            .Where(run => !string.IsNullOrWhiteSpace(run.Text))
            .ToList();
    }

    /// <summary>The colour of the first painted run that holds <paramref name="token"/>.</summary>
    private static Color ColourOf(List<(string Text, Color Colour)> painted, string token) =>
        painted.First(run => run.Text.Contains(token, StringComparison.Ordinal)).Colour;

    /// <summary>
    /// Runs the UI's work until every line of the sample has a colour other than
    /// <paramref name="plain"/>: each has a keyword or a comment in it, and the tokenizer works on
    /// its own thread.
    /// </summary>
    private static List<(string Text, Color Colour)> PaintedWhenColoured(Window window, TextView view, Color plain)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            if (view.VisualLinesValid
                && view.VisualLines.Count == view.Document.LineCount
                && view.VisualLines.All(line => line.Elements.Any(element =>
                    ((ISolidColorBrush)element.TextRunProperties.ForegroundBrush!).Color != plain)))
                return Painted(view);

            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), "the sample did not get its colours");
            System.Threading.Thread.Yield();
        }
    }

    [Fact]
    public void SelectedSyntaxColoursAreReadableAndTheSelectionShowsOnTheBackground()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            var editor = session.QueryEditor;
            var area = editor.TextArea;

            Assert.Null(area.SelectionForeground);
            var fill = Assert.IsAssignableFrom<ISolidColorBrush>(area.SelectionBrush);
            Assert.Equal(1.0, fill.Opacity);
            Assert.Equal(255, fill.Color.A);
            var background = Assert.IsAssignableFrom<ISolidColorBrush>(editor.Background).Color;

            Assert.True(Contrast(fill.Color, background) >= 1.5, "the selection is hard to see on the background");
            Assert.NotNull(area.SelectionBorder);

            editor.Document.Text = Sample;
            var plain = Assert.IsAssignableFrom<ISolidColorBrush>(editor.Foreground).Color;
            var painted = PaintedWhenColoured(window, area.TextView, plain);

            // The grammar colours these. A variable is painted as plain text.
            foreach (var token in new[] { "select", "count", "int", "last" })
                Assert.NotEqual(plain, ColourOf(painted, token));

            var hard = painted
                .Where(run => Contrast(run.Colour, fill.Color) < 3.0)
                .Select(run => $"{run.Text.Trim()} {run.Colour} {Contrast(run.Colour, fill.Color):F2}")
                .ToList();
            Assert.Empty(hard);
            window.Close();
        });
    }
}
