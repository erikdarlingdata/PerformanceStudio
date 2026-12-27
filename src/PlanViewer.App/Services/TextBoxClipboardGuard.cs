using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PlanViewer.App.Services;

/// <summary>
/// App-wide interception of TextBox and SelectableTextBlock clipboard operations.
/// Avalonia's built-in
/// TextBox.Copy()/Cut() are async void with an unguarded clipboard await, and
/// Paste() catches only TimeoutException, so a locked Windows clipboard
/// (CLIPBRD_E_CANT_OPEN) crashes the app (issue #415). TextBox raises these
/// routed events before touching the clipboard and skips its internal path when
/// they are handled, so one class handler per event covers every TextBox in the
/// app, including ones created later.
/// </summary>
internal static class TextBoxClipboardGuard
{
    private static bool _registered;

    public static void Register()
    {
        // Once per process. The real app calls this once at startup anyway, but the test
        // harness (#451) boots a fresh App per test dispatch, and class handlers live on the
        // static routed events — not the Application — so each boot was stacking another set
        // of handlers onto every TextBox in the test host. The guard stays registered for
        // any test that exercises clipboard behavior; it just stops accumulating.
        if (_registered)
            return;
        _registered = true;

        TextBox.CopyingToClipboardEvent.AddClassHandler<TextBox>(OnCopying);
        TextBox.CuttingToClipboardEvent.AddClassHandler<TextBox>(OnCutting);
        TextBox.PastingFromClipboardEvent.AddClassHandler<TextBox>(OnPasting);

        // SelectableTextBlock registers its own CopyingToClipboard routed event rather than
        // sharing TextBox's (the two event objects are not reference-equal), so the handlers
        // above never fire for it — and its built-in Copy() is the same async void over an
        // unguarded SetTextAsync that #415 was about. It is read-only, so copy is the only
        // clipboard operation it has.
        SelectableTextBlock.CopyingToClipboardEvent.AddClassHandler<SelectableTextBlock>(OnSelectableCopying);
    }

    // CanCopy/CanCut/CanPaste mirror the built-in gates (password box, read-only,
    // empty selection); when they are false the built-in path is a no-op that never
    // touches the clipboard, so leaving the event unhandled there is safe.

    private static void OnCopying(TextBox textBox, RoutedEventArgs e)
    {
        if (!textBox.CanCopy)
            return;

        e.Handled = true;
        _ = ClipboardHelper.TrySetTextAsync(textBox, textBox.SelectedText);
    }

    private static void OnSelectableCopying(SelectableTextBlock block, RoutedEventArgs e)
    {
        if (!block.CanCopy)
            return;

        e.Handled = true;
        _ = ClipboardHelper.TrySetTextAsync(block, block.SelectedText);
    }

    private static async void OnCutting(TextBox textBox, RoutedEventArgs e)
    {
        if (!textBox.CanCut)
            return;

        e.Handled = true;
        await CutAsync(textBox, ClipboardHelper.TrySetTextAsync);
    }

    private static async void OnPasting(TextBox textBox, RoutedEventArgs e)
    {
        if (!textBox.CanPaste)
            return;

        e.Handled = true;
        await PasteAsync(textBox, ClipboardHelper.TryGetTextAsync);
    }

    /* A busy clipboard can keep either of these waiting for a while, and the box stays live. Both
       change it only when its text and selection are still the ones the command was given on. A paste
       at a caret overwrites nothing, so it goes in wherever the caret is by then. */

    private static (string? Text, int Start, int End) StateOf(TextBox textBox) =>
        (textBox.Text, textBox.SelectionStart, textBox.SelectionEnd);

    /// <summary>Handling the event suppresses the built-in DeleteSelection, so the selection is
    /// cleared here, and only once its text has reached the clipboard.</summary>
    internal static async Task CutAsync(TextBox textBox, Func<Visual, string, Task<bool>> write)
    {
        var before = StateOf(textBox);
        if (await write(textBox, textBox.SelectedText) && StateOf(textBox) == before)
            textBox.SelectedText = "";
    }

    internal static async Task PasteAsync(TextBox textBox, Func<Visual, Task<string?>> read)
    {
        var before = StateOf(textBox);
        var text = await read(textBox);
        var atCaret = before.Start == before.End && textBox.SelectionStart == textBox.SelectionEnd;
        if (string.IsNullOrEmpty(text) || (!atCaret && StateOf(textBox) != before))
            return;

        if (!textBox.AcceptsReturn)
            text = text.Replace("\r", "").Replace("\n", "");

        textBox.SelectedText = text;
    }
}
