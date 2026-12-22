using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

/// <summary>
/// Where a "Node N" link points. Operator ids restart at 0 in every statement of a plan, so a
/// bare node number names a different operator in each statement and a link has to carry the
/// statement it was written for.
/// </summary>
/// <param name="StatementIndex">Zero-based position in <see cref="AnalysisResult.Statements"/>, which is the
/// plan's statements in <c>PlanStatements.EnumerateAll</c> order; <see cref="UnknownStatement"/> where the
/// text does not say, which the viewer takes to mean the statement on screen.</param>
/// <param name="NodeId">The operator id within that statement.</param>
internal readonly record struct AdviceNodeLink(int StatementIndex, int NodeId)
{
    public const int UnknownStatement = -1;
}

internal static partial class AdviceContentBuilder
{
    /// <summary>
    /// The click handler each wired block routes its link clicks through, held per block so a
    /// click can be driven without a pointer (<see cref="TryActivateNodeLink"/>).
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SelectableTextBlock, Action<int>> NodeClickCallbacks = new();

    /// <summary>The colour each link's text had before it was made a link.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Run, IBrush> PlainForegrounds = new();

    /// <summary>
    /// Turns every "Node N" link in the pane back into plain text, for when there is no plan left
    /// to go to. With the underline and the link colour gone, neither the pointer nor a click
    /// treats it as a link.
    /// </summary>
    internal static void RetireNodeLinks(Control panel)
    {
        foreach (var stb in panel.GetLogicalDescendants().OfType<SelectableTextBlock>())
        {
            if (!NodeClickCallbacks.Remove(stb) || stb.Inlines == null)
                continue;

            foreach (var run in stb.Inlines.OfType<Run>())
            {
                if (run.Foreground != LinkBrush || run.TextDecorations != Avalonia.Media.TextDecorations.Underline)
                    continue;

                // With no colour of its own to go back to, it takes the block's.
                if (PlainForegrounds.TryGetValue(run, out var plain))
                    run.Foreground = plain;
                else
                    run.ClearValue(TextElement.ForegroundProperty);
                run.TextDecorations = null;
            }

            stb.ClearValue(InputElement.CursorProperty);
        }
    }

    /// <summary>
    /// Replaces "Node N" text anywhere in the pane with clickable inline links, each carrying
    /// <paramref name="statementIndex"/> to <paramref name="onNodeClick"/>.
    ///
    /// <para>Over the logical tree, for the same reason <see cref="MakeTextBlocksHitTestable"/> is:
    /// a switch over container shapes only reaches the shapes someone remembered, and a card's
    /// header or a Border wrapping an Expander is invisible to it. Materialised first, because the
    /// plain-text branch rewrites the block it is standing on.</para>
    /// </summary>
    internal static void MakeNodeRefsClickable(Control panel, int statementIndex, Action<AdviceNodeLink> onLinkClick)
    {
        Action<int> onNodeClick = nodeId => onLinkClick(new AdviceNodeLink(statementIndex, nodeId));
        foreach (var stb in panel.GetLogicalDescendants().OfType<SelectableTextBlock>().ToList())
        {
            if (stb.Inlines?.Count > 0)
            {
                ProcessInlines(stb, onNodeClick);
            }
            else if (!string.IsNullOrEmpty(stb.Text) && NodeRefRegex.IsMatch(stb.Text))
            {
                var text = stb.Text;
                var fg = stb.Foreground;
                stb.Text = null;
                AddRunsWithNodeLinks(stb.Inlines!, text, fg, onNodeClick);
                WireNodeClickHandler(stb, onNodeClick);
            }
        }
    }

