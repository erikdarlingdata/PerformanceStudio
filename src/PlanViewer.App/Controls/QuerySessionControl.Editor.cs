using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.TextMate;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using TextMateSharp.Grammars;

namespace PlanViewer.App.Controls;

public partial class QuerySessionControl : UserControl
{
    // GO is a client-tool command the TextMate SQL grammar knows nothing about.
    private readonly BatchSeparatorColorizer _batchSeparatorColorizer = new();

    private void SetupSyntaxHighlighting()
    {
        var registryOptions = new RegistryOptions(ThemeName.DarkPlus);
        _textMateInstallation = QueryEditor.InstallTextMate(registryOptions);
        _textMateInstallation.SetGrammar(registryOptions.GetScopeByLanguageId("sql"));

        // Last in the list, so the GO colour lands on top of whatever TextMate gave those
        // characters. TextMate is re-installed on every tab switch, so take it out first.
        var transformers = QueryEditor.TextArea.TextView.LineTransformers;
        transformers.Remove(_batchSeparatorColorizer);
        transformers.Add(_batchSeparatorColorizer);
    }

    /// <summary>
    /// Colours the whole document again from its first line. After Format replaced all the text,
    /// the last line of the new text stayed comment green when the old text had held a block
    /// comment: the highlighter kept a line state from the text that was gone. A new installation
    /// starts with no line states. Does nothing while the control has no installation (detached).
    /// </summary>
    private void RefreshSyntaxHighlighting()
    {
        if (_textMateInstallation == null)
            return;

        _textMateInstallation.Dispose();
        SetupSyntaxHighlighting();
    }

    private bool _recolourPosted;

