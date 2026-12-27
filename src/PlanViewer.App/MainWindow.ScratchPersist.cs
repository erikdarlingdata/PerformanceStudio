using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.App;

public partial class MainWindow : Window
{
    // ── Scratch buffer content persistence (#496) ─────────────────────────

    /* #495 made the open-tab LIST survive abnormal exits, which brought back every tab that
       had a file behind it. The remaining loss was the tab that never had one: a scratch
       query — typed, never saved — kept its place on nothing and lost its CONTENT to any
       crash, task kill, or OS "shut down anyway". Every interactive way to discard that
       content already stops and asks (#462/#469/#473/#477), so the design center here is
       the gap those prompts cannot cover:

           a buffer the user CHOSE to discard dies;
           a buffer they NEVER GOT TO CHOOSE about survives.

       Concretely: content is written continuously (debounced) to one file per scratch tab,
       the tab enters the #495 session list as a scratch:<guid> entry in strip order, and
       the buffer file is deleted at exactly the moments the user answers for it — Don't
       Save at any prompt, or a save that moves the content into a real file. After a clean
       close, every scratch buffer is therefore gone, because every one of them was chosen
       about; buffers exist on disk only after an exit nobody was asked about.

       FILE-BACKED TABS (#925). Unsaved edits to an opened .sql file are kept by the same rules,
       in the same kind of buffer, with a FileOrigin beside it: the file's path, and a
       hash of the file as the tab last loaded or saved it. While a tab
       has a buffer, its list entry is scratch:<guid> in place of the path. At the next start
       (RestoreFileEdits) the same file opens with the edits in it and unsaved. A file that
       changed on disk opens as it is now, and the edits open in a second, never-saved tab. A
       file that is gone or cannot be read gives only that tab. A restore never writes the file.

       PASTED PLANS (#925) are in no file and nothing asks about them on the way out, so they
       are kept across any restart until their tab is closed: see PastedPlanStore. */

    /// <summary>
    /// How long the writer waits after the last edit before writing a scratch buffer down.
    /// Deliberately its own debounce, longer than <see cref="SessionPersistDebounce"/>:
    /// membership changes are click-scale and rare, content changes are keystroke-scale and
    /// constant, and reusing the membership timer would either write the settings file on a
    /// typing cadence or slow membership writes to a typing idle. Two timers, two cadences,
    /// one flush discipline (each flush point drains both — see <see cref="FlushSessionPersist"/>).
    /// </summary>
    private static readonly TimeSpan ScratchPersistDebounce = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest an unflushed content change may wait while the debounce keeps being
    /// restarted by further typing — see the cap in <see cref="RequestScratchPersist"/>.
    /// </summary>
    private static readonly TimeSpan ScratchPersistMaxLatency = TimeSpan.FromSeconds(10);

    /// <summary>How long a write that failed waits for its next try, of a buffer or of the list.</summary>
    private static readonly TimeSpan PersistRetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>When the oldest currently-unflushed content change arrived; null when drained.</summary>
    private DateTime? _scratchPersistOldestPending;

    /// <summary>
    /// A scratch buffer larger than this is not persisted. A pathological paste must not
    /// grind the idle writer — rewriting megabytes to disk two seconds after every
    /// keystroke — so past the cap that one tab simply behaves as it did before #496:
    /// prompts guard it, crashes lose it. Chars rather than bytes because the check has to
    /// be free on every flush; for SQL text the two are within a small factor of each other,
    /// and the cap is a courtesy threshold, not a contract.
    /// </summary>
    private const int MaxScratchPersistChars = 1024 * 1024;

    /// <summary>Trailing-edge debounce for the content writer; every request restarts it.</summary>
    private DispatcherTimer? _scratchPersistTimer;

    /// <summary>
    /// The sessions whose content changed since the last flush. A set keyed on the
    /// session (not the tab) because content identity lives on the session — a detached
    /// scratch window (#473) edits the same session object and lands in the same set, which
    /// is the whole of how detached scratch persistence works.
    /// </summary>
    private readonly HashSet<QuerySessionControl> _scratchPersistPending = new();

