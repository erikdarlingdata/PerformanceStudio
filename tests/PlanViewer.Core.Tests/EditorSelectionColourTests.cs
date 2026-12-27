using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using PlanViewer.App.Controls;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;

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
    /// its own thread. Only the lines in view are painted, so the editor is first made tall enough
    /// for all of them, whatever the window, the font and the screen's scale are (#993).
    /// </summary>
    private static List<(string Text, Color Colour)> PaintedWhenColoured(TextEditor editor, Color plain)
    {
        var view = editor.TextArea.TextView;
        editor.Height = editor.Document.LineCount * editor.FontSize * 4;

        HeadlessUi.WaitUntil(() =>
        {
            (TopLevel.GetTopLevel(editor) as Window)?.UpdateLayout();
            return view.VisualLinesValid
                && view.VisualLines.Count == view.Document.LineCount
                && view.VisualLines.All(line => line.Elements.Any(element =>
                    ((ISolidColorBrush)element.TextRunProperties.ForegroundBrush!).Color != plain));
        }, "the sample did not get its colours");

        return Painted(view);
    }

    /// <summary>
    /// Every colour the theme can give SQL: each scope the grammar names, looked up in the theme
    /// the editors use. A sample reaches only some of them. Each scope is looked up directly
    /// under the grammar's root, so a theme rule that asks for another scope between the two is
    /// not reached.
    /// </summary>
    private static Dictionary<string, Color> ColoursTheGrammarCanTake()
    {
        var options = new RegistryOptions(ThemeName.DarkPlus);
        var sql = options.GetScopeByLanguageId("sql");
        var theme = new Registry(options).GetTheme();

        var scopes = new HashSet<string>();
        AddScopes(options.GetGrammar(sql), scopes);
        Assert.True(scopes.Contains("string.regexp.sql"),
            "the walk over the grammar missed a scope known to be deep in it, so it is not reading all of it");

        var colours = new Dictionary<string, Color>();
        foreach (var scope in scopes)
        {
            var stack = new List<string> { sql };
            stack.AddRange(scope.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            // The first rule with a colour wins, as it does in the editor.
            var id = theme.Match(stack).Select(rule => rule.foreground).FirstOrDefault(found => found > 0);
            if (id > 0)
                colours[scope] = Color.Parse(theme.GetColor(id));
        }

        return colours;
    }

    private static void AddScopes(object? node, HashSet<string> scopes)
    {
        if (node is IDictionary<string, object> map)
        {
            foreach (var (key, value) in map)
            {
                if (key is "name" or "contentName" && value is string scope)
                    scopes.Add(scope);
                else
                    AddScopes(value, scopes);
            }
        }
        else if (node is IEnumerable<object> list)
        {
            foreach (var item in list)
                AddScopes(item, scopes);
        }
    }

    /// <summary>
    /// The selection of an editor keeps the syntax colours, and what the editor paints can be read
    /// on its fill, which shows on the editor's background.
    /// </summary>
    private static void AssertReadableWhenSelected(TextEditor editor)
    {
        var area = editor.TextArea;

        Assert.Null(area.SelectionForeground);
        var fill = Assert.IsAssignableFrom<ISolidColorBrush>(area.SelectionBrush);
        Assert.Equal(1.0, fill.Opacity);
        Assert.Equal(255, fill.Color.A);
        var background = Assert.IsAssignableFrom<ISolidColorBrush>(editor.Background).Color;

        Assert.True(Contrast(fill.Color, background) >= 1.5, "the selection is hard to see on the background");
        Assert.NotNull(area.SelectionBorder);

        var plain = Assert.IsAssignableFrom<ISolidColorBrush>(editor.Foreground).Color;
        var painted = PaintedWhenColoured(editor, plain);

        // The grammar colours these. A variable is painted as plain text.
        foreach (var token in new[] { "select", "count", "int", "last" })
            Assert.NotEqual(plain, ColourOf(painted, token));

        var hard = painted
            .Select(run => (What: run.Text.Trim(), run.Colour))
            .Concat(ColoursTheGrammarCanTake().Select(scope => (What: scope.Key, Colour: scope.Value)))
            .Where(run => Contrast(run.Colour, fill.Color) < 3.0)
            .Select(run => $"{run.What} {run.Colour} {Contrast(run.Colour, fill.Color):F2}")
            .ToList();
        Assert.True(hard.Count == 0, "hard to read when selected: " + string.Join("; ", hard));
    }

    [Fact]
    public void SelectedSyntaxColoursAreReadableAndTheSelectionShowsOnTheBackground()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            // Shorter than the sample: what is painted must not hang on the window's height.
            window.MinHeight = 0;
            window.Height = 150;
            session.QueryEditor.Document.Text = Sample;

            AssertReadableWhenSelected(session.QueryEditor);
            window.Close();
        });
    }

    [Fact]
    public void ASessionsSchemaTabIsReadableWhenSelected()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();

            session.AddSchemaTab("dbo.t", Sample, isSql: true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var strip = SessionHarness.Strip(session);
            AssertReadableWhenSelected((TextEditor)((TabItem)strip.SelectedItem!).Content!);
            window.Close();
        });
    }

    [Fact]
    public void APlansSchemaWindowIsReadableWhenSelected()
    {
        HeadlessUi.Run(() =>
        {
            var owner = new Window();
            var viewer = new PlanViewerControl();
            owner.Content = viewer;
            owner.Show();

            viewer.ShowSchemaResult("dbo.t", Sample);
            Dispatcher.UIThread.RunJobs();

            var schema = owner.OwnedWindows.Single();
            AssertReadableWhenSelected((TextEditor)schema.Content!);
            schema.Close();
            owner.Close();
        });
    }
}