    /// <summary>
    /// The highlighter redraws only inside the lines that were visible at the last finished layout,
    /// so it drops colours that are ready while the layout is still building the lines of a paste.
    /// After an edit that brings in several lines, this tokenizes the visible ones once more, after
    /// the layout, which redraws them.
    /// </summary>
    private void OnEditorDocumentChanged(object? sender, DocumentChangeEventArgs e)
    {
        if (_recolourPosted || !BringsInLines(e.InsertedText.Text)) return;

        _recolourPosted = true;
        // Background runs after the layout pass, so the visible lines are the new ones by then.
        Dispatcher.UIThread.Post(() =>
        {
            _recolourPosted = false;
            _textMateInstallation?.EditorModel.InvalidateViewPortLines();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Whether the inserted text holds two line breaks, or one with text around it. A lone carriage
    /// return is a line break too. Enter, with whatever indentation comes with it, does not count.
    /// </summary>
    private static bool BringsInLines(string inserted)
    {
        var text = inserted.ReplaceLineEndings("\n");
        var first = text.IndexOf('\n');
        if (first < 0) return false;

        return text.IndexOf('\n', first + 1) >= 0 || !string.IsNullOrWhiteSpace(text);
    }

    /// <summary>How the editor's Cut and Copy write to the clipboard. A test replaces it to make it wait.</summary>
    internal Func<Avalonia.Visual, string, Task<bool>> WriteClipboard { get; set; } = ClipboardHelper.TrySetTextAsync;

    /// <summary>How the editor's Paste reads the clipboard. A test replaces it to make it wait.</summary>
    internal Func<Avalonia.Visual, Task<string?>> ReadClipboard { get; set; } = ClipboardHelper.TryGetTextAsync;

    /// <summary>
    /// Remembers the editor's text, selection and caret. The result says whether all three are still
    /// the same: a busy clipboard can make Cut and Paste wait while the editor stays live.
    /// </summary>
    private Func<bool> WatchEditor()
    {
        var version = QueryEditor.Document.Version;
        var selection = QueryEditor.TextArea.Selection;
        var caret = QueryEditor.CaretOffset;
        return () => ReferenceEquals(QueryEditor.Document.Version, version)
            && QueryEditor.TextArea.Selection.Equals(selection)
            && QueryEditor.CaretOffset == caret;
    }

    /// <summary>Copies the selection, or the caret's whole line when there is none.</summary>
    private async Task CopyInEditorAsync()
    {
        var area = QueryEditor.TextArea;
        var document = QueryEditor.Document;
        var line = document.GetLineByNumber(area.Caret.Line);
        var text = area.Selection.IsEmpty
            ? document.GetText(line.Offset, line.TotalLength)
            : area.Selection.GetText();
        if (!string.IsNullOrEmpty(text))
            await WriteClipboard(this, TextUtilities.NormalizeNewLines(text, Environment.NewLine));
    }

    /// <summary>
    /// Cuts the selection, or the caret's whole line when there is none. The text goes only once it
    /// has reached the clipboard: a failed copy must not destroy it.
    /// </summary>
    private async Task CutInEditorAsync()
    {
        var area = QueryEditor.TextArea;
        var document = QueryEditor.Document;
        var selection = area.Selection;
        var line = document.GetLineByNumber(area.Caret.Line);
        var (lineStart, lineLength) = (line.Offset, line.TotalLength);

        var text = selection.IsEmpty ? document.GetText(lineStart, lineLength) : selection.GetText();
        if (string.IsNullOrEmpty(text)) return;

        var unchanged = WatchEditor();
        if (!await WriteClipboard(this, TextUtilities.NormalizeNewLines(text, Environment.NewLine)) || !unchanged())
            return;

        if (selection.IsEmpty)
            document.Remove(lineStart, lineLength);
        else
            selection.ReplaceSelectionWithText("");
        area.Caret.BringCaretToView();
    }

    /// <summary>
    /// Pastes over the selection the command was given on, if it is still there. A paste at a caret
    /// overwrites nothing, so it goes in wherever the caret is once the clipboard has answered.
    /// </summary>
    private async Task PasteInEditorAsync()
    {
        var area = QueryEditor.TextArea;
        var atCaret = area.Selection.IsEmpty;
        var unchanged = WatchEditor();

        var text = await ReadClipboard(this);
        if (string.IsNullOrEmpty(text) || !(atCaret ? area.Selection.IsEmpty : unchanged())) return;

        var newLine = TextUtilities.GetNewLineFromDocument(QueryEditor.Document, area.Caret.Line);
        area.Selection.ReplaceSelectionWithText(TextUtilities.NormalizeNewLines(text, newLine));
        area.Caret.BringCaretToView();
    }

    /// <summary>
    /// The Cut, Copy and Paste keys, ahead of the editor's own handling, which removes the text without
    /// waiting for the clipboard and has no Ctrl+Insert. Not for the find box, which is inside the editor too.
    /// </summary>
    private void OnEditorClipboardKeyPreview(object? sender, KeyEventArgs e)
    {
        if (!ReferenceEquals(e.Source, QueryEditor.TextArea)
            || this.GetPlatformSettings()?.HotkeyConfiguration is not { } keys)
            return;

        // Avalonia's list of Cut keys has no Shift+Delete, though its Paste keys have Shift+Insert.
        if (keys.Cut.Any(k => k.Matches(e)) || e is { Key: Key.Delete, KeyModifiers: KeyModifiers.Shift })
            _ = CutInEditorAsync();
        else if (keys.Copy.Any(k => k.Matches(e)))
            _ = CopyInEditorAsync();
        else if (keys.Paste.Any(k => k.Matches(e)))
            _ = PasteInEditorAsync();
        else
            return;

        e.Handled = true;
    }

    private void SetupEditorContextMenu()
    {
        var cutItem = new MenuItem { Header = "Cut" };
        cutItem.Click += async (_, _) =>
        {
            if (!QueryEditor.TextArea.Selection.IsEmpty)
                await CutInEditorAsync();
        };

        var copyItem = new MenuItem { Header = "Copy" };
        copyItem.Click += async (_, _) =>
        {
            if (!QueryEditor.TextArea.Selection.IsEmpty)
                await CopyInEditorAsync();
        };

        var pasteItem = new MenuItem { Header = "Paste" };
        pasteItem.Click += async (_, _) => await PasteInEditorAsync();

        var selectAllItem = new MenuItem { Header = "Select All" };
        selectAllItem.Click += (_, _) =>
        {
            QueryEditor.SelectAll();
        };

        _executeFromCursorItem = new MenuItem { Header = ExecuteFromCursorText };
        _executeFromCursorItem.Click += async (_, _) =>
        {
            var text = GetTextFromCursor();
            if (!string.IsNullOrWhiteSpace(text))
                await CaptureAndShowPlan(estimated: false, queryTextOverride: text);
        };

        _executeCurrentBatchItem = new MenuItem { Header = ExecuteCurrentBatchText };
        _executeCurrentBatchItem.Click += async (_, _) =>
        {
            var text = GetCurrentBatch();
            if (!string.IsNullOrWhiteSpace(text))
                await CaptureAndShowPlan(estimated: false, queryTextOverride: text);
            else
                SetStatus("There is no batch to run at the cursor");
        };

        // Schema lookup items
        _schemaSeparator = new Separator();

        _showIndexesItem = new MenuItem { Header = "Show Indexes" };
        _showIndexesItem.Click += async (_, _) => await ShowSchemaInfoAsync(SchemaInfoKind.Indexes);

        _showTableDefItem = new MenuItem { Header = "Show Table Definition" };
        _showTableDefItem.Click += async (_, _) => await ShowSchemaInfoAsync(SchemaInfoKind.TableDefinition);

        _showObjectDefItem = new MenuItem { Header = "Show Object Definition" };
        _showObjectDefItem.Click += async (_, _) => await ShowSchemaInfoAsync(SchemaInfoKind.ObjectDefinition);

        _lookupRefusedItem = new MenuItem { Header = LookupRefusedText, IsEnabled = false };

        // A greyed lookup says why on hover
        foreach (var item in new MenuItem[] { _showIndexesItem, _showTableDefItem, _showObjectDefItem })
            ToolTip.SetShowOnDisabled(item, true);

        var contextMenu = new ContextMenu
        {
            Items =
            {
                cutItem, copyItem, pasteItem,
                new Separator(), selectAllItem,
                new Separator(), _executeFromCursorItem, _executeCurrentBatchItem,
                _schemaSeparator,
                _showIndexesItem, _showTableDefItem, _showObjectDefItem, _lookupRefusedItem
            }
        };

        contextMenu.Opening += OnContextMenuOpening;
        QueryEditor.TextArea.ContextMenu = contextMenu;

        // Move caret to right-click position so schema lookup resolves the clicked object
        QueryEditor.TextArea.PointerPressed += OnEditorPointerPressed;
    }

    private void OnEditorPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(QueryEditor.TextArea).Properties.IsRightButtonPressed)
            return;

        var pos = QueryEditor.GetPositionFromPoint(e.GetPosition(QueryEditor));
        if (pos == null) return;

        QueryEditor.TextArea.Caret.Position = pos.Value;
    }

    internal const string LookupRefusedText =
        "Script too long or nested for object lookup. Copy one statement to a new tab.";

    private const string ExecuteFromCursorText = "Execute from Cursor";
    private const string ExecuteCurrentBatchText = "Execute Current Batch";
    private MenuItem? _executeFromCursorItem;
    private MenuItem? _executeCurrentBatchItem;

    /// <summary>
    /// Names the database the two Execute items run in when the lookups below them read another one.
    /// Both start in the toolbar's database, and only a USE in the text they send moves them.
    /// Names that differ only in case count as two, as they are on a case-sensitive server.
    /// </summary>
    private void NameTheDatabaseOfExecute(string sqlText, int offset, bool followUse, string? lookupDatabase)
    {
        // No lookup to differ from, so the script is not read for a USE.
        if (string.IsNullOrEmpty(lookupDatabase))
        {
            _executeFromCursorItem!.Header = ExecuteFromCursorText;
            _executeCurrentBatchItem!.Header = ExecuteCurrentBatchText;
            return;
        }

        string Named(string text, string? database) =>
            string.IsNullOrEmpty(database) || database == lookupDatabase
                ? text
                : $"{text} in {SchemaQueryService.QuoteName(database).Replace("_", "__")}";

        var batchStart = SqlBatchSplitter.GoLines(sqlText).LastOrDefault(go => go.End < offset).End;
        var used = followUse
            ? SqlBatchSplitter.DatabaseInUseAt(sqlText[batchStart..], offset - batchStart)
            : null;
        _executeFromCursorItem!.Header = Named(ExecuteFromCursorText, _selectedDatabase);
        _executeCurrentBatchItem!.Header = Named(ExecuteCurrentBatchText, used ?? _selectedDatabase);
    }

    private void OnContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Resolve what object is under the cursor
        var sqlText = QueryEditor.Text;
        var offset = QueryEditor.CaretOffset;
        var followUse = !AzureSql.IsAzureSqlDatabase(_serverMetadata?.EngineEdition, _serverConnection?.ServerName);
        _contextMenuObject = SqlObjectResolver.Resolve(sqlText, offset, out var refused, followUse: followUse);

        var hasConnection = _connectionString != null;
        var hasObject = _contextMenuObject != null && hasConnection;

        _lookupRefusedItem!.IsVisible = refused && hasConnection;
        _schemaSeparator!.IsVisible = hasObject || _lookupRefusedItem.IsVisible;
        _showIndexesItem!.IsVisible = hasObject && _contextMenuObject!.Kind is SqlObjectKind.Table or SqlObjectKind.Unknown;
        _showTableDefItem!.IsVisible = hasObject && _contextMenuObject!.Kind is SqlObjectKind.Table or SqlObjectKind.Unknown;
        _showObjectDefItem!.IsVisible = hasObject && _contextMenuObject!.Kind is SqlObjectKind.Function or SqlObjectKind.Procedure;

        NameTheDatabaseOfExecute(sqlText, offset, followUse,
            hasObject && !_contextMenuObject!.IsLinkedServerObject ? _contextMenuObject.DatabaseName : null);

        // Update headers to show the object name
        if (hasObject)
        {
            // A header takes an underscore as an access key, so each one is doubled
            var name = _contextMenuObject!.FullName.Replace("_", "__");
            _showIndexesItem.Header = $"Show Indexes for {name}";
            _showTableDefItem.Header = $"Show Table Definition for {name}";
            _showObjectDefItem.Header = $"Show Object Definition for {name}";

            /* A four-part name is on a linked server. The lookups run on this connection, where
               its database part would name a local database, so they are off for it. */
            var onLinkedServer = _contextMenuObject.IsLinkedServerObject;
            var tip = onLinkedServer ? SchemaQueryService.LinkedServerLookupMessage : null;
            foreach (var item in new MenuItem[] { _showIndexesItem, _showTableDefItem, _showObjectDefItem })
            {
                item.IsEnabled = !onLinkedServer;
                ToolTip.SetTip(item, tip);
            }
        }
    }

