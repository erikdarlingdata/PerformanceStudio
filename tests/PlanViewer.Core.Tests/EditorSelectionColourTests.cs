using System;
using Avalonia.Media;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Selected keywords were blue on bright blue. The selection keeps the syntax colours, so its
/// fill has to leave each of them readable and still stand out from the editor's background.
/// </summary>
public class EditorSelectionColourTests
{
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

    [Fact]
    public void SelectedSyntaxColoursAreReadableAndTheSelectionShowsOnTheBackground()
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            var area = session.QueryEditor.TextArea;

            Assert.Null(area.SelectionForeground);
            var fill = Assert.IsAssignableFrom<ISolidColorBrush>(area.SelectionBrush);
            Assert.Equal(1.0, fill.Opacity);
            Assert.Equal(255, fill.Color.A);
            var background = Assert.IsAssignableFrom<ISolidColorBrush>(session.QueryEditor.Background).Color;

            Assert.True(Contrast(fill.Color, background) >= 1.5, "the selection is hard to see on the background");
            // DarkPlus: keyword, string, comment, number.
            foreach (var syntax in new[] { "#569CD6", "#CE9178", "#6A9955", "#B5CEA8" })
                Assert.True(Contrast(Color.Parse(syntax), fill.Color) >= 3.0, $"{syntax} is hard to read selected");
            Assert.NotNull(area.SelectionBorder);
            window.Close();
        });
    }
}
