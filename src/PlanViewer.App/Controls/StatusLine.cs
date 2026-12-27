using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using PlanViewer.App.Helpers;

namespace PlanViewer.App.Controls;

/// <summary>
/// A status message too wide for the place of the status, shown whole on a line of its own:
/// wrapped, selectable, five lines and then a scroll bar. The status keeps its text and is hidden
/// meanwhile, so that no cut copy stands beside the whole one. A message that fits stays where the
/// status is, and this takes no room.
/// </summary>
public sealed class StatusLine : Border
{
    private const int MaxLines = 5;

    private readonly SelectableTextBlock _text = new()
    {
        LineHeight = WholeLines.LineHeight,
        TextWrapping = TextWrapping.Wrap,
    };

    private readonly ScrollViewer _scroll;
    private TextBlock? _status;
    private Control? _slot;
    private Action? _leftWithFocus;

    public StatusLine()
    {
        IsVisible = false;
        // The status it takes over from is hidden, so a screen reader is told of the message here.
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        Padding = new Thickness(8, 4);
        BorderThickness = new Thickness(0, 1, 0, 0);
        this[!BackgroundProperty] = new DynamicResourceExtension("BackgroundDarkBrush");
        this[!BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        Child = _scroll = new ScrollViewer
        {
            MaxHeight = MaxLines * WholeLines.LineHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AllowAutoHide = false,
            Content = _text,
        };
    }

    /// <summary>
    /// The parts of a status, each a sentence, with a space between them. A part that stands alone
    /// is left as it was written.
    /// </summary>
    internal static string Sentences(IReadOnlyList<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(" ", parts.Select(Sentence));

    private static string Sentence(string part)
    {
        var said = part.TrimEnd();
        return said.EndsWith('.') || said.EndsWith('!') || said.EndsWith('?') || said.EndsWith('…')
            ? said
            : said + ".";
    }

    /// <summary>Watches a status, and takes over from it when its message does not fit.</summary>
    /// <param name="status">Where a message that fits is shown. Its text stays the message.</param>
    /// <param name="slot">What the status has for width, or null when its MaxWidth says.</param>
    /// <param name="leftWithFocus">Gives the focus somewhere, when this goes while it has it.</param>
    internal void Follow(TextBlock status, Control? slot, Action leftWithFocus)
    {
        _status = status;
        _slot = slot;
        _leftWithFocus = leftWithFocus;
        _text.FontSize = status.FontSize;
        _text[!TextBlock.ForegroundProperty] = status[!TextBlock.ForegroundProperty];

        status.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty)
                Place();
        };

        if (slot != null)
        {
            slot.SizeChanged += (_, e) =>
            {
                if (e.WidthChanged)
                    Place();
            };
        }

        Place();
    }

    private void Place()
    {
        var message = _status!.Text ?? "";
        var below = message.Length > 0 && !Fits(message);
        var held = !below && IsKeyboardFocusWithin;

        var shown = below ? message : "";
        if (_text.Text != shown)
        {
            _text.Text = shown;
            _scroll.Offset = default;
        }

        IsVisible = below;
        _status.IsVisible = !below;

        // Posted: this can run inside a layout pass, and what caused it may move the focus itself.
        if (held)
            Dispatcher.UIThread.Post(GiveFocusBack, DispatcherPriority.Loaded);
    }

    private void GiveFocusBack()
    {
        if (TopLevel.GetTopLevel(this) is Window window
            && !FocusReturn.DialogUp(window)
            && FocusReturn.IsNowhere(window))
            _leftWithFocus!();
    }

    private bool Fits(string message)
    {
        // A second line would make the row the status sits in grow.
        if (message.AsSpan().IndexOfAny('\r', '\n') >= 0)
            return false;

        var room = _slot?.Bounds.Width ?? _status!.MaxWidth;
        if (room <= 0)
            return true; // not laid out yet: the slot's first size asks again

        var measured = new FormattedText(message, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(_status!.FontFamily, _status.FontStyle, _status.FontWeight), _status.FontSize, null);
        return measured.Width <= room;
    }
}