    /// <summary>
    /// Which sessions already have the persistence subscription, so the re-subscription
    /// path (redock rebuilds a tab around a living session via CreateTab) does not stack a
    /// second handler. ConditionalWeakTable for the same reason _tabDirtyGlyphUnhooks is
    /// one: the bookkeeping must not outlive the session it is about.
    /// </summary>
    private readonly ConditionalWeakTable<QuerySessionControl, object> _scratchPersistHooked = new();

    /// <summary>
    /// Wires a query session's edits into the scratch content writer. Called from
    /// <see cref="CreateTab"/> — the one place every top-level session passes through —
    /// rather than at each construction site, the same sixteen-call-sites reasoning as the
    /// #495 tab watcher. Idempotent per session, because redock passes a session through
    /// CreateTab a second time.
    ///
    /// <para>The subscription is never taken back off: unlike the glyph handler it closes
    /// over no TabItem, only the session and this window, so it pins nothing a closed tab
    /// should release — and a DETACHED session must keep persisting (#496's sixth
    /// requirement), which is exactly the case an unhook-on-detach would break.</para>
    /// </summary>
    private void HookScratchPersistence(QuerySessionControl session)
    {
        /* A secondary instance never persists scratch content. The buffer folder and the ids
           in it belong to the instance that owns the slot: writing there would put this
           window's text under names the owner also writes, drops and sweeps. With no
           subscription nothing is ever queued, no buffer id is minted, and every place that
           drops a buffer finds no id and does nothing — the drop sites need no guard of
           their own. The cost is crash recovery for this window's scratch tabs; the close
           prompts do not depend on it. */
        if (SingleInstance.IsSecondaryInstance)
            return;

        if (_scratchPersistHooked.TryGetValue(session, out _))
            return;

        _scratchPersistHooked.Add(session, new object());

        /* DirtyStateChanged fires on every editor text change (#462's wiring), which is the
           signal wanted here. It also fires on MarkClean, which is how a file tab that was saved
           or reloaded sheds its buffer: the writer keeps one only for a session that is dirty. */
        session.DirtyStateChanged += (_, _) => RequestScratchPersist(session);

        /* A session can arrive at its first CreateTab already holding text nobody typed
           into it there — Edit Query hands a plan's statement to a fresh scratch session,
           and a restored scratch (#496) comes back with its buffer's content. Both set the
           text before the tab exists, so the subscription above never saw it; queue one
           persist now so "unsaved content on screen" implies "unsaved content on disk,
           one debounce later". */
        if (session.IsDirty)
            RequestScratchPersist(session);
    }

    /// <summary>
    /// Notes that a session's content changed and schedules the debounced write.
    /// </summary>
    private void RequestScratchPersist(QuerySessionControl session)
    {
        /* Same shutdown rule as RequestSessionPersist: OnClosed drains this set itself and
           nothing may re-arm a timer against a window being torn down. */
        if (IsShuttingDown)
            return;

        _scratchPersistPending.Add(session);
        _scratchPersistOldestPending ??= DateTime.UtcNow;

        /* Max-latency cap (#496 review): a trailing-edge debounce restarts on every
           keystroke, so continuous typing would defer the write indefinitely — the
           protection at its weakest exactly while the user is producing the most content.
           Once the oldest unflushed change has waited this long, write now instead of
           re-arming; the flush clears the timestamp, so a pause afterwards returns to
           ordinary debouncing. */
        if (DateTime.UtcNow - _scratchPersistOldestPending >= ScratchPersistMaxLatency)
        {
            FlushScratchBuffers();
            FlushSessionPersist();
            return;
        }

        StartScratchPersistTimer(ScratchPersistDebounce);
    }