    /// <summary>
    /// Processes existing Inlines in a SelectableTextBlock, splitting any Run that
    /// contains "Node N" into segments with clickable links.
    /// </summary>
    private static void ProcessInlines(SelectableTextBlock stb, Action<int> onNodeClick)
    {
        var inlines = stb.Inlines!;
        var snapshot = inlines.ToList();
        var changed = false;

        foreach (var inline in snapshot)
        {
            if (inline is Run run && !string.IsNullOrEmpty(run.Text) && NodeRefRegex.IsMatch(run.Text))
            {
                changed = true;
                break;
            }
        }

        if (!changed) return;

        // Rebuild inlines
        var newInlines = new List<Avalonia.Controls.Documents.Inline>();
        foreach (var inline in snapshot)
        {
            if (inline is Run run && !string.IsNullOrEmpty(run.Text) && NodeRefRegex.IsMatch(run.Text))
            {
                var text = run.Text;
                int pos = 0;
                foreach (System.Text.RegularExpressions.Match m in NodeRefRegex.Matches(text))
                {
                    if (m.Index > pos)
                        newInlines.Add(new Run(text[pos..m.Index]) { Foreground = run.Foreground, FontWeight = run.FontWeight, FontSize = run.FontSize > 0 ? run.FontSize : double.NaN });

                    if (int.TryParse(m.Groups[1].Value, out var nodeId))
                    {
                        var linkRun = new Run(m.Value)
                        {
                            Foreground = LinkBrush,
                            TextDecorations = Avalonia.Media.TextDecorations.Underline,
                            FontWeight = run.FontWeight,
                            FontSize = run.FontSize > 0 ? run.FontSize : double.NaN
                        };
                        if (run.Foreground is { } plain)
                            PlainForegrounds.Add(linkRun, plain);
                        newInlines.Add(linkRun);
                    }
                    else
                    {
                        newInlines.Add(new Run(m.Value) { Foreground = run.Foreground, FontWeight = run.FontWeight });
                    }
                    pos = m.Index + m.Length;
                }
                if (pos < text.Length)
                    newInlines.Add(new Run(text[pos..]) { Foreground = run.Foreground, FontWeight = run.FontWeight, FontSize = run.FontSize > 0 ? run.FontSize : double.NaN });
            }
            else
            {
                newInlines.Add(inline);
            }
        }

        inlines.Clear();
        foreach (var ni in newInlines)
            inlines.Add(ni);

        // Wire up PointerPressed on the TextBlock to detect clicks on link runs
        WireNodeClickHandler(stb, onNodeClick);
    }

