using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The editor's zoom box. Its presets are font sizes, 13 being 100%, and Ctrl+wheel moves the font
/// one point at a time, so most sizes the wheel reaches are no preset.
/// </summary>
public class EditorZoomBoxTests
{
    [Fact]
    public void ASizeBetweenPresetsShowsItsOwnPercentageAndEveryPresetCanStillBePicked()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                var editor = session.FindControl<TextEditor>("QueryEditor")!;
                var box = session.FindControl<ComboBox>("ZoomBox")!;
                // An empty editor has the start panel over it, which takes the wheel.
                editor.Text = "select 1;";

                box.SelectedIndex = 5; // 200%
                Settle(window);
                Assert.Equal(26, editor.FontSize);
                var selectedColour = Colour(Shown(box));

                Wheel(window, editor, -1, notches: 4);

                Assert.Equal(22, editor.FontSize);
                Assert.Equal(-1, box.SelectedIndex);
                Assert.Equal("169%", Shown(box).Text);
                Assert.Equal(selectedColour, Colour(Shown(box)));

                // Down to a preset's own size: that preset is selected again.
                Wheel(window, editor, -1, notches: 2);
                Assert.Equal(20, editor.FontSize);
                Assert.Equal(4, box.SelectedIndex);
                Assert.Equal("150%", Shown(box).Text);

                // One notch off a preset, the preset next to it can be picked.
                Wheel(window, editor, 1, notches: 1);
                Assert.Equal("162%", Shown(box).Text);
                box.SelectedIndex = 4;
                Assert.Equal(20, editor.FontSize);
            }
            finally
            {
                ChromeTestCleanup.PutAway(window);
            }
        });
    }

    private static void Wheel(Window window, TextEditor editor, int direction, int notches)
    {
        var point = editor.TranslatePoint(new Point(40, 40), window)!.Value;
        for (var i = 0; i < notches; i++)
            window.MouseWheel(point, new Vector(0, direction), RawInputModifiers.Control);
        Settle(window);
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>The one text the closed box shows: its selected value, or what stands in for one.</summary>
    private static TextBlock Shown(ComboBox box) =>
        box.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text));

    /// <summary>The colour as drawn: a brush, a text or anything around it can be see-through.</summary>
    private static (Color Color, double Opacity) Colour(TextBlock text)
    {
        var brush = (ISolidColorBrush)text.Foreground!;
        return (brush.Color, text.GetSelfAndVisualAncestors().Aggregate(brush.Opacity, (o, v) => o * v.Opacity));
    }
}