    /// <summary>Flushes after <paramref name="delay"/>, counted again from each call.</summary>
    private void StartScratchPersistTimer(TimeSpan delay)
    {
        /* No real timer under the test host — read RequestSessionPersist's comment for the
           full #451/#495 story: the suite shares one dispatcher, so a timer armed here would
           tick during some LATER test and write THIS window's scratch buffers over whatever
           that test had staged. Tests drive the flush through
           FlushPendingScratchPersistForTests instead. */
        if (AppRuntimeMode.IsTestHost)
            return;

        if (_scratchPersistTimer == null)
        {
            _scratchPersistTimer = new DispatcherTimer();
            /* The membership flush is chained on so a buffer and its scratch:<guid> entry
               reach disk in the same breath: the first write for a session assigns its id
               and requests a membership persist, and without the chained flush that entry
               would trail the buffer by a debounce. */
            _scratchPersistTimer.Tick += (_, _) =>
            {
                FlushScratchBuffers();
                FlushSessionPersist();
            };
        }

        // Stop-then-start restarts the interval, which is what makes it a debounce.
        _scratchPersistTimer.Stop();
        _scratchPersistTimer.Interval = delay;
        _scratchPersistTimer.Start();
    }

    /// <summary>
    /// Writes every pending scratch buffer down now. The timer's tick, every membership
    /// flush point (<see cref="FlushSessionPersist"/>, so end-of-restore and the #495
    /// debounce both drain this), <see cref="OnClosed"/>, and the test seam all land here;
    /// a flush with nothing pending is free.
    ///
    /// <para>Deliberately NOT gated on <see cref="IsShuttingDown"/> the way the membership
    /// flush is: OnClosed calls this while shutting down, precisely because the final drain
    /// is part of the final write — see the ordering comment there.</para>
    /// </summary>
    private void FlushScratchBuffers()
    {
        _scratchPersistTimer?.Stop();
        _scratchPersistOldestPending = null;

        if (_scratchPersistPending.Count == 0)
            return;

        /* Snapshot-and-clear before writing: PersistScratchBuffer can call
           DropScratchBuffer, which edits this set. */
        var pending = _scratchPersistPending.ToList();
        _scratchPersistPending.Clear();

        foreach (var session in pending)
            PersistScratchBuffer(session);

        // What is queued again now is what could not be written.
        if (_scratchPersistPending.Count > 0 && !IsShuttingDown)
            StartScratchPersistTimer(PersistRetryDelay);
    }

    /// <summary>
    /// Writes one session's buffer, or removes it, according to what the session holds now.
    /// </summary>
    private void PersistScratchBuffer(QuerySessionControl session)
    {
        /* A buffer exists to protect UNSAVED work, so a session with none sheds its buffer.
           For a scratch session clean means empty — its saved-text baseline is forever ""
           (#462) — so this is what erases the buffer of a tab whose text the user deleted
           back out, instead of resurrecting that text at the next start as if the deletion
           never happened. Clean close leans on this too: the only scratch tabs the
           #462/#469/#477 prompts do not ask about are the ones with nothing typed, and this
           branch is what guarantees those leave no buffer behind either. */
        if (!session.IsDirty)
        {
            DropScratchBuffer(session);
            return;
        }

        var text = session.QueryEditor.Text ?? string.Empty;

        /* Over the cap the buffer is not merely skipped but removed: a stale smaller
           snapshot restoring under megabytes of newer typing would misrepresent what the
           user had, which is worse than the honest pre-#496 nothing. */
        if (text.Length > MaxScratchPersistChars)
        {
            DropScratchBuffer(session);
            if (session.SourceFilePath != null && !session.SaidTooBigToKeep)
            {
                session.SaidTooBigToKeep = true;
                session.ShowSaveNotice("This file is too big to be kept if the app closes unexpectedly.");
            }
            return;
        }

        var firstPersist = session.ScratchBufferId == null;
        if (firstPersist)
        {
            /* The id is minted at first persist, not at construction, so an empty tab never
               owns a buffer; a restored scratch arrives with its id already set and keeps
               writing the same buffer across restarts. */
            session.ScratchBufferId = Guid.NewGuid();
        }

        var id = session.ScratchBufferId!.Value;
        try
        {
            // Before the buffer, so that a buffer of file edits is never found without its file.
            if (session.SourceFilePath is { } path)
            {
                WriteFileOrigin(session, id, path);
            }
            else if (!session.OriginRemoved)
            {
                /* A never-saved tab's buffer has no origin. One that a recovery could not delete
                   would put this text onto its file at a later start. */
                session.OriginRemoved = ScratchBufferStore.TryDeleteOrigin(id);
            }

            ScratchBufferStore.Write(id, text);
        }
        catch
        {
            /* Best-effort, same stance as AppSettingsService.Save: persistence must never
               crash the editor it exists to protect. The session is queued again, since the
               user may not type in it any more (#1048). Closing the tab takes it off the queue
               (DropScratchBuffer). A file tab whose first write failed stays listed by its path
               until then, so that the file still opens at the next start. */
            _scratchPersistPending.Add(session);
            if (firstPersist && session.SourceFilePath != null)
            {
                ScratchBufferStore.TryDelete(id);
                session.ScratchBufferId = null;
                session.PersistedOrigin = null;
                return;
            }
        }

        /* A newly minted id is a membership change: the scratch:<guid> entry has to enter
           the #495 list, and the tab watcher cannot see it (no tab was added or removed —
           the same blind spot as SaveQueryToPath's path change, solved the same way). */
        if (firstPersist)
            RequestSessionPersist();
    }

