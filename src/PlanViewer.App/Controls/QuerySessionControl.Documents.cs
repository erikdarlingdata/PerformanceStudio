using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace PlanViewer.App.Controls;

/* The session's document strip — the plan, Query Store and schema tabs the session opens, said
   once — and the surface machine that decides whether the user is looking at one of them at all.

   A session shows exactly one surface: the Editor view, the Overview view, or a document. The rule
   that keeps the rest of the session simple is DESELECT-ON-LEAVE: a view never coexists with a
   selected document, so leaving the document surface deselects the strip. That one rule is what
   empties the host, detaches the document that was showing (which is what lets a History fetch
   cancel itself), leaves SelectedDocument naturally null on a view with nothing to gate it, and
   turns coming back to a document into an ordinary selection change from null rather than a
   re-click on something already selected.

   THIS FILE IS THE ONLY PLACE ALLOWED TO REACH INTO THE STRIP'S ITEMS OR ITS SELECTION, and the
   only place allowed to write the surface. Every other partial adds, removes, selects and
   enumerates through the members below. Wiring an event to the control is the one exemption, for
   the reason that leaves nothing to insulate: it keeps its name and its type. */
public partial class QuerySessionControl : UserControl
{
    /// <summary>
    /// What a session can be showing. The two views are not documents and never will be: the
    /// editor is permanent, and the Overview is a live look at the server rather than something
    /// the session opened and can close.
    /// </summary>
    internal enum SessionSurface { Editor, Overview, Documents }

    private SessionSurface _surface = SessionSurface.Editor;

    /// <summary>
    /// Which surface the session is showing. Internal so a test can ask what the user ended up
    /// looking at — a question the strip used to answer with an index and no longer can, because
    /// neither view is in it.
    /// </summary>
    internal SessionSurface SelectedView => _surface;

    /// <summary>
    /// Every document this session holds, in strip order.
    /// </summary>
    private IEnumerable<TabItem> DocumentTabs => SubTabControl.Items.OfType<TabItem>();

    /// <summary>
    /// Whether the session holds any document at all.
    /// </summary>
    private bool HasDocuments => SubTabControl.Items.Count > 0;

    /// <summary>
    /// The document the user is looking at, or null when that is one of the views. The strip is
    /// genuinely deselected on a view, so this needs no surface test of its own.
    /// </summary>
    private TabItem? SelectedDocument => SubTabControl.SelectedItem as TabItem;

    /// <summary>
    /// Whether the editor, rather than the Overview or a document, is what the session is showing.
    /// </summary>
    /// <remarks>
    /// Without a caller at the moment, deliberately: it used to be the selection handler's
    /// is-this-the-editor test, and arriving at the editor is now the thing that focuses it rather
    /// than something asked about afterwards. Kept because it is the name for a question the
    /// keyboard shortcuts are about to ask, and because the answer it gives — the surface, not an
    /// index into a strip the editor is no longer in — is the whole point of the split.
    /// </remarks>
    private bool IsEditorSelected => _surface == SessionSurface.Editor;

    /// <summary>
    /// Lets the strip show no selection at all. Called once, from the constructor.
    /// </summary>
    /// <remarks>
    /// <para>The default <c>SelectionMode</c> is <c>AlwaysSelected</c>, which silently coerces
    /// <c>SelectedItem = null</c> straight back to the tab that was selected: the deselect returns
    /// without complaining and the strip stays lit underneath the view. <c>Single</c> is the mode
    /// that lets a selection genuinely be nothing, and it changes nothing else — index and
    /// keyboard selection behave exactly as they did.</para>
    ///
    /// <para>Through the registry because there is no other door from here: the property field is
    /// protected and the CLR accessors are non-public, so it can be set neither as a XAML attribute
    /// nor by a Setter in a theme. This line is load-bearing and it is exactly the kind of
    /// unexplained default a later reader tidies away — without it the whole surface machine
    /// degrades to "a view with a document still selected behind it", quietly.</para>
    /// </remarks>
    private void MakeStripDeselectable()
    {
        var selectionMode = AvaloniaPropertyRegistry.Instance
            .FindRegistered(SubTabControl, "SelectionMode")!;
        SubTabControl.SetValue(selectionMode, SelectionMode.Single);
    }

