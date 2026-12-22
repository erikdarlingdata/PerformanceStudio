using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.TextFormatting;

namespace PlanViewer.App.Controls;

/// <summary>
/// A wrapped text of at most so many lines, which ends in an ellipsis when it was cut.
/// TextBlock's own MaxLines does not mark every cut at a line break (one before a blank line shows
/// nothing), so the text is cut here, at the width it is measured for.
/// </summary>
internal sealed class PreviewTextBlock : TextBlock
{
    private readonly string _whole;
    private readonly int _lines;

    public PreviewTextBlock(string whole, int lines)
    {
        _whole = whole;
        _lines = lines;
        Text = whole;
        TextWrapping = Avalonia.Media.TextWrapping.Wrap;
    }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Fit(availableSize.Width - Padding.Left - Padding.Right);
        if (Text != shown)
            Text = shown;
        return base.MeasureOverride(availableSize);
    }

    private string Fit(double width)
    {
        int cut;
        using (var layout = Layout(_whole, width))
        {
            if (layout.TextLines.Count <= _lines)
                return _whole;
            cut = layout.TextLines[_lines].FirstTextSourceIndex;
        }

        // The ellipsis takes room too: take characters off until it is on the last line.
        for (; cut > 0; cut--)
        {
            if (char.IsHighSurrogate(_whole[cut - 1]))
                continue;

            var shown = _whole[..cut].TrimEnd() + "\u2026";
            using var layout = Layout(shown, width);
            if (layout.TextLines.Count <= _lines)
                return shown;
        }

        return "\u2026";
    }

    private TextLayout Layout(string text, double width) =>
        new(text, new Avalonia.Media.Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize, Foreground,
            textWrapping: Avalonia.Media.TextWrapping.Wrap, flowDirection: FlowDirection,
            maxWidth: Math.Max(0, width), lineHeight: LineHeight, letterSpacing: LetterSpacing,
            // One more than fits says that it was cut. A generated statement can have thousands.
            maxLines: _lines + 1);
}