    /// <summary>Writes which file a buffer's edits belong to, when that has changed.</summary>
    private static void WriteFileOrigin(QuerySessionControl session, Guid id, string path)
    {
        var origin = new FileOrigin(
            path,
            session.SourceFileHash is { } hash ? Convert.ToHexString(hash) : null);

        if (origin == session.PersistedOrigin)
            return;

        ScratchBufferStore.WriteOrigin(id, origin);
        session.PersistedOrigin = origin;
    }

    /// <summary>
    /// Deletes a session's scratch buffer and forgets its identity. The mechanics of every
    /// way a buffer dies; the chose-vs-never-got-to-choose reasoning lives at the call
    /// sites, because WHICH moments may call this is the entire design of #496:
    /// <list type="bullet">
    /// <item>Don't Save answered at any #462/#469/#477 prompt — they chose
    /// (<see cref="ResolveCloseChoiceAsync"/>; in the close walk, only once the whole walk has
    /// succeeded, see <see cref="ConfirmAllUnsavedWorkAsync"/>).</item>
    /// <item>A save that succeeded — the content lives in a real file now
    /// (<see cref="SaveQueryToPath"/>).</item>
    /// <item>A tab or window closed, or a session with nothing unsaved in it — nothing left
    /// to protect (<see cref="TryCloseTabAsync"/>, the detached close, and the clean branch of
    /// <see cref="PersistScratchBuffer"/>).</item>
    /// </list>
    /// Cancel appears nowhere in that list: a cancelled close changes nothing.
    /// </summary>
    private void DropScratchBuffer(QuerySessionControl session)
    {
        /* Whatever was queued for this session must not be written after the drop — that
           would resurrect the buffer the user just chose out of existence. */
        _scratchPersistPending.Remove(session);

        if (session.ScratchBufferId is not { } id)
            return;

        session.ScratchBufferId = null;
        session.PersistedOrigin = null;

        /* A file tab goes back on the list under its path before its buffer goes: a crash in
           between would leave the list naming a buffer that is not there, and the file would
           not reopen. */
        if (session.SourceFilePath != null)
            SaveOpenPlans();

        ScratchBufferStore.TryDelete(id);

        /* The scratch:<guid> entry has to leave the #495 list with the buffer. Gated inside
           RequestSessionPersist during shutdown, where OnClosed's own final SaveOpenPlans —
           which runs after the final drain — writes the list without it. */
        RequestSessionPersist();
    }

    /// <summary>
    /// The deterministic stand-in for the content debounce's tick — the #496 twin of
    /// <see cref="FlushPendingSessionPersistForTests"/>, for the same shared-dispatcher
    /// reason (see <see cref="RequestScratchPersist"/>). Mirrors the real tick exactly,
    /// membership chain included, so a test observes the same disk state a patient user
    /// would.
    /// </summary>
    internal void FlushPendingScratchPersistForTests()
    {
        FlushScratchBuffers();
        FlushSessionPersist();
    }