    /// <summary>
    /// Whether "Open in Query Editor" has to stop and ask before pasting over the editor.
    ///
    /// <para>Only typed-but-unsaved work earns a prompt: a clean editor is already on disk
    /// (or empty), and a dirty-but-empty one is a buffer the user deleted everything out of —
    /// replacing nothing loses nothing, so both stay as frictionless as they always were.
    /// Split out pure so the decision is testable without a dialog to click, the same trade
    /// CollectOpenTabEntries made for the session-restore list.</para>
    /// </summary>
    internal static bool ReplaceNeedsConfirmation(bool isDirty, string? currentText) =>
        isDirty && !string.IsNullOrEmpty(currentText);

    /* The prompt below puts an await between the dirty check and the replacement, so without
       a latch two back-to-back "Open in Query Editor" clicks would each read the same dirty
       state and stack two Replace prompts — the same reentrancy class the About window's
       update link had. Not data loss (the assignment stays gated on an explicit Replace
       either way), just two dialogs racing; first click wins, the second is a no-op. */
    private bool _replacePromptInFlight;

    /// <summary>
    /// Puts a statement from a plan into the query editor. Internal (like the MainWindow
    /// Click handlers) so tests can drive it without a plan viewer to click through.
    /// </summary>
    internal async void OnOpenInEditorRequested(object? sender, string queryText)
    {
        if (_replacePromptInFlight)
            return;

        /* With a file behind the editor, the statement gets a session of its own. Put in this one it
           would sit under the file's name, and the next Ctrl+S would write it over the file. Here the
           file's text stays, with any unsaved edits and the undo history. */
        if (SourceFilePath != null && OpenInNewSession is { } openInNewSession)
        {
            openInNewSession(this, queryText);
            return;
        }

        /* This used to assign unconditionally — the one wholesale overwrite in the app that
           skipped #462's dirty tracking, so a typed-but-unsaved query was replaced without a
           question. ConfirmationDialog rather than the three-button UnsavedChangesDialog:
           a Save answer here would need the save pipeline, which lives on MainWindow and
           takes the tab — machinery this control has no business growing for one prompt.
           Dismissing the dialog is a no, and a no leaves the editor and the sub-tab alone. */
        if (ReplaceNeedsConfirmation(IsDirty, QueryEditor.Text))
        {
            _replacePromptInFlight = true;
            bool replace;
            try
            {
                replace = await ShowConfirmationDialog(
                    "Unsaved Changes",
                    "The query editor has unsaved changes.\n\nReplace them with this statement? Your current text will be lost.",
                    confirmCaption: "Replace",
                    destructive: true);
            }
            finally
            {
                _replacePromptInFlight = false;
            }

            if (!replace)
                return;
        }

        QueryEditor.Text = queryText;
        SelectEditor();
        QueryEditor.Focus();
    }

