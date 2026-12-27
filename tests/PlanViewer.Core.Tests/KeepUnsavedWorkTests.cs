using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #925: unsaved edits to an opened .sql file survive a crash, a pasted plan survives a restart,
/// and Ctrl+S saves in place while Ctrl+Shift+S asks where. A crash here is a second window built
/// while the first was never closed. Settings, buffers and kept plans are all in the run's own
/// temporary folder (HeadlessUi redirects them).
/// </summary>
[Collection("SettingsFileStore serial")]
public class KeepUnsavedWorkTests
{
    private const string Plan =
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.5\" Build=\"16.0\">" +
        "<BatchSequence><Batch><Statements><StmtSimple StatementText=\"SELECT 1\" StatementId=\"1\" StatementType=\"SELECT\" />" +
        "</Statements></Batch></BatchSequence></ShowPlanXML>";

    public KeepUnsavedWorkTests() => HeadlessUi.Run(Reset);

    [Fact]
    public void EditsToAFileComeBackOnTheSameFileAfterACrash() => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");

        var session = Assert.Single(Sessions(new MainWindow()));

        Assert.Equal(path, session.SourceFilePath);
        Assert.Equal("SELECT 2 AS edited;", session.QueryEditor.Text);
        Assert.True(session.IsDirty);
        Assert.Equal("SELECT 1;", File.ReadAllText(path));
        Assert.Equal(new[] { ScratchBufferStore.EntryFor(session.ScratchBufferId!.Value) }, Listed());
    });

    [Fact]
    public void AFileThatChangedOnDiskOpensCleanAndTheEditsOpenBesideIt() => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        File.WriteAllText(path, "SELECT 3 AS changed_outside;");

        var window = new MainWindow();
        var sessions = Sessions(window).ToList();

        Assert.Equal(2, sessions.Count);
        Assert.Equal(path, sessions[0].SourceFilePath);
        Assert.Equal("SELECT 3 AS changed_outside;", sessions[0].QueryEditor.Text);
        Assert.False(sessions[0].IsDirty);
        Assert.Null(sessions[1].SourceFilePath);
        Assert.Equal("SELECT 2 AS edited;", sessions[1].QueryEditor.Text);
        Assert.True(sessions[1].IsDirty);
        Assert.Contains("changed on disk", sessions[1].FindControl<TextBlock>("StatusText")!.Text);
        Assert.Equal("SELECT 3 AS changed_outside;", File.ReadAllText(path));
        Assert.False(File.Exists(ScratchBufferStore.OriginPathFor(sessions[1].ScratchBufferId!.Value)));

        // The next start keeps both as they are.
        var again = Sessions(new MainWindow()).ToList();
        Assert.Equal(2, again.Count);
        Assert.Equal("SELECT 2 AS edited;", again[1].QueryEditor.Text);
    });

    /// <summary>The time and the length alone would call this the same file.</summary>
    [Fact]
    public void AFileRewrittenWithTheSameTimeAndLengthStillCountsAsChanged() => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        var written = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "SELECT 9;");
        File.SetLastWriteTimeUtc(path, written);

        var sessions = Sessions(new MainWindow()).ToList();

        Assert.Equal(2, sessions.Count);
        Assert.Equal("SELECT 9;", sessions[0].QueryEditor.Text);
        Assert.False(sessions[0].IsDirty);
        Assert.Equal("SELECT 2 AS edited;", sessions[1].QueryEditor.Text);
    });

    /// <summary>A branch switch and back, a sync tool or a touch: the same bytes at another time.</summary>
    [Fact]
    public void AFileWrittenAgainWithTheSameBytesTakesItsEditsBack() => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        File.WriteAllText(path, "SELECT 1;");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));

        var session = Assert.Single(Sessions(new MainWindow()));

        Assert.Equal(path, session.SourceFilePath);
        Assert.Equal("SELECT 2 AS edited;", session.QueryEditor.Text);
        Assert.True(session.IsDirty);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditsToAFileThatIsGoneOrUnreadableComeBackAsANeverSavedTab(bool locked) => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        FileStream? hold = null;
        if (locked)
            hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        else
            File.Delete(path);

        using (hold)
        {
            var session = Assert.Single(Sessions(new MainWindow()));

            Assert.Null(session.SourceFilePath);
            Assert.Equal("SELECT 2 AS edited;", session.QueryEditor.Text);
            Assert.True(session.IsDirty);
        }

        Assert.Equal(locked, File.Exists(path));
    });

    [Fact]
    public void DontSaveAtTheWindowCloseLeavesNoBufferAndTheListHasThePath() => WithFile((path, _) =>
    {
        var window = new MainWindow();
        window.Show();
        var session = Edit(window, path, "SELECT 2 AS discarded;");
        var id = session.ScratchBufferId!.Value;

        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.Single(window.OwnedWindows).GetLogicalDescendants().OfType<Button>()
            .Single(b => (b.Content as string) == "Don't Save")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.False(File.Exists(ScratchBufferStore.BufferPathFor(id)));
        Assert.False(File.Exists(ScratchBufferStore.OriginPathFor(id)));
        Assert.Equal(new[] { path }, Listed());
    });

    [Fact]
    public void TextTypedBackToTheSavedTextDropsTheBuffer() => WithFile((path, _) =>
    {
        var window = new MainWindow();
        var session = Edit(window, path, "SELECT 2;");
        var id = session.ScratchBufferId!.Value;

        session.QueryEditor.Text = "SELECT 1;";
        window.FlushPendingScratchPersistForTests();

        Assert.False(File.Exists(ScratchBufferStore.BufferPathFor(id)));
        Assert.Equal(new[] { path }, Listed());
    });

    [Fact]
    public void CtrlSSavesInPlaceAndCtrlShiftSAsksWhere() => WithFile((path, other) =>
    {
        var window = new MainWindow();
        var asked = 0;
        window.PickSavePath = (_, _) => { asked++; return System.Threading.Tasks.Task.FromResult<string?>(other); };
        var session = Edit(window, path, "SELECT 2;");
        var id = session.ScratchBufferId!.Value;

        Press(window, KeyModifiers.Control);

        Assert.Equal(0, asked);
        Assert.Equal("SELECT 2;", File.ReadAllText(path));
        Assert.False(session.IsDirty);
        Assert.False(File.Exists(ScratchBufferStore.BufferPathFor(id)));
        Assert.Equal(new[] { path }, Listed()); // written by the save itself, not a debounce later

        session.QueryEditor.Text = "SELECT 3;";
        Press(window, KeyModifiers.Control | KeyModifiers.Shift);

        Assert.Equal(1, asked);
        Assert.Equal(other, session.SourceFilePath);
        Assert.Equal("SELECT 3;", File.ReadAllText(other));
        Assert.Equal("SELECT 2;", File.ReadAllText(path));
    });

    [Fact]
    public void CtrlSOnANeverSavedTabAsksWhere() => WithFile((_, other) =>
    {
        var window = new MainWindow();
        var asked = 0;
        window.PickSavePath = (_, _) => { asked++; return System.Threading.Tasks.Task.FromResult<string?>(other); };
        window.NewQuery_Click(window, new RoutedEventArgs());
        var session = Sessions(window).Last();
        session.QueryEditor.Text = "SELECT 4;";

        Press(window, KeyModifiers.Control);

        Assert.Equal(1, asked);
        Assert.Equal("SELECT 4;", File.ReadAllText(other));
    });

    [Fact]
    public void AListWrittenByAnEarlierReleaseRestoresAsBefore() => WithFile((path, _) =>
    {
        var id = Guid.NewGuid();
        ScratchBufferStore.Write(id, "SELECT 5 AS never_saved;");
        Seed(path, ScratchBufferStore.EntryFor(id));

        var sessions = Sessions(new MainWindow()).ToList();

        Assert.Equal(path, sessions[0].SourceFilePath);
        Assert.False(sessions[0].IsDirty);
        Assert.Null(sessions[1].SourceFilePath);
        Assert.Equal("SELECT 5 AS never_saved;", sessions[1].QueryEditor.Text);
        Assert.Equal(new[] { path, ScratchBufferStore.EntryFor(id) }, Listed());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APastedPlanIsThereAfterARestart(bool closedNormally)
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                var window = new MainWindow();
                window.Show();
                window.AddPastedPlanTab(Plan);
                Written();
                var id = Assert.Single(PastedPlanStore.List());
                Assert.Equal(new[] { PastedPlanStore.EntryFor(id) }, Listed());

                if (closedNormally)
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(new[] { PastedPlanStore.EntryFor(id) }, Listed());
                }

                var next = new MainWindow();
                var viewer = Assert.Single(Plans(next));
                Assert.Equal("pasted", viewer.PlanSource);
                Assert.Equal(Plan, viewer.RawXml);
                Assert.Equal(id, viewer.PastedPlanId);
                Assert.Equal(new[] { PastedPlanStore.EntryFor(id) }, Listed());
            }
            finally
            {
                Reset();
            }
        });
    }

    [Fact]
    public void ClosingAPastedPlanTabEndsIt()
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                var window = new MainWindow();
                window.AddPastedPlanTab(Plan);
                PastedPlanStore.Flush();
                var id = Assert.Single(PastedPlanStore.List());

                var tab = window.MainTabControl.Items.OfType<TabItem>().Last();
                ((StackPanel)tab.Header!).Children.OfType<Button>().Single()
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                window.FlushPendingSessionPersistForTests();
                PastedPlanStore.Flush();

                Assert.False(File.Exists(PastedPlanStore.PathFor(id)));
                Assert.Empty(Listed());
                Assert.Empty(Plans(new MainWindow()));
            }
            finally
            {
                Reset();
            }
        });
    }

    [Theory]
    [InlineData("<ShowPlanXML")]
    [InlineData("<other />")]
    public void AKeptPlanThatIsNoLongerAPlanIsSkippedAndDeleted(string damaged)
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                var id = Guid.NewGuid();
                PastedPlanStore.Write(id, damaged);
                PastedPlanStore.Flush();
                Seed(PastedPlanStore.EntryFor(id));

                Assert.Empty(Plans(new MainWindow()));
                PastedPlanStore.Flush();

                Assert.False(File.Exists(PastedPlanStore.PathFor(id)));
                Assert.Empty(Listed());
            }
            finally
            {
                Reset();
            }
        });
    }

    [Fact]
    public void AStartSweepsAKeptPlanThatNothingHasListedForTheGracePeriod()
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                var id = Guid.NewGuid();
                PastedPlanStore.Write(id, Plan);
                PastedPlanStore.Flush();
                Seed();

                // Nobody has seen it, so it opens (#1048). The clock starts on the original.
                Assert.Equal(Plan, Assert.Single(Plans(new MainWindow())).RawXml);
                var marker = PastedPlanStore.PathFor(id) + ".orphaned";
                Assert.True(File.Exists(marker));

                var expired = DateTime.UtcNow - ScratchBufferStore.OrphanGracePeriod - TimeSpan.FromDays(1);
                File.SetLastWriteTimeUtc(PastedPlanStore.PathFor(id), expired - TimeSpan.FromDays(1));
                File.SetLastWriteTimeUtc(marker, expired);
                Seed();
                _ = new MainWindow();

                Assert.False(File.Exists(PastedPlanStore.PathFor(id)));
                Assert.False(File.Exists(marker));
            }
            finally
            {
                Reset();
            }
        });
    }

    /// <summary>The list must not name a plan that is not on disk: a crash then loses it without a trace.</summary>
    [Fact]
    public void APastedPlanIsListedOnlyOnceItsFileIsWritten()
    {
        HeadlessUi.Run(() =>
        {
            var gate = new TaskCompletionSource();
            try
            {
                var window = new MainWindow();
                PastedPlanStore.HoldQueueForTests(gate.Task);
                window.AddPastedPlanTab(Plan);
                window.FlushPendingSessionPersistForTests();

                Assert.Empty(PastedPlanStore.List());
                Assert.Empty(Listed());

                gate.SetResult();
                Written();

                var id = Assert.Single(PastedPlanStore.List());
                Assert.Equal(new[] { PastedPlanStore.EntryFor(id) }, Listed());
            }
            finally
            {
                gate.TrySetResult();
                Reset();
            }
        });
    }

    [Fact]
    public void APastedPlanClosedBeforeItsWriteEndsLeavesNothing()
    {
        HeadlessUi.Run(() =>
        {
            var gate = new TaskCompletionSource();
            try
            {
                var window = new MainWindow();
                PastedPlanStore.HoldQueueForTests(gate.Task);
                window.AddPastedPlanTab(Plan);
                Close(window.MainTabControl.Items.OfType<TabItem>().Last());

                gate.SetResult();
                Written();
                window.FlushPendingSessionPersistForTests();

                Assert.Empty(PastedPlanStore.List());
                Assert.Empty(Listed());
                Assert.Empty(Plans(new MainWindow()));
            }
            finally
            {
                gate.TrySetResult();
                Reset();
            }
        });
    }

    [Fact]
    public void AnUpdateRestartWaitsForAPlanStillBeingWritten()
    {
        HeadlessUi.Run(() =>
        {
            var gate = new TaskCompletionSource();
            try
            {
                var window = new MainWindow();
                PastedPlanStore.HoldQueueForTests(gate.Task);
                window.AddPastedPlanTab(Plan);
                _ = Task.Delay(300).ContinueWith(_ => gate.TrySetResult(), TaskScheduler.Default);

                window.PersistSessionForRestart();

                var id = Assert.Single(PastedPlanStore.List());
                Assert.Equal(new[] { PastedPlanStore.EntryFor(id) }, Listed());
            }
            finally
            {
                gate.TrySetResult();
                Reset();
            }
        });
    }

    /// <summary>A stalled profile folder must not hang the restart.</summary>
    [Fact]
    public void AnUpdateRestartGivesUpOnAWriteThatDoesNotEnd()
    {
        HeadlessUi.Run(() =>
        {
            var gate = new TaskCompletionSource();
            try
            {
                var window = new MainWindow();
                PastedPlanStore.HoldQueueForTests(gate.Task);
                window.AddPastedPlanTab(Plan);
                _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => gate.TrySetResult(), TaskScheduler.Default);

                var watch = System.Diagnostics.Stopwatch.StartNew();
                window.PersistSessionForRestart();

                Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(20));
                Assert.Empty(Listed());
            }
            finally
            {
                gate.TrySetResult();
                Written();
                Reset();
            }
        });
    }

    [Fact]
    public void APastedPlanWhoseWriteFailsIsNotListed()
    {
        HeadlessUi.Run(() =>
        {
            var folder = AppSettingsService.PastedPlanDirectory;
            try
            {
                var window = new MainWindow();
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                File.WriteAllText(folder, "in the way of the folder");

                window.AddPastedPlanTab(Plan);
                Written();
                window.FlushPendingSessionPersistForTests();

                Assert.Single(Plans(window));
                Assert.Empty(Listed());
            }
            finally
            {
                File.Delete(folder);
                Reset();
            }
        });
    }

    /// <summary>
    /// A hold that lets the file be deleted but not read, which <see cref="FileShare.None"/> does
    /// not on Windows: here a delete at the failed read would show.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AKeptFileThatCannotBeReadForNowIsNotDeleted(bool pastedPlan)
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                var id = Guid.NewGuid();
                string kept;
                if (pastedPlan)
                {
                    PastedPlanStore.Write(id, Plan);
                    Written();
                    Seed(PastedPlanStore.EntryFor(id));
                    kept = PastedPlanStore.PathFor(id);
                }
                else
                {
                    ScratchBufferStore.Write(id, "SELECT 1 AS only_copy;");
                    Seed(ScratchBufferStore.EntryFor(id));
                    kept = ScratchBufferStore.BufferPathFor(id);
                }

                using (Unreadable(kept))
                {
                    var window = new MainWindow();
                    Written();
                    Assert.Empty(Plans(window));
                    Assert.DoesNotContain(Sessions(window), s => s.QueryEditor.Text == "SELECT 1 AS only_copy;");
                }

                Assert.True(File.Exists(kept));
            }
            finally
            {
                Reset();
            }
        });
    }

    /// <summary>A scanner or a backup tool holding the file at start-up must not cost the text.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALockedKeptFileStaysListedAndComesBackAtALaterStart(bool pastedPlan)
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                var id = Guid.NewGuid();
                string kept, entry, gone;
                if (pastedPlan)
                {
                    PastedPlanStore.Write(id, Plan);
                    Written();
                    kept = PastedPlanStore.PathFor(id);
                    entry = PastedPlanStore.EntryFor(id);
                    gone = PastedPlanStore.EntryFor(Guid.NewGuid());
                }
                else
                {
                    ScratchBufferStore.Write(id, "SELECT 1 AS only_copy;");
                    kept = ScratchBufferStore.BufferPathFor(id);
                    entry = ScratchBufferStore.EntryFor(id);
                    gone = ScratchBufferStore.EntryFor(Guid.NewGuid());
                }

                Seed(entry, gone);
                var settings = AppSettingsService.Load();
                settings.OpenTabNames[entry] = "Mine";
                AppSettingsService.Save(settings);

                using (new FileStream(kept, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var window = new MainWindow();
                    Assert.DoesNotContain("Mine", Labels(window));

                    // A file that is not there is not listed again.
                    Assert.Equal(new[] { entry }, Listed());

                    // A later write of the list, here with another tab on it, carries it too.
                    window.PersistSessionForRestart();
                    Assert.Contains(entry, Listed());
                }

                var next = new MainWindow();

                Assert.Contains("Mine", Labels(next));
                if (pastedPlan)
                    Assert.Equal(Plan, Assert.Single(Plans(next)).RawXml);
                else
                    Assert.Contains(Sessions(next), s => s.QueryEditor.Text == "SELECT 1 AS only_copy;" && s.IsDirty);
                Assert.Contains(entry, Listed());
            }
            finally
            {
                Reset();
            }
        });
    }

    /// <summary>The file's own tab opens, and the next start puts the edits back into it and not beside it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALockedBufferOfFileEditsGoesBackIntoTheFilesOneTab(bool originLocked) => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        var entry = Assert.Single(Listed());
        Assert.True(ScratchBufferStore.TryParseEntry(entry, out var id));
        var locked = originLocked ? ScratchBufferStore.OriginPathFor(id) : ScratchBufferStore.BufferPathFor(id);

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var window = new MainWindow();

            if (originLocked)
            {
                // Which file these edits belong to is unknown, so nothing is built from them.
                Assert.Empty(Sessions(window).Where(s => s.QueryEditor.Text.Length > 0));
                Assert.Equal(new[] { entry }, Listed());
            }
            else
            {
                var session = Assert.Single(Sessions(window));
                Assert.Equal("SELECT 1;", session.QueryEditor.Text);
                Assert.Null(session.ScratchBufferId);
                Assert.Equal(new[] { path, entry }, Listed());
            }
        }

        var restored = Assert.Single(Sessions(new MainWindow()), s => s.QueryEditor.Text.Length > 0);

        Assert.Equal(path, restored.SourceFilePath);
        Assert.Equal("SELECT 2 AS edited;", restored.QueryEditor.Text);
        Assert.True(restored.IsDirty);
        Assert.Equal(new[] { entry }, Listed());
    });

    [Fact]
    public void AFileTabEditedWhileItsBufferIsLockedKeepsBothSetsOfEdits() => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        var entry = Assert.Single(Listed());
        Assert.True(ScratchBufferStore.TryParseEntry(entry, out var id));

        using (new FileStream(ScratchBufferStore.BufferPathFor(id), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var window = new MainWindow();
            var session = Assert.Single(Sessions(window));
            session.QueryEditor.Text = "SELECT 3 AS newer;";
            window.FlushPendingScratchPersistForTests();

            Assert.NotEqual(id, session.ScratchBufferId);
            Assert.Equal(new[] { ScratchBufferStore.EntryFor(session.ScratchBufferId!.Value), entry }, Listed());
        }

        Assert.Equal("SELECT 2 AS edited;", File.ReadAllText(ScratchBufferStore.BufferPathFor(id)));

        var sessions = Sessions(new MainWindow()).ToList();

        Assert.Equal(2, sessions.Count);
        Assert.Equal(path, sessions[0].SourceFilePath);
        Assert.Equal("SELECT 3 AS newer;", sessions[0].QueryEditor.Text);
        Assert.Null(sessions[1].SourceFilePath);
        Assert.Equal("SELECT 2 AS edited;", sessions[1].QueryEditor.Text);
    });

    /// <summary>An earlier build also wrote the file's last-write time and length.</summary>
    [Fact]
    public void AnOriginWithTheOldStampStillPutsTheEditsBack() => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        Assert.True(ScratchBufferStore.TryParseEntry(Assert.Single(Listed()), out var id));
        var origin = ScratchBufferStore.ReadOrigin(id)!;
        File.WriteAllText(ScratchBufferStore.OriginPathFor(id), JsonSerializer.Serialize(new
        {
            path = origin.Path,
            last_write_utc = DateTime.UtcNow,
            length = 9L,
            sha256 = origin.Sha256,
        }));

        var session = Assert.Single(Sessions(new MainWindow()));

        Assert.Equal(path, session.SourceFilePath);
        Assert.Equal("SELECT 2 AS edited;", session.QueryEditor.Text);
        Assert.True(session.IsDirty);
    });

    [Fact]
    public void AnOriginWithNoHashCountsAsChanged() => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        Assert.True(ScratchBufferStore.TryParseEntry(Assert.Single(Listed()), out var id));
        ScratchBufferStore.WriteOrigin(id, ScratchBufferStore.ReadOrigin(id)! with { Sha256 = null });

        var sessions = Sessions(new MainWindow()).ToList();

        Assert.Equal(2, sessions.Count);
        Assert.Equal("SELECT 1;", sessions[0].QueryEditor.Text);
        Assert.False(sessions[0].IsDirty);
        Assert.Null(sessions[1].SourceFilePath);
        Assert.Equal("SELECT 2 AS edited;", sessions[1].QueryEditor.Text);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOriginThatNamesNoFileOpensTheEditsAsANeverSavedTab(bool relative) => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        Assert.True(ScratchBufferStore.TryParseEntry(Assert.Single(Listed()), out var id));
        // A file that a relative path would find, in the working directory.
        var name = "relative-origin-" + Guid.NewGuid().ToString("N") + ".sql";
        File.WriteAllText(name, "SELECT 'unrelated';");
        try
        {
            File.WriteAllText(ScratchBufferStore.OriginPathFor(id), relative
                ? JsonSerializer.Serialize(new FileOrigin(name, null))
                : "{\"path\":\"C:");

            var session = Assert.Single(Sessions(new MainWindow()));

            Assert.Null(session.SourceFilePath);
            Assert.Equal("SELECT 2 AS edited;", session.QueryEditor.Text);
            Assert.True(session.IsDirty);
            Assert.False(File.Exists(ScratchBufferStore.OriginPathFor(id)));
        }
        finally
        {
            File.Delete(name);
        }
    });

    /// <summary>The tab is listed by its buffer, so its name is saved under that entry.</summary>
    [Theory]
    [InlineData("SELECT 3 AS changed_outside;", new[] { "Nightly report", "report.sql (recovered)" })]
    [InlineData("SELECT 2 AS edited;", new[] { "Nightly report" })]
    public void AFileTabKeepsItsNameWhenItsBufferDoesNotGoBackIntoIt(string onDisk, string[] labels) => WithFile((path, _) =>
    {
        Crash(path, "SELECT 2 AS edited;");
        var settings = AppSettingsService.Load();
        settings.OpenTabNames[Assert.Single(settings.OpenTabs)] = "Nightly report";
        AppSettingsService.Save(settings);
        File.WriteAllText(path, onDisk);

        var window = new MainWindow();

        Assert.Equal(labels, Labels(window));
    });

    /// <summary>Windows only: elsewhere an open file can be deleted, so the delete does not fail.</summary>
    [Fact]
    public void AnOriginThatARecoveryCouldNotDeleteGoesAtTheNextWrite() => WithFile((path, _) =>
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("An open file can be deleted here.");

        Crash(path, "SELECT 2 AS edited;");
        Assert.True(ScratchBufferStore.TryParseEntry(Assert.Single(Listed()), out var id));
        File.WriteAllText(path, "SELECT 3 AS changed_outside;");

        MainWindow window;
        using (new FileStream(ScratchBufferStore.OriginPathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read))
            window = new MainWindow();
        Assert.True(File.Exists(ScratchBufferStore.OriginPathFor(id)));

        Sessions(window).Single(s => s.SourceFilePath == null).QueryEditor.Text = "SELECT 4 AS more;";
        window.FlushPendingScratchPersistForTests();

        Assert.False(File.Exists(ScratchBufferStore.OriginPathFor(id)));
    });

    [Fact]
    public void TheListNamesTheFileAgainAsItsBufferGoes() => WithFile((path, _) =>
    {
        var window = new MainWindow();
        var session = Edit(window, path, "SELECT 2 AS edited;");
        var id = session.ScratchBufferId!.Value;
        session.QueryEditor.Text = "SELECT 1;";

        // The content writer alone: a crash here must not find the list naming the dropped buffer.
        window.FlushScratchBuffersForTests();

        Assert.False(File.Exists(ScratchBufferStore.BufferPathFor(id)));
        Assert.Equal(new[] { path }, Listed());
    });

    [Fact]
    public void AFileTooBigToKeepSaysSoOnce() => WithFile((path, _) =>
    {
        var window = new MainWindow();
        var session = Edit(window, path, "SELECT 2 AS edited;");
        var status = session.FindControl<TextBlock>("StatusText")!;

        session.QueryEditor.Text = new string('x', 1024 * 1024 + 1);
        window.FlushPendingScratchPersistForTests();

        Assert.Equal("This file is too big to be kept if the app closes unexpectedly.", status.Text);
        Assert.Null(session.ScratchBufferId);
        Assert.Equal(new[] { path }, Listed());

        status.Text = "";
        session.QueryEditor.Text += "y";
        window.FlushPendingScratchPersistForTests();
        Assert.Equal("", status.Text);
    });

    [Fact]
    public void AFileTabWhoseFirstWriteFailsStaysListedByItsPath() => WithFile((path, _) =>
    {
        var folder = AppSettingsService.ScratchDirectory;
        var window = new MainWindow();
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        File.WriteAllText(folder, "in the way of the folder");
        try
        {
            var session = Edit(window, path, "SELECT 2 AS edited;");

            Assert.Null(session.ScratchBufferId);
            Assert.True(session.IsDirty);
            Assert.Equal(new[] { path }, Listed());
        }
        finally
        {
            File.Delete(folder);
        }
    });

    [Fact]
    public void AStartSweepsAnOriginWithItsBufferAndOneLeftAloneAfterTheGracePeriod()
    {
        HeadlessUi.Run(() =>
        {
            try
            {
                var alone = Guid.NewGuid();
                var pair = Guid.NewGuid();
                var origin = new FileOrigin(Path.GetFullPath("gone.sql"), null);
                ScratchBufferStore.WriteOrigin(alone, origin);
                ScratchBufferStore.Write(pair, "SELECT 1;");
                ScratchBufferStore.WriteOrigin(pair, origin);
                Seed();

                _ = new MainWindow();
                Assert.True(File.Exists(ScratchBufferStore.OriginPathFor(alone)), "young");
                Assert.True(File.Exists(ScratchBufferStore.OriginPathFor(pair)));

                var expired = DateTime.UtcNow - ScratchBufferStore.OrphanGracePeriod - TimeSpan.FromDays(1);
                File.SetLastWriteTimeUtc(ScratchBufferStore.OriginPathFor(alone), expired);
                File.SetLastWriteTimeUtc(ScratchBufferStore.BufferPathFor(pair), expired - TimeSpan.FromDays(1));
                File.SetLastWriteTimeUtc(ScratchBufferStore.OrphanMarkerPathFor(pair), expired);
                Seed();
                _ = new MainWindow();

                Assert.False(File.Exists(ScratchBufferStore.OriginPathFor(alone)));
                Assert.False(File.Exists(ScratchBufferStore.BufferPathFor(pair)));
                Assert.False(File.Exists(ScratchBufferStore.OriginPathFor(pair)));
            }
            finally
            {
                Reset();
            }
        });
    }

    [Fact]
    public void OffWindowsAStartTightensAFolderThatOthersCanRead()
    {
        HeadlessUi.Run(() =>
        {
            if (OperatingSystem.IsWindows())
                return;

            try
            {
                const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                var folders = new[] { AppSettingsService.ScratchDirectory, AppSettingsService.PastedPlanDirectory };
                foreach (var folder in folders)
                {
                    Directory.CreateDirectory(folder);
                    File.SetUnixFileMode(folder, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                }

                _ = new MainWindow();

                foreach (var folder in folders)
                    Assert.Equal(ownerOnly, File.GetUnixFileMode(folder));
            }
            finally
            {
                Reset();
            }
        });
    }

    [Fact]
    public void OffWindowsTheFoldersForKeptTextAreOnlyTheUsers()
    {
        HeadlessUi.Run(() =>
        {
            if (OperatingSystem.IsWindows())
                return; // the profile's own permissions do this there

            try
            {
                const UnixFileMode ownersFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var buffer = Guid.NewGuid();
                var plan = Guid.NewGuid();

                // A buffer and a temp file that others can read, left by an earlier run.
                Directory.CreateDirectory(AppSettingsService.ScratchDirectory);
                foreach (var left in new[] { ScratchBufferStore.BufferPathFor(buffer), ScratchBufferStore.BufferPathFor(buffer) + ".tmp" })
                {
                    File.WriteAllText(left, "old");
                    File.SetUnixFileMode(left, ownersFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                }

                ScratchBufferStore.Write(buffer, "SELECT 1;");
                ScratchBufferStore.WriteOrigin(buffer, new FileOrigin(Path.GetFullPath("a.sql"), null));
                PastedPlanStore.Write(plan, Plan);
                Written();

                const UnixFileMode ownerOnly = ownersFile | UnixFileMode.UserExecute;
                Assert.Equal(ownerOnly, File.GetUnixFileMode(AppSettingsService.ScratchDirectory));
                Assert.Equal(ownerOnly, File.GetUnixFileMode(AppSettingsService.PastedPlanDirectory));
                Assert.Equal(ownersFile, File.GetUnixFileMode(ScratchBufferStore.BufferPathFor(buffer)));
                Assert.Equal(ownersFile, File.GetUnixFileMode(ScratchBufferStore.OriginPathFor(buffer)));
                Assert.Equal(ownersFile, File.GetUnixFileMode(PastedPlanStore.PathFor(plan)));
            }
            finally
            {
                Reset();
            }
        });
    }

    /// <summary>Waits for the queued plan writes, then runs the list write each one posted.</summary>
    private static void Written()
    {
        Assert.True(PastedPlanStore.Flush());
        Dispatcher.UIThread.RunJobs();
    }

    private static void Close(TabItem tab)
    {
        ((StackPanel)tab.Header!).Children.OfType<Button>().Single()
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Makes a file fail to read while it can still be deleted, as a scanner's hold on it can, until disposed.
    /// </summary>
    private static IDisposable Unreadable(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);

        File.SetUnixFileMode(path, UnixFileMode.None);
        var restore = new Restore(() =>
        {
            if (!OperatingSystem.IsWindows() && File.Exists(path))
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        });

        try
        {
            File.ReadAllBytes(path);
        }
        catch (UnauthorizedAccessException)
        {
            return restore;
        }

        restore.Dispose();
        Assert.Skip("This account reads a file whatever its mode says.");
        return restore;
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private static void Reset()
    {
        ScratchBufferPersistenceTests.ResetScratchState();
        Written();
        if (Directory.Exists(AppSettingsService.PastedPlanDirectory))
        {
            foreach (var file in Directory.GetFiles(AppSettingsService.PastedPlanDirectory))
                File.Delete(file);
        }

        Seed();
    }

    private static void WithFile(Action<string, string> test)
    {
        HeadlessUi.Run(() =>
        {
            var folder = Directory.CreateTempSubdirectory("keep-unsaved-").FullName;
            try
            {
                var path = Path.Combine(folder, "report.sql");
                File.WriteAllText(path, "SELECT 1;");
                test(path, Path.Combine(folder, "copy.sql"));
            }
            finally
            {
                Reset();
                Directory.Delete(folder, recursive: true);
            }
        });
    }

    private static QuerySessionControl Edit(MainWindow window, string path, string text)
    {
        window.LoadSqlFile(path);
        var session = Sessions(window).Single(s => s.SourceFilePath == path);
        session.QueryEditor.Text = text;
        window.FlushPendingScratchPersistForTests();
        return session;
    }

    private static void Crash(string path, string text) => Edit(new MainWindow(), path, text);

    private static void Press(MainWindow window, KeyModifiers modifiers)
    {
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, KeyModifiers = modifiers });
        Dispatcher.UIThread.RunJobs();
    }

    private static IEnumerable<string?> Labels(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>()
            .Select(t => ((TextBlock)((StackPanel)t.Header!).Children[0]).Text);

    private static IEnumerable<QuerySessionControl> Sessions(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>().Select(t => t.Content).OfType<QuerySessionControl>();

    private static IEnumerable<PlanViewerControl> Plans(MainWindow window) =>
        window.MainTabControl.Items.OfType<TabItem>().Select(t => t.Content).OfType<DockPanel>()
            .SelectMany(d => d.Children.OfType<PlanViewerControl>());

    private static void Seed(params string[] entries)
    {
        var settings = AppSettingsService.Load();
        settings.OpenTabs.Clear();
        settings.OpenTabs.AddRange(entries);
        settings.OpenTabNames.Clear();
        AppSettingsService.Save(settings);
    }

    private static List<string> Listed()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(AppSettingsService.SettingsFilePath));
        return document.RootElement.TryGetProperty("open_tabs", out var tabs)
            ? tabs.EnumerateArray().Select(e => e.GetString()!).ToList()
            : new List<string>();
    }
}