    /// <summary>
    /// Entries of this start whose file is there but could not be read, with the tab name each was
    /// saved with. No tab is built for one, and every list write of this run carries it, so that
    /// the next start tries again and the sweep leaves its file alone.
    /// </summary>
    private readonly List<(string Entry, string? Name, string? FilePath)> _unreadEntries = new();

    /// <param name="filePath">The file the entry names, for an entry of a file.</param>
    private void KeepUnreadEntry(string entry, IReadOnlyDictionary<string, string>? names, string? filePath = null)
    {
        _unreadEntries.Add((entry, names?.GetValueOrDefault(entry), filePath));
        RequestSessionPersist();
    }

    /// <summary>
    /// Drops the kept entry of a file that a tab holds after all. The tab answers for it from here
    /// on, so it is not listed twice, and closing the tab takes it off the list.
    /// </summary>
    private void ForgetUnreadFile(string filePath) =>
        _unreadEntries.RemoveAll(u => u.FilePath != null && SamePath(u.FilePath, filePath));

    /// <summary>The content writer alone, with no list flush after it.</summary>
    internal void FlushScratchBuffersForTests() => FlushScratchBuffers();

    /// <summary>
    /// Recreates one tab from its persisted buffer during restore: a never-saved tab, or for a
    /// buffer of file edits whatever <see cref="RestoreFileEdits"/> makes of it. False when the
    /// buffer gives no tab now.
    ///
    /// <para><b>A read that fails for now.</b> A sharing violation or a refused read
    /// (<see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>) can clear a moment
    /// later, and this may be the only copy of the text. While the file is there, it stays and so
    /// does its entry (<see cref="_unreadEntries"/>): the next start tries again, and a listed
    /// file is not swept. That holds for the buffer and for its origin, since a buffer opened
    /// without knowing its file would be a never-saved tab's from then on. A file tab's own file
    /// still opens, and edits made there get a buffer of their own.</para>
    ///
    /// <para><b>Any other failure</b> would repeat. The file is deleted and the entry is never
    /// re-added (the #495 poison invariant: the session that would re-list it is never created).
    /// Only a read that failed is listed again, never an entry whose tab was being built. Kept
    /// pasted plans follow the same rules.</para>
    /// </summary>
    /// <param name="listed">
    /// False for a buffer found on disk with no list to name it (#813). One that cannot be
    /// read is then left where it is: it may be the only copy of that text.
    /// </param>
    /// <param name="names">The saved tab names by list entry, when the buffer is a listed one.</param>
    private bool TryRestoreScratchTab(Guid id, bool listed = true, Dictionary<string, string>? names = null)
    {
        var origin = ScratchBufferStore.ReadOrigin(id, out var unreadable);
        var restored = false;
        if (!unreadable)
            restored = RestoreBuffer(id, origin, listed, out unreadable);

        /* A file tab with unsaved edits is listed by its buffer, so a name the user gave it (#924)
           is saved under that entry. When the buffer did not go back into the file's tab, the name
           is still that tab's, and a recovered tab keeps its own. */
        if (origin != null
            && names != null
            && FindOpenQuerySession(origin.Path) is { Tab: { } fileTab } open
            && open.Session.ScratchBufferId != id
            && names.Remove(ScratchBufferStore.EntryFor(id), out var name)
            && !_userTabNames.TryGetValue(open.Session, out _))
        {
            SetUserTabName(fileTab, name);
        }

        // After the move above: a name the file's tab took is saved under that tab's entry.
        if (unreadable)
            KeepUnreadEntry(ScratchBufferStore.EntryFor(id), names);

        return restored;
    }

