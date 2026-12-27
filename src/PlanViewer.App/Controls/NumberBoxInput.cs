using System;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace PlanViewer.App.Controls;

/// <summary>
/// What a number box holds while it is typed in and after it is left. The box itself parses on every
/// key, so without this a refused "1.5" would leave the 1 that stood before the separator.
/// </summary>
internal static class NumberBoxInput
{
    /// <summary>
    /// Hands <paramref name="apply"/> the number the box stands for, when that changes: what is
    /// typed, held to the maximum, or what the box had at focus while the text is empty, not a
    /// number or below the minimum. A number that Enter has shown or a spin has set counts as the one
    /// at focus from then on. Leaving the box, or Enter on such a text or one past the
    /// maximum (which then goes no further), shows that number, one below the minimum now the
    /// minimum, with the note if that is not what was typed or the box was emptied.
    /// <para>An <paramref name="optional"/> box may be left empty, and has no limit worth moving a
    /// number to: one outside its range is refused like a text that is no number.</para>
    /// Returns the note, which says <paramref name="says"/> or else the limits.
    /// </summary>
    public static TextBlock Watch(NumericUpDown box, Action<int>? apply, Action<string?>? noted = null,
        bool optional = false, string? says = null)
    {
        var note = new TextBlock
        {
            Text = says ?? string.Create(CultureInfo.CurrentCulture, $"Limit: {box.Minimum} to {box.Maximum}"),
            IsVisible = false,
            FontSize = 12,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var kept = box.Value;     // what the box had when it got the focus
        var applied = box.Value;  // what the setting has
        var refused = false;      // the typed text is not a number the box takes
        decimal? past = null;     // the limit that the typed number is past
        var windowLeft = false;   // the focus went with the window, to another one

        void Note(bool say)
        {
            note.IsVisible = say;
            noted?.Invoke(say ? note.Text : null);
        }

        void Keep() => kept = optional ? box.Value : box.Value ?? kept;

        void Apply(decimal? number)
        {
            if (number is not { } value || value == applied) return;
            applied = value;
            apply?.Invoke((int)value);
        }

        // Makes the box show the number it stands for, with the note if that is not what was typed.
        void Settle()
        {
            // A note that is up stays: the box is left after an Enter has shown the limit.
            // An emptied box takes its old number back, which the note explains as it does the others.
            var say = note.IsVisible || refused || past != null || (box.Value == null && !optional);
            var number = refused ? kept : past ?? box.Value ?? (optional ? null : kept);
            refused = false;
            past = null;
            kept = number;
            box.Value = number;
            box.Text = number?.ToString(box.FormatString, box.NumberFormat) ?? "";
            Note(say);
            Apply(number);
        }

        box.ValueChanged += (_, _) =>
        {
            // With the focus the text says what the number is, below. Without it the code set the
            // value (Revert, Clear filters), and the note is out of date.
            if (box.IsKeyboardFocusWithin) return;
            Note(false);
            Keep();
            Apply(kept);
        };
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == NumericUpDown.TextProperty && box.IsKeyboardFocusWithin)
            {
                var text = box.Text ?? "";
                // A double reads a number too long for the box's decimal, which is past a limit too.
                var isNumber = ((NumberBoxConverter)box.TextConverter!).TryRead(text, out var typed);
                past = !isNumber ? null
                    : typed > (double)box.Maximum ? box.Maximum
                    : typed < (double)box.Minimum ? box.Minimum
                    : null;
                if (optional && past != null)
                {
                    isNumber = false;
                    past = null;
                }
                refused = !isNumber && text.Length > 0;
                Note(refused || past == box.Maximum);
                // The value too, not only what is applied: F5 reads the box before it is left. The
                // text stays as it is being typed.
                if (refused || past != null)
                    box.Value = past == box.Maximum ? past : kept;
                Apply(!isNumber || past == box.Minimum ? kept : past ?? box.Value);
                return;
            }

            if (e.Property != InputElement.IsKeyboardFocusWithinProperty) return;

            if (box.IsKeyboardFocusWithin)
            {
                // It is about what was typed before. Back in the window, it has not been read yet.
                Note(windowLeft && note.IsVisible);
                windowLeft = false;
                Keep();
            }
            else
            {
                windowLeft = InInactiveWindow(box);
                Settle();
            }
        };
        // It bubbles from the spinner inside the box, which has changed the number by then.
        box.AddHandler(Spinner.SpinEvent, (_, _) =>
        {
            if (!refused && past == null) Keep();
        }, handledEventsToo: true);
        // Ahead of the box's own Enter and a window's default button.
        box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (!refused && past == null && (box.Value != null || optional))
            {
                Keep();
                return;
            }

            Settle();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        return note;
    }

    /// <summary>
    /// <see cref="Watch"/> with the note as the box's tooltip, opened while it has something to say,
    /// and a red border with it. For a box with no room beside it: a line under it would move what is
    /// below away from under the click that left the box.
    /// </summary>
    public static void WatchWithTip(NumericUpDown box, Action<int>? apply, bool optional = false, string? says = null)
    {
        ToolTip? tip = null;
        var note = Watch(box, apply, Show, optional, says);
        note.Margin = default;
        tip = new ToolTip { Content = note };
        ToolTip.SetPlacement(box, PlacementMode.Bottom);
        ToolTip.SetVerticalOffset(box, 2);

        // Every time, not only when the note changes: the click that leaves the box has just closed the
        // tooltip, and the number changes after it.
        void Show(string? said)
        {
            if (said == null)
            {
                TakeDownNote(box);
                return;
            }

            ToolTip.SetTip(box, tip);
            ToolTip.SetIsOpen(box, !InInactiveWindow(box)); // it would float over the other window
            AutomationProperties.SetHelpText(box, said);
            box.BorderBrush = (IBrush)box.FindResource("ErrorBrush")!;
        }

        // The tooltip floats over the window: a click anywhere, or leaving the window, takes it down.
        TopLevel? top = null;
        void Press(object? sender, PointerPressedEventArgs e) => ToolTip.SetIsOpen(box, false);
        void Deactivate(object? sender, EventArgs e) => ToolTip.SetIsOpen(box, false);

        box.AttachedToVisualTree += (_, _) =>
        {
            top = TopLevel.GetTopLevel(box);
            top?.AddHandler(InputElement.PointerPressedEvent, Press, RoutingStrategies.Tunnel, handledEventsToo: true);
            if (top is Window window) window.Deactivated += Deactivate;
        };
        box.DetachedFromVisualTree += (_, _) =>
        {
            ToolTip.SetIsOpen(box, false);
            top?.RemoveHandler(InputElement.PointerPressedEvent, Press);
            if (top is Window window) window.Deactivated -= Deactivate;
        };
    }

    private static bool InInactiveWindow(NumericUpDown box) =>
        TopLevel.GetTopLevel(box) is Window { IsActive: false };

    /// <summary>
    /// Takes down the note and the border of <see cref="WatchWithTip"/>. For code that sets the box to
    /// a value it can have already, which raises no ValueChanged.
    /// </summary>
    public static void TakeDownNote(NumericUpDown box)
    {
        ToolTip.SetTip(box, null);
        ToolTip.SetIsOpen(box, false);
        AutomationProperties.SetHelpText(box, null);
        box.ClearValue(NumericUpDown.BorderBrushProperty);
    }
}
