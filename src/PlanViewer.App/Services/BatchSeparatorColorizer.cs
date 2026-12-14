using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace PlanViewer.App.Services;

/// <summary>
/// Colours the GO on a batch-separator line as a keyword. The editor's TextMate SQL grammar has
/// no rule for GO, because GO is a client-tool command and not T-SQL, so it would otherwise stay
/// plain text beside the keywords around it. Added after the TextMate transformer so its colour
/// is the last word on those characters.
/// </summary>
public sealed class BatchSeparatorColorizer : DocumentColorizingTransformer
{
    // The blue the Dark+ theme gives SQL keywords such as SELECT and FROM.
    internal static readonly IBrush KeywordBrush = new SolidColorBrush(Color.FromRgb(0x56, 0x9C, 0xD6));

    /// <summary>What each line starts inside of, kept between redraws so a redraw does not rescan the script from the top.</summary>
    internal SqlLineStartContextCache LineStartContexts { get; } = new();

    protected override void ColorizeLine(DocumentLine line)
    {
        if (line.Length < 2) return;

        var document = CurrentContext.Document;
        var text = document.GetText(line);
        if (!SqlEditorText.TryFindBatchSeparator(text, out var start, out var length)) return;

        // A GO line inside a block comment or a string is text, not a separator.
        if (LineStartContexts.ContextAtLineStart(document, line.Offset) != SqlCaretContext.Code) return;

        ChangeLinePart(line.Offset + start, line.Offset + start + length,
            element => element.TextRunProperties.SetForegroundBrush(KeywordBrush));
    }
}