    /// <summary>
    /// Whether a Query Store view is what the session shows, and with <paramref name="refresh"/>
    /// reads it again unless it is reading already.
    /// </summary>
    private bool RefreshShownView(bool refresh)
    {
        var shown = _surface switch
        {
            SessionSurface.Documents => SelectedDocument?.Content as Control,
            SessionSurface.Overview => OverviewHost.Content as Control,
            _ => null,
        };

        switch (shown)
        {
            case QueryStoreGridControl grid:
                if (refresh)
                    grid.Refresh();
                return true;
            case QueryStoreHistoryControl history:
                if (refresh)
                    history.Refresh();
                return true;
            case QueryStoreOverviewControl overview:
                // Through the session, which reports the load on its status strip.
                if (refresh && !overview.IsLoading)
                    _ = ShowOverviewAsync();
                return true;
            // An Overview that waits on a connect: the editor is covered, and there is nothing to read yet.
            case null when _surface == SessionSurface.Overview:
                return true;
            default:
                return false;
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        /* F5 in a Query Store view reads that view again. The editor is covered there, so its
           script must not run (#967). Decided by what is on screen: the focus may be on the tab's
           header or the toolbar. With a modifier it does nothing at all. */
        if (e.Key == Key.F5 && RefreshShownView(refresh: e.KeyModifiers == KeyModifiers.None))
        {
            e.Handled = true;
        }
        // F5 or Ctrl+E → Execute (actual plan)
        else if ((e.Key == Key.F5 || (e.Key == Key.E && e.KeyModifiers == KeyModifiers.Control))
            && ExecuteButton.IsEnabled)
        {
            Execute_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        // Ctrl+L → Estimated plan
        else if (e.Key == Key.L && e.KeyModifiers == KeyModifiers.Control
                 && ExecuteEstButton.IsEnabled)
        {
            ExecuteEstimated_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        /* Ctrl+Shift+F → Format.
           The toolbar is a fixed row that scrolls now, and at laptop width Format is one of the
           slots that starts off the right-hand end of it. Every other button in that half either
           has a shortcut already or acts on a plan you have to click to first; Format acts on the
           query you are typing, so reaching it by wheeling the toolbar is the wrong ask.

           Ctrl+Shift+F and not the editors' Shift+Alt+F, which collides with the menu bar: an
           Alt-modified key without Control is an access key as far as AccessKeyHandler is
           concerned, and Alt+F is _File. It survives inside the editor only because this handler
           marks it handled first, so the same keystroke with focus anywhere else in the window
           (a tab header, a plan tab) would open the File menu instead of formatting. Ctrl
           modifiers are skipped by that handler outright, and Ctrl+Shift+O is already this app's
           spelling of Open Query, so the grammar matches. */
        else if (e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)
                 && FormatButton.IsEnabled)
        {
            Format_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        /* Escape → Cancel the running query, but only where that query is: in the editor it was
           started from, or on the tab that is showing it. This handler hears every Escape in the
           session, and cancelling the current run for all of them meant a keystroke on a finished
           plan, a Query Store grid or the Overview reached past its own tab and stopped a capture
           running somewhere else. */
        else if (e.Key == Key.Escape && EscapeBelongsToCurrentRun() && CancelRunningRun())
        {
            e.Handled = true;
        }
        /* Ctrl+F4 → close the document being looked at.
           Ctrl+W, the shortcut most apps spell this with, is taken: the window's tunnel handler
           claims it whenever a top-level tab is selected, which is always, and closes that whole
           tab. A tunneled Handled never reaches this bubbling handler, so binding Ctrl+W here
           would do nothing at all — and that is the good outcome, because the alternative is a
           keystroke that sometimes closes a plan and sometimes closes the session it lives in.
           F4 is free: the only F4 in the app is the menu's Alt+F4, and the window's tunnel has no
           case for it, so the keystroke arrives here intact.

           On a view there is nothing selected to close and this does nothing — deliberately
           including not falling through to the top-level tab, which is what Ctrl+W would have
           done and is the surprise this binding exists to avoid. */
        else if (e.Key == Key.F4 && e.KeyModifiers == KeyModifiers.Control)
        {
            if (SelectedDocument is { } document)
            {
                CloseDocument(document);
                e.Handled = true;
            }
        }
        /* Ctrl+1 → the editor view, the keyboard's half of the view bar beside the strip.

           Already being there is not nothing to do. The surface machine moves the caret into the
           editor when it ARRIVES at it, and a request to go somewhere it already is moves nothing
           — so with focus out on a toolbar button or a tab header, the shortcut would latch a
           segment that was already latched and leave the caret where it was. Asking for the
           editor has to mean the same thing both times. */
        else if (e.Key == Key.D1 && e.KeyModifiers == KeyModifiers.Control)
        {
            if (IsEditorSelected)
                FocusEditor();
            else
                SelectEditor();

            e.Handled = true;
        }
        /* Ctrl+2 → the Overview view, through the segment's own implementation rather than a
           second copy of it. That is what keeps the never-connected case honest: asking for the
           Overview without a server offers the connection dialog and, if it is cancelled, leaves
           the user where they were — parity the keyboard would lose the moment it grew its own
           idea of what opening the Overview means. Fired and not awaited, the way the window's
           own key handler starts its async commands. */
        else if (e.Key == Key.D2 && e.KeyModifiers == KeyModifiers.Control)
        {
            _ = ShowOverviewAsync();
            e.Handled = true;
        }
    }

    private void OnEditorPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control) return;

        var delta = e.Delta.Y > 0 ? 1 : -1;
        var newSize = QueryEditor.FontSize + delta;
        QueryEditor.FontSize = Math.Clamp(newSize, 7, 52);
        SyncZoomDropdown();
        e.Handled = true;
    }

    private void Zoom_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ZoomBox.SelectedItem is ComboBoxItem item && item.Tag is string tagStr
            && int.TryParse(tagStr, out var size))
        {
            QueryEditor.FontSize = size;
        }
    }

    /// <summary>
    /// With no preset selected, goes to the next one above or below the editor's size. With none
    /// that way it stays: the box itself would jump to the first preset, the other way from the
    /// key. False when a preset is selected, and the box then steps on its own.
    /// </summary>
    private bool StepFromOffPresetZoom(bool larger)
    {
        if (ZoomBox.SelectedIndex >= 0) return false;

        var sizes = ZoomBox.Items.OfType<ComboBoxItem>()
            .Select(item => int.TryParse(item.Tag as string, out var size) ? size : 0).ToList();
        var next = larger
            ? sizes.FindIndex(size => size > QueryEditor.FontSize)
            : sizes.FindLastIndex(size => size < QueryEditor.FontSize);
        if (next >= 0)
            ZoomBox.SelectedIndex = next;
        return true;
    }

    private void SyncZoomDropdown()
    {
        /* A preset is selected only when the font is at its size. Any other size shows its own
           percentage of 13 (100%) with nothing selected, so that every preset can be picked. */
        var fontSize = (int)Math.Round(QueryEditor.FontSize);
        int match = -1;

        for (int i = 0; i < ZoomBox.Items.Count; i++)
        {
            if (ZoomBox.Items[i] is ComboBoxItem item && item.Tag is string tagStr
                && int.TryParse(tagStr, out var size) && size == fontSize)
            {
                match = i;
                break;
            }
        }

        ZoomBox.PlaceholderText = $"{Math.Round(fontSize * 100 / 13.0)}%";
        ZoomBox.SelectionChanged -= Zoom_SelectionChanged;
        ZoomBox.SelectedIndex = match;
        ZoomBox.SelectionChanged += Zoom_SelectionChanged;
    }

    /// <summary>True while the keyword completion list is open.</summary>
    internal bool IsCompletionOpen => _completionWindow != null;

    /// <summary>
    /// Only Tab and Enter accept a suggestion, and the list takes those keys itself. A character that
    /// cannot be part of a word closes the list and is typed as it is: "ord" and a space is an alias,
    /// not ORDER, and "sys." is a qualifier, not SYSDATETIME (#744, #823). While its CloseAutomatically is
    /// on, AvaloniaEdit closes a list that matches nothing by itself, so this is for a list that the
    /// character would leave open.
    /// </summary>
    internal void OnTextEntering(object? sender, TextInputEventArgs e)
    {
        if (_completionWindow == null || string.IsNullOrEmpty(e.Text)) return;

        var ch = e.Text[0];
        if (!char.IsLetterOrDigit(ch) && ch != '_')
        {
            _completionWindow.Close();
            _completionWindow = null;
        }
    }

    /// <summary>
    /// Enter with the keyword list open. The list takes Enter as "accept the highlighted item",
    /// which for a word that is already complete (GO, with GO on top of the list) replaces it with
    /// itself and swallows the key: "GO", Enter, "SELECT" came out as "GOSELECT" on one line. When
    /// nothing is highlighted, or the highlighted item is what is typed (any letter case), the
    /// list has nothing to add, so this closes it and leaves the key unhandled for the editor to
    /// break the line. An item that differs from the typed prefix is still accepted by Enter.
    ///
    /// Tunnelled on the editor: the list's own key handling hangs off the text area's preview
    /// key, and the editor is the text area's ancestor, so this runs first.
    /// </summary>
    internal void OnEditorEnterPreview(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _completionWindow is not { } window) return;

        var start = window.StartOffset;
        var length = Math.Max(0, Math.Min(QueryEditor.CaretOffset, QueryEditor.Document.TextLength) - start);
        var typed = length == 0 ? "" : QueryEditor.Document.GetText(start, length);

        var selected = window.CompletionList.SelectedItem;
        if (selected != null && !string.Equals(selected.Text, typed, StringComparison.OrdinalIgnoreCase))
            return;

        window.Close();
        _completionWindow = null;
    }

    internal void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        if (_completionWindow != null) return;
        if (string.IsNullOrEmpty(e.Text) || !char.IsLetter(e.Text[0])) return;

        var (prefix, wordStart) = GetWordBeforeCaret();
        if (prefix.Length < 2) return;

        var matches = SqlKeywords.All
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (matches.Length == 0) return;

        // Words in a comment or a string are prose and data, not keywords being typed. Checked
        // last so the scan over the text before the caret only runs when a list would open.
        // Only the text from the start of the caret's line is scanned; the start of the line is
        // answered from the same cache the GO colouring keeps.
        var caret = QueryEditor.CaretOffset;
        var document = QueryEditor.Document;
        var lineStart = document.GetLineByOffset(caret).Offset;
        var atLineStart = _batchSeparatorColorizer.LineStartContexts.StateAtLineStart(document, lineStart);
        if (SqlEditorText.Scan(atLineStart, document.GetText(lineStart, caret - lineStart)).Mode != SqlCaretContext.Code)
            return;

        _completionWindow = new CompletionWindow(QueryEditor.TextArea);
        _completionWindow.StartOffset = wordStart;
        _completionWindow.Closed += (_, _) => _completionWindow = null;

        foreach (var kw in matches)
            _completionWindow.CompletionList.CompletionData.Add(new SqlCompletionData(kw));

        _completionWindow.Show();
    }

    private string? GetSelectedTextOrNull()
    {
        var selection = QueryEditor.TextArea.Selection;
        if (selection.IsEmpty) return null;
        return selection.GetText();
    }

    private string GetTextFromCursor()
    {
        var doc = QueryEditor.Document;
        var offset = QueryEditor.CaretOffset;
        return doc.GetText(offset, doc.TextLength - offset);
    }

    private string? GetCurrentBatch() =>
        CurrentBatchAt(QueryEditor.Document.Text, QueryEditor.CaretOffset);

    /// <summary>
    /// The batch the caret is in, cut by the same splitter the executors use, so a GO inside a
    /// comment or a string is not a boundary and "GO 5" is one. A caret on a batch's own lines or
    /// on its GO line belongs to that batch, the end of a GO line with no line break after it
    /// included. A caret on any line after a GO line, the empty last line too, belongs to the next
    /// batch. Null when that batch has nothing to run: nothing but blanks after the last GO, a
    /// GO 0 block, or the second of two GO lines. A neighbour never runs in its place (#829, #853).
    /// A batch with a repeat count comes with its GO line, so that it runs as often as in the script.
    /// </summary>
    internal static string? CurrentBatchAt(string text, int caretOffset)
    {
        var batches = SqlBatchSplitter.SplitWithSkipped(text);
        if (batches.Count == 0) return null;

        /* Exclusive: the offset just past a GO line is the next line's first column. */
        var index = 0;
        while (index < batches.Count - 1 && caretOffset >= batches[index].SeparatorEndOffset)
            index++;

        /* With no line break after the last GO, the end of the text is still on that GO line. */
        if (index > 0 && index == batches.Count - 1 && batches[index].Text.Length == 0
            && text[batches[index].StartOffset - 1] is not ('\r' or '\n'))
            index--;

        var batch = batches[index];
        if (batch.Text.Length == 0) return null;
        return batch.Repeat == 1 ? batch.Text : text[batch.StartOffset..batch.SeparatorEndOffset].TrimEnd();
    }

    /// <summary>How long an ordinary message — progress, or something that worked — stays up.</summary>
    private static readonly TimeSpan StatusClearDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a failure stays up. Longer than an ordinary message, because an error is the one
    /// thing on this strip worth reading twice, but still finite: a message that never clears
    /// outlives the view it was about and ends up hanging over an unrelated one.
    /// </summary>
    private static readonly TimeSpan ErrorStatusClearDelay = TimeSpan.FromSeconds(12);

    private void SetStatus(string text, bool autoClear = true) =>
        ShowStatus(text, isError: false, autoClear ? StatusClearDelay : null);

    /// <summary>A note about the session's file that the user should know about (an encoding change on save, a change on disk). Stays up as long as an error would.</summary>
    internal void ShowSaveNotice(string text) =>
        ShowStatus(text, isError: false, ErrorStatusClearDelay);

    /// <summary>Why a tab came back at start as it did (#925). Stays up: nothing else says it.</summary>
    internal void ShowRestoreNotice(string text) => ShowStatus(text, isError: false, clearAfter: null);

    /// <summary>
    /// Reports something the session could not do. Red, and gone on its own before long.
    /// </summary>
    private void SetErrorStatus(string text) =>
        ShowStatus(text, isError: true, ErrorStatusClearDelay);

    /// <summary>
    /// Reports a failed operation — unless it failed because the user moved on.
    ///
    /// <para>Cancellation is not a failure worth a word: switching sub-tabs, closing a view, or
    /// starting the next thing tears down whatever was in flight, and the exception that comes
    /// back says "A task was canceled." with no hint of which task or why. That string used to
    /// land in the strip with <c>autoClear: false</c> and sit there across every view the user
    /// visited afterwards. <see cref="TaskCanceledException"/> derives from
    /// <see cref="OperationCanceledException"/>, so the one check covers both.</para>
    ///
    /// <para>The type is not the whole answer, which is why callers hand in the token of the run
    /// that failed. SqlClient reports a cancel that lands while the server is still running the
    /// query as a <c>SqlException</c> — "A severe error occurred on the current command. The
    /// results, if any, should be discarded. Operation cancelled by user." — so a run whose token
    /// has been cancelled is a cancel whatever came back (#628). A caller with no run to ask
    /// leaves it out, and only the exception type decides.</para>
    /// </summary>
    internal void SetStatusFromException(Exception ex, string prefix = "", CancellationToken ct = default)
    {
        if (CancellationHelper.IsCancellation(ex, ct))
            return;

        SetErrorStatus(prefix + ex.Message);
    }

    /// <summary>
    /// Empties the strip. Called when the active sub-tab changes and when the session leaves the
    /// visual tree, so a message never outlives what it was about.
    /// </summary>
    private void ClearStatus() => ShowStatus("", isError: false, clearAfter: null);

    private void ShowStatus(string text, bool isError, TimeSpan? clearAfter)
    {
        var old = _statusClearCts;
        _statusClearCts = null;
        old?.Cancel();
        old?.Dispose();

        StatusText.Text = text;

        /* Bound rather than assigned so the strip keeps following the theme dictionary, the way
           its XAML foreground always has. */
        StatusText[!TextBlock.ForegroundProperty] =
            new DynamicResourceExtension(isError ? "ErrorBrush" : "ForegroundBrush");

        /* A message too wide for the toolbar goes whole to the line at the bottom (LongStatus,
           which watches this text). The tip says the same on the one that stays. */
        ToolTip.SetTip(StatusText, string.IsNullOrEmpty(text) ? null : text);

        if (clearAfter is not { } delay || string.IsNullOrEmpty(text))
            return;

        var cts = new CancellationTokenSource();
        _statusClearCts = cts;
        _ = Task.Delay(delay, cts.Token).ContinueWith(_ =>
        {
            /* Re-checked on the UI thread: a status set between the delay completing and this
               posted job running has already cancelled this cts, but cancellation can no longer
               stop a continuation that is past its token check — without the identity test the
               stale timer would wipe the fresh message the moment it was posted. */
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_statusClearCts == cts)
                    ClearStatus();
            });
        }, TaskContinuationOptions.OnlyOnRanToCompletion);
    }
}