    /// <summary>The part of <see cref="TryRestoreScratchTab"/> that reads the buffer and opens a tab on it.</summary>
    private bool RestoreBuffer(Guid id, FileOrigin? origin, bool listed, out bool unreadable)
    {
        unreadable = false;
        string text;
        try
        {
            text = File.ReadAllText(ScratchBufferStore.BufferPathFor(id));
        }
        catch (Exception ex)
        {
            if (ex is IOException or UnauthorizedAccessException)
                unreadable = File.Exists(ScratchBufferStore.BufferPathFor(id));
            else if (listed)
                ScratchBufferStore.TryDelete(id);

            // The edits cannot be read, but the file they were made to can still open.
            if (origin == null || !File.Exists(origin.Path))
                return false;

            LoadSqlFile(origin.Path);
            return true;
        }

        // For a file, an empty buffer is an edit: the user deleted all of its text.
        if (origin != null)
            return RestoreFileEdits(id, text, origin);

        /* An empty buffer of a never-saved tab should not exist — the writer deletes rather
           than writes empties — so finding one means debris; restoring an empty tab from it
           would be noise. */
        if (string.IsNullOrEmpty(text))
        {
            ScratchBufferStore.TryDelete(id);
            return false;
        }

        AddBufferTab(id, text);
        return true;
    }

    /// <summary>
    /// Brings unsaved edits to a file back (#925). On the same file as the edits were made to,
    /// they go into its tab, which is then unsaved as it was. Anything else gives the edits a
    /// never-saved tab of their own, so that a save cannot put them over a newer file without
    /// the user choosing to. The file on disk is only read here.
    /// </summary>
    private bool RestoreFileEdits(Guid id, string edits, FileOrigin origin)
    {
        var name = Path.GetFileName(origin.Path);
        var session = FindOpenQuerySession(origin.Path)?.Session;

        if (session == null)
        {
            if (!File.Exists(origin.Path))
                return RecoverEdits(id, edits, name, $"{name} is gone from disk. This tab has your unsaved edits.");

            try
            {
                session = AddFileQueryTab(origin.Path);
            }
            catch (Exception)
            {
                return RecoverEdits(id, edits, name, $"{name} could not be read. This tab has your unsaved edits.");
            }
        }

        // The file already holds this text, so there is nothing unsaved.
        if (string.Equals(session.QueryEditor.Text, edits, StringComparison.Ordinal))
        {
            ScratchBufferStore.TryDelete(id);
            return true;
        }

        if (!session.IsDirty && IsSameVersion(session, origin))
        {
            /* The same buffer goes on protecting the same edits. The id is set before the
               text, so the write this text queues goes to it. */
            session.ScratchBufferId = id;
            session.QueryEditor.Text = edits;
            return true;
        }

        RecoverEdits(id, edits, name, session.IsDirty
            ? $"{name} has other unsaved edits in another tab. This tab has these ones."
            : $"{name} changed on disk. This tab has your unsaved edits.");
        return true;
    }

    /// <summary>Whether the file a tab just loaded is the one a buffer's edits were made to.</summary>
    private static bool IsSameVersion(QuerySessionControl session, FileOrigin origin) =>
        /* By the bytes alone: a branch switch and back, a sync tool or a touch writes the same
           file at a new time. An origin with no hash cannot show that this is the same file, so it
           counts as changed. */
        session.SourceFileHash is { } hash
        && Convert.ToHexString(hash) == origin.Sha256;

    /// <summary>
    /// Opens edits that cannot go back onto their file as a never-saved tab, named for the file,
    /// with the reason in its status line. False, and no tab, when there is no text to bring back.
    /// </summary>
    private bool RecoverEdits(Guid id, string edits, string fileName, string why)
    {
        if (edits.Length == 0)
        {
            ScratchBufferStore.TryDelete(id);
            return false;
        }

        // From here on the buffer is a never-saved tab's.
        ScratchBufferStore.TryDeleteOrigin(id);

        var (tab, session) = AddBufferTab(id, edits);
        SetUserTabName(tab, $"{fileName} (recovered)");
        session.ShowRestoreNotice(why);
        return true;
    }

