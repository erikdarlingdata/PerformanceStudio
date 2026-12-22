using System;
using System.Collections.Generic;
using AvaloniaEdit.Document;

namespace PlanViewer.App.Services;

/// <summary>
/// What the text is inside of at the start of a line, for one document, without scanning from the
/// top each time. It keeps scan states at line starts it has been asked about, so a new answer
/// scans only the text since the nearest earlier one. A change to the document drops the states
/// after the change. Used on the UI thread only.
/// </summary>
internal sealed class SqlLineStartContextCache
{
    /// <summary>The longest stretch of text read and scanned at once: a 64 KB string, under the large object heap threshold.</summary>
    internal const int ChunkLength = 32768;

    private readonly List<int> _offsets = new();
    private readonly List<SqlScanState> _states = new();

    private TextDocument? _document;
    private ITextSourceVersion? _version;

    /// <summary>How many characters have been scanned since the cache was made.</summary>
    internal long CharactersScanned { get; private set; }

    /// <summary>What the text is inside of at <paramref name="lineStartOffset"/>, which must be the start of a line.</summary>
    public SqlCaretContext ContextAtLineStart(TextDocument document, int lineStartOffset) =>
        StateAtLineStart(document, lineStartOffset).Mode;

    /// <summary>The scan state at <paramref name="lineStartOffset"/>, which must be the start of a line.</summary>
    public SqlScanState StateAtLineStart(TextDocument document, int lineStartOffset)
    {
        Refresh(document);

        // The nearest checkpoint at or before the offset; none means the top of the text.
        var index = _offsets.BinarySearch(lineStartOffset);
        if (index >= 0) return _states[index];

        var next = ~index;
        var from = next == 0 ? 0 : _offsets[next - 1];
        var state = next == 0 ? SqlScanState.Start : _states[next - 1];

        // Walk the gap in chunks that end at line starts, and keep a checkpoint at each end: a long
        // gap is never read at once, and the next answer inside it starts from one of them.
        var at = next;
        while (from < lineStartOffset)
        {
            var stop = lineStartOffset;
            if (lineStartOffset - from > ChunkLength)
            {
                var line = document.GetLineByOffset(from + ChunkLength);
                stop = Math.Min(lineStartOffset, line.Offset > from ? line.Offset : line.Offset + line.TotalLength);
            }

            state = SqlEditorText.Scan(state, document.GetText(from, stop - from));
            CharactersScanned += stop - from;
            _offsets.Insert(at, stop);
            _states.Insert(at, state);
            at++;
            from = stop;
        }

        return state;
    }

    /// <summary>Drops the checkpoints the changes since the last call made wrong, and notes the document's version.</summary>
    private void Refresh(TextDocument document)
    {
        var version = document.Version;

        if (!ReferenceEquals(document, _document) || _version is null || version is null
            || !_version.BelongsToSameDocumentAs(version) || _version.CompareAge(version) > 0)
        {
            _offsets.Clear();
            _states.Clear();
        }
        else if (_version.CompareAge(version) < 0)
        {
            // A checkpoint is the state before its offset, so a change at that very offset leaves
            // it right: only the checkpoints after the earliest change are dropped.
            var earliest = int.MaxValue;
            foreach (var change in _version.GetChangesTo(version))
                earliest = Math.Min(earliest, change.Offset);

            var keep = _offsets.BinarySearch(earliest);
            keep = keep >= 0 ? keep + 1 : ~keep;
            _offsets.RemoveRange(keep, _offsets.Count - keep);
            _states.RemoveRange(keep, _states.Count - keep);
        }

        _document = document;
        _version = version;
    }
}