    /// <summary>
    /// Splits plain text into Runs, making "Node N" references clickable.
    /// </summary>
    private static void AddRunsWithNodeLinks(InlineCollection inlines, string text, IBrush? defaultFg, Action<int> onNodeClick)
    {
        int pos = 0;
        var stb = inlines.FirstOrDefault()?.Parent as SelectableTextBlock;
        foreach (System.Text.RegularExpressions.Match m in NodeRefRegex.Matches(text))
        {
            if (m.Index > pos)
                inlines.Add(new Run(text[pos..m.Index]) { Foreground = defaultFg });

            if (int.TryParse(m.Groups[1].Value, out _))
            {
                var linkRun = new Run(m.Value)
                {
                    Foreground = LinkBrush,
                    TextDecorations = Avalonia.Media.TextDecorations.Underline
                };
                if (defaultFg != null)
                    PlainForegrounds.Add(linkRun, defaultFg);
                inlines.Add(linkRun);
            }
            else
            {
                inlines.Add(new Run(m.Value) { Foreground = defaultFg });
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length)
            inlines.Add(new Run(text[pos..]) { Foreground = defaultFg });

        // Find the parent SelectableTextBlock to attach click handler
        // The inlines collection is owned by the SelectableTextBlock that called us
        // We need to wire it up after — caller should call WireNodeClickHandler separately
    }

    /// <summary>
    /// Attaches a PointerPressed handler to a SelectableTextBlock that detects clicks
    /// on underlined "Node N" text and invokes the callback.
    /// Uses Tunnel routing so the handler fires before SelectableTextBlock's
    /// built-in text selection consumes the event.
    /// </summary>
    private static void WireNodeClickHandler(SelectableTextBlock stb, Action<int> onNodeClick)
    {
        NodeClickCallbacks.AddOrUpdate(stb, onNodeClick);

        stb.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, (_, e) =>
        {
            var point = e.GetPosition(stb);
            var hit = stb.TextLayout.HitTestPoint(point);
            if (!hit.IsInside) return;

            if (NodeIdAtCharIndex(stb, hit.TextPosition) is not { } nodeId)
                return;

            e.Handled = true;

            // Clear any text selection and release pointer capture
            // to prevent SelectableTextBlock from starting a selection drag
            stb.SelectionStart = 0;
            stb.SelectionEnd = 0;
            e.Pointer.Capture(null);

            onNodeClick(nodeId);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Change cursor on hover over link runs
        stb.PointerMoved += (_, e) =>
        {
            // A retired block has no links, and keeps the cursor it would have had.
            if (!NodeClickCallbacks.TryGetValue(stb, out var _))
                return;

            var point = e.GetPosition(stb);
            var hit = stb.TextLayout.HitTestPoint(point);
            if (!hit.IsInside)
            {
                stb.Cursor = Avalonia.Input.Cursor.Default;
                return;
            }

            var run = RunAtCharIndex(stb, hit.TextPosition);
            stb.Cursor = run != null
                && run.TextDecorations == Avalonia.Media.TextDecorations.Underline
                && run.Foreground == LinkBrush
                ? HandCursor
                : Avalonia.Input.Cursor.Default;
        };
    }

    /// <summary>Whether <paramref name="point"/>, in the block's coordinates, is on a wired "Node N" link.</summary>
    private static bool IsOnNodeLink(SelectableTextBlock stb, Avalonia.Point point)
    {
        if (!NodeClickCallbacks.TryGetValue(stb, out _))
            return false;

        var hit = stb.TextLayout.HitTestPoint(point);
        return hit.IsInside && NodeIdAtCharIndex(stb, hit.TextPosition) != null;
    }

    /// <summary>The operator id of the "Node N" link at <paramref name="charIndex"/>, or null where there is none.</summary>
    private static int? NodeIdAtCharIndex(SelectableTextBlock stb, int charIndex)
    {
        var run = RunAtCharIndex(stb, charIndex);
        if (run?.Text == null
            || run.TextDecorations != Avalonia.Media.TextDecorations.Underline
            || run.Foreground != LinkBrush)
            return null;

        var m = NodeRefRegex.Match(run.Text);
        return m.Success && int.TryParse(m.Groups[1].Value, out var nodeId) ? nodeId : null;
    }

    /// <summary>
    /// Follows the "Node N" link at <paramref name="charIndex"/> in a wired block exactly as a click
    /// on it does, minus the pointer. Internal so a test can check which statement and operator a
    /// link hands over without placing a pointer at a laid-out coordinate.
    /// </summary>
    internal static bool TryActivateNodeLink(SelectableTextBlock stb, int charIndex)
    {
        if (!NodeClickCallbacks.TryGetValue(stb, out var onNodeClick)
            || NodeIdAtCharIndex(stb, charIndex) is not { } nodeId)
            return false;

        onNodeClick(nodeId);
        return true;
    }

    /// <summary>
    /// The <see cref="Run"/> covering <paramref name="charIndex"/> in the block's laid-out text, or
    /// null when the index falls outside every Run.
    ///
    /// <para>Walking Runs alone was correct while every block held one line. #503 merges a section's
    /// lines into a single block separated by LineBreaks, and a LineBreak takes up a position in the
    /// laid-out text while exposing no Text of its own — so skipping it slides every later Run's
    /// offset backwards, and a click on a "Node N" past the first line resolves to the wrong run or
    /// to none.</para>
    ///
    /// <para>Rather than assume what a non-Run inline contributes, each Run is located in the text
    /// the collection actually laid out, searching forward from the end of the previous one. That is
    /// exact for any interleaving — a LineBreak today, an InlineUIContainer tomorrow — where
    /// distributing the leftover characters evenly across non-Runs would only hold while they are all
    /// the same kind, and would go quietly wrong rather than loudly the day they are not. Scanning
    /// forward rather than from zero is also what keeps repeated text (two runs both reading
    /// "Node 4") landing on the right one.</para>
    ///
    /// <para>Internal so a test can check the offset math directly: driving it through a real click
    /// would mean placing a pointer at a laid-out coordinate, which tests the font more than the
    /// arithmetic that was wrong.</para>
    /// </summary>
    internal static Run? RunAtCharIndex(SelectableTextBlock stb, int charIndex)
    {
        var inlines = stb.Inlines;
        if (inlines == null)
            return null;

        var text = inlines.Text ?? "";
        var cursor = 0;

        foreach (var inline in inlines)
        {
            if (inline is not Run run || string.IsNullOrEmpty(run.Text))
                continue;

            var start = text.IndexOf(run.Text, cursor, StringComparison.Ordinal);
            if (start < 0)
                return null;

            var end = start + run.Text.Length;
            if (charIndex >= start && charIndex < end)
                return run;

            cursor = end;
        }

        return null;
    }
}