    /// <summary>A never-saved query tab holding a buffer's text.</summary>
    private (TabItem Tab, QuerySessionControl Session) AddBufferTab(Guid id, string text)
    {
        _queryCounter++;
        var session = new QuerySessionControl(_credentialService, _connectionStore);
        session.QueryEditor.Text = text;

        /* The SAME id, not a fresh one: this session continues the buffer it came from, so
           its next flush overwrites in place and the list entry stays stable across any
           number of restarts. */
        session.ScratchBufferId = id;

        /* Deliberately no MarkClean, unlike LoadSqlFile: this content is unsaved BY
           DEFINITION — nothing on disk that the user chose backs it — so the tab must come
           back dirty, marker and close-prompts and all. The session's empty saved-text
           baseline gives that for free. */

        var tab = CreateTab($"Query {_queryCounter}", session);
        MainTabControl.Items.Add(tab);
        MainTabControl.SelectedItem = tab;
        UpdateEmptyOverlay();
        return (tab, session);
    }

    // ── Kept pasted plans (#925) ──────────────────────────────────────────

    /// <summary>
    /// Opens pasted plan XML in a tab and keeps it for the next start. A secondary instance
    /// keeps nothing, for the reason <see cref="HookScratchPersistence"/> gives.
    /// </summary>
    /// <param name="keptId">The id of a plan that is already kept, when a restore opens it.</param>
    internal void AddPastedPlanTab(string xml, Guid? keptId = null)
    {
        var viewer = new PlanViewerControl();
        viewer.SetConnectionServices(_credentialService, _connectionStore);
        viewer.PlanSource = "pasted";
        viewer.LoadPlan(xml, "Pasted Plan");

        if (!SingleInstance.IsSecondaryInstance)
        {
            // Before the tab is added: that is when its list entry is asked for.
            viewer.PastedPlanId = keptId ?? Guid.NewGuid();

            /* The plan file first, the list entry after it: the tab has no entry until the write
               is done (GetContentSessionEntry), whoever writes the list. A paste is one click and
               not a burst, so the list is written as soon as the file is there. A tab closed
               before then has no entry to write, and its delete is queued behind the write. */
            if (keptId == null)
            {
                viewer.PastedPlanWrite = PastedPlanStore.Write(viewer.PastedPlanId.Value, xml,
                    () => Dispatcher.UIThread.Post(() =>
                    {
                        RequestSessionPersist();
                        FlushSessionPersist();
                    }));
            }
        }

        var tab = CreateTab("Pasted Plan", CreatePlanTabContent(viewer));
        MainTabControl.Items.Add(tab);
        MainTabControl.SelectedItem = tab;
        UpdateEmptyOverlay();
    }

    /// <summary>Recreates one pasted plan tab during restore, by the rules of <see cref="TryRestoreScratchTab"/>.</summary>
    private bool TryRestorePastedPlan(Guid id, bool listed = true, Dictionary<string, string>? names = null)
    {
        string xml;
        try
        {
            xml = PlanXml.ReadFile(PastedPlanStore.PathFor(id));
        }
        catch (Exception ex)
        {
            // A locked file may read at the next start. A plan too large or not XML fails every time.
            if (ex is IOException or UnauthorizedAccessException)
            {
                if (File.Exists(PastedPlanStore.PathFor(id)))
                    KeepUnreadEntry(PastedPlanStore.EntryFor(id), names);
            }
            else if (listed)
            {
                PastedPlanStore.Delete(id);
            }

            return false;
        }

        if (!ValidatePlanXml(xml, "Pasted Plan"))
        {
            if (listed)
                PastedPlanStore.Delete(id);
            return false;
        }

        AddPastedPlanTab(xml, id);
        return true;
    }

    /// <summary>
    /// Lets go of what is kept for the next start for content that is leaving the app by the
    /// user's hand: a closed tab, or a closed detached window.
    /// </summary>
    private void DropKeptContent(Control? content)
    {
        if (content is QuerySessionControl session)
        {
            DropScratchBuffer(session);
        }
        else if (content is DockPanel dock
            && dock.Children.OfType<PlanViewerControl>().FirstOrDefault() is { PastedPlanId: { } id } viewer)
        {
            viewer.PastedPlanId = null;
            PastedPlanStore.Delete(id);
            RequestSessionPersist();
        }
    }
}