    /// <summary>
    /// Puts a new document at the end of the strip. It does not select it, so every call site MUST
    /// pair this with <see cref="SelectDocument"/>.
    /// </summary>
    /// <remarks>
    /// <para>That pairing is a requirement, not a habit. It used to hold incidentally: the editor
    /// sat in the strip and something was always selected, so an add that forgot to select left
    /// the user on whatever they were already looking at — not what they asked for, but a real
    /// thing on screen. Under a deselectable strip it holds structurally instead. Nothing
    /// auto-selects, ever, including an add made while the strip has no selection at all.</para>
    ///
    /// <para>The cost of forgetting flipped with it. An unpaired add is now a silent no-op: the
    /// header appears in the strip, the surface does not move, and nothing presents what was just
    /// added. No exception, nothing on screen to say which half is missing, and a strip that looks
    /// exactly as though it worked. This is where the author of the next add site will look, which
    /// is why the requirement is written here rather than in the file's header.</para>
    /// </remarks>
    private void AddDocument(TabItem tab)
    {
        if (GetSubTabHeaderText(tab) is { } headerText)
            Helpers.TabNames.Follow(tab, headerText);
        SubTabControl.Items.Add(tab);
    }

    /// <summary>
    /// Takes a document out of the strip, and lands the user somewhere real if it was the one they
    /// were looking at.
    /// </summary>
    /// <remarks>
    /// <para>Removing the selected document clears the selection outright, even when other
    /// documents remain — it does not move along to a neighbour. So there are two rules, not one,
    /// and both run after <c>Items.Remove</c> has returned, which is where the selection change
    /// has already completed.</para>
    ///
    /// <para>Both are gated on the user actually being ON the document surface. Closing a document
    /// from a view — the tab strip is visible from every surface, and its close buttons work from
    /// all of them — must leave the user exactly where they were.</para>
    /// </remarks>
    private void RemoveDocument(TabItem tab)
    {
        var index = SubTabControl.Items.IndexOf(tab);

        /* Already gone, and nothing to land anywhere: closing a loading tab cancels its run, and
           the run's own cancelled continuation removes its tab as well, so the second removal
           arrives for a tab the first one took out. Without this it would run the landing rules
           below for a removal that changed nothing. */
        if (index < 0)
            return;

        // The header (its close button) and the content both go.
        RefocusAfter(tab.IsKeyboardFocusWithin
            || (tab.Content as InputElement)?.IsKeyboardFocusWithin == true);

        SubTabControl.Items.Remove(tab);

        if (_surface != SessionSurface.Documents)
            return;

        if (!HasDocuments)
        {
            SelectEditor();
            return;
        }

        if (SubTabControl.SelectedItem == null)
        {
            // Whatever took its place in the strip, or the last document if it was the last.
            var neighbour = index >= 0 && index < SubTabControl.Items.Count
                ? index
                : SubTabControl.Items.Count - 1;
            if (SubTabControl.Items[neighbour] is TabItem next)
                SelectDocument(next);
        }
    }

    /// <summary>Brings a document to the front.</summary>
    private void SelectDocument(TabItem tab)
    {
        // What has the focus may go out of view with this: a Query Store grid, say (#944).
        var held = IsKeyboardFocusWithin;
        SetSurface(SessionSurface.Documents);
        SubTabControl.SelectedItem = tab;
        RefocusAfter(held);
    }

    /// <summary>Goes to the editor view, and deselects the strip behind it.</summary>
    private void SelectEditor()
    {
        SetSurface(SessionSurface.Editor);
        SubTabControl.SelectedItem = null;
    }

    /// <summary>Goes to the Overview view, and deselects the strip behind it.</summary>
    private void SelectOverview()
    {
        var held = IsKeyboardFocusWithin;
        SetSurface(SessionSurface.Overview);
        SubTabControl.SelectedItem = null;
        RefocusAfter(held);
    }

    /// <summary>
    /// The one place the surface changes: shows the new one and empties the status strip, but only
    /// when the surface actually moved.
    /// </summary>
    /// <remarks>
    /// <para>Only on an actual move, because several callers set a status one line after asking for
    /// a surface, and a clear that fired unconditionally would wipe the message they just wrote.
    /// For the same reason the flip must never be hung off a tab's content changing: filling in a
    /// document that is already showing is not a change of surface, and treating it as one erases
    /// the message the caller set immediately before filling it.</para>
    ///
    /// <para>Synchronously, because those callers depend on the clear having already happened by
    /// the time they write. A dispatcher-posted flip arrives after them and takes the message with
    /// it.</para>
    /// </remarks>
    private void SetSurface(SessionSurface surface)
    {
        if (_surface == surface)
            return;

        _surface = surface;
        ApplySurface();

        /* The strip sits above the surfaces and says nothing about which one it is talking about,
           so a message that outlives its surface reads as a complaint about the one the user moved
           to. Whatever it was saying was about the one they just left. */
        ClearStatus();

        /* Arriving at the editor is what puts the caret back in it. This used to hang off the tab
           strip's selection, which is no longer where the editor lives. */
        if (surface == SessionSurface.Editor)
            FocusEditor();
    }
}
