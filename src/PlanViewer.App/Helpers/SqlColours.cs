using System;
using AvaloniaEdit;
using AvaloniaEdit.TextMate;

namespace PlanViewer.App.Helpers;

/// <summary>Keeps the syntax colours of an editor whole when its size changes.</summary>
internal static class SqlColours
{
    /// <summary>
    /// The highlighter redraws only inside the lines that were visible at the last finished layout,
    /// so it drops colours that are ready while a layout is still building the lines that a taller
    /// editor brings into view, and those lines stay plain. This tokenizes the visible lines once
    /// more when the size has changed, which redraws them.
    /// </summary>
    /// <param name="editor">The editor to watch.</param>
    /// <param name="installation">The editor's installation now, or null while it has none.</param>
    internal static void KeepOnResize(TextEditor editor, Func<TextMate.Installation?> installation) =>
        editor.TextArea.TextView.SizeChanged += (_, _) =>
            installation()?.EditorModel?.InvalidateViewPortLines();
}
