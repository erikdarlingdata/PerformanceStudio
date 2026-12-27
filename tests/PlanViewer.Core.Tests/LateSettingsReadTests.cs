using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A settings file that cannot be read at the start and can be read later (#1048): what the user
/// had in it, and what they changed meanwhile, are both there afterwards.
/// </summary>
public class LateSettingsReadTests
{
    private const string NeedsWindows =
        "Unix permissions don't reliably block a same-user read the way FileShare.None does on Windows.";

    /// <summary>Custom format options, a palette with one custom colour, and a limit no window shows.</summary>
    private const string Saved = """
        {
          "accuracy_ratio_divergence_limit": 25,
          "query_store_slicer_days": 12,
          "format_options": { "IndentationSize": 7, "KeywordCasing": "Lowercase", "IncludeSemicolons": true },
          "multi_qs_top_db_colors": ["#3987E5", "#123456", "#C98500", "#008300", "#9085E9", "#E66767", "#D55181", "#D95926"]
        }
        """;

    /// <summary>What the Settings window hands over: a clone, with a whole new object for one changed option.</summary>
    [Fact]
    public void ASaveOfTheDialogsCloneReadsTheFileFirstAndWritesOnlyWhatChanged()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings(Saved, hold =>
        {
            var draft = AppSettingsService.Load().Clone();
            draft.FormatOptions = new SqlFormatSettings { IndentationSize = 2 };
            draft.MultiQsTopDbColors[0] = "#ABCDEF";
            Assert.False(AppSettingsService.TrySave(draft, out var error));
            Assert.Contains(AppSettingsService.SettingsFilePath, error);
            hold.Dispose();

            Assert.True(AppSettingsService.TrySave(draft, out _));

            AssertMerged(ReadBack());
        });
    }

    /// <summary>The same through the open window, whose controls also show the file's values once it is read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOpenSettingsWindowKeepsItsChangesAndShowsTheSavedRest(bool readBeforeTheSave)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings(Saved, hold =>
        {
            var window = new SettingsWindow(AppSettingsService.Load());
            window.Show();
            Dispatcher.UIThread.RunJobs();
            ColorBox(window, 1).Text = "#ABCDEF";
            Dispatcher.UIThread.RunJobs(); // TextChanged is raised later
            Show(window, 2);
            Indentation(window).CurrentValue = "2";
            Dispatcher.UIThread.RunJobs();
            hold.Dispose();

            if (readBeforeTheSave)
            {
                AppSettingsService.Load(); // as the main window's retry does
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("2", Indentation(window).CurrentValue);
                Assert.Equal("Lowercase", Rows(window).Single(r => r.PropertyInfo.Name == "KeywordCasing").CurrentValue);
                Show(window, 0);
                Assert.Equal("#ABCDEF", ColorBox(window, 1).Text);
                Assert.Equal("#123456", ColorBox(window, 2).Text);
            }

            Click(window, "SaveButton");

            Assert.False(window.IsVisible);
            AssertMerged(ReadBack());
        });
    }

    [Fact]
    public void SettingsOpensWithTheSavedValuesOnceTheFileIsFree()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings(Saved, hold =>
        {
            var main = new MainWindow();
            main.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                hold.Dispose();
                main.GetLogicalDescendants().OfType<MenuItem>().Single(i => i.Header as string == "_Settings")
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var window = Assert.Single(main.OwnedWindows.OfType<SettingsWindow>());
                Assert.Equal(12, Draft(window).QueryStoreSlicerDays);
                window.Close();
            }
            finally
            {
                main.Close();
            }
        });
    }

    [Fact]
    public void AClosedSettingsWindowNoLongerListensForTheFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings(Saved, hold =>
        {
            var closed = new SettingsWindow(AppSettingsService.Load());
            closed.Show();
            closed.Close();
            var open = new SettingsWindow(AppSettingsService.Load());
            hold.Dispose();

            AppSettingsService.Load();

            Assert.Equal(12, Draft(open).QueryStoreSlicerDays);
            Assert.Equal(new AppSettings().QueryStoreSlicerDays, Draft(closed).QueryStoreSlicerDays);
        });
    }

    /// <summary>A reset is the user's choice, but nothing in the window shows the divergence limit.</summary>
    [Fact]
    public void ResetAllWhileTheFileIsLockedLeavesTheDivergenceLimit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings(Saved, hold =>
        {
            var window = new SettingsWindow(AppSettingsService.Load());
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click(window, "ResetAllButton");
            hold.Dispose();
            Click(window, "SaveButton");

            var onDisk = ReadBack();
            Assert.Equal(25, onDisk.AccuracyRatioDivergenceLimit);
            Assert.Equal(30, onDisk.QueryStoreSlicerDays);
            Assert.Null(onDisk.FormatOptions);
            Assert.Equal(AppSettingsService.DefaultTopDbColors, onDisk.MultiQsTopDbColors);
        });
    }

    [Fact]
    public void AResetSectionStaysResetAndTheOthersComeFromTheFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings(Saved, hold =>
        {
            var window = new SettingsWindow(AppSettingsService.Load());
            window.Show();
            Show(window, 2);
            Click(window, "ResetButton");
            hold.Dispose();
            Click(window, "SaveButton");

            var onDisk = ReadBack();
            Assert.Equal(4, onDisk.FormatOptions!.IndentationSize);
            Assert.False(onDisk.FormatOptions.IncludeSemicolons);
            Assert.Equal(12, onDisk.QueryStoreSlicerDays);
            Assert.Equal("#123456", onDisk.MultiQsTopDbColors[1]);
        });
    }

    [Fact]
    public void TheMainWindowTakesTheTimeDisplayTheRecentPlansAndTheTabNames()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        var id = Guid.NewGuid();
        var entry = ScratchBufferStore.EntryFor(id);
        var mode = TimeDisplayHelper.Current;
        var saved = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["query_store_default_time_display"] = "Utc",
            ["recent_plans"] = new[] { "saved.sqlplan" },
            ["open_tabs"] = new[] { entry },
            ["open_tab_names"] = new Dictionary<string, string> { [entry] = "Monday deploy" },
        });
        try
        {
            WithSettings(saved, hold =>
            {
                ScratchBufferStore.Write(id, "SELECT 1 AS named;");
                var window = new MainWindow();
                var tab = Assert.Single(Sessions(window));
                Assert.Equal(TimeDisplayMode.Local, TimeDisplayHelper.Current);
                hold.Dispose();

                window.FlushPendingSessionPersistForTests();

                Assert.Equal(TimeDisplayMode.Utc, TimeDisplayHelper.Current);
                Assert.Contains(window.FindControl<MenuItem>("RecentPlansMenu")!.Items.OfType<MenuItem>(),
                    i => i.Tag as string == "saved.sqlplan");

                // The tab has the name, and the next start opens the text once.
                var onDisk = ReadBack();
                var listed = Assert.Single(onDisk.OpenTabs);
                Assert.Equal(ScratchBufferStore.EntryFor(tab.ScratchBufferId!.Value), listed);
                Assert.Equal("Monday deploy", onDisk.OpenTabNames[listed]);
                AppSettingsService.RedirectStorageForTestHost(HeadlessUi.SettingsRedirectRoot);
                Assert.Equal("SELECT 1 AS named;", Assert.Single(Sessions(new MainWindow())).QueryEditor.Text);
            });
        }
        finally
        {
            TimeDisplayHelper.Current = mode;
        }
    }

    /// <summary>With the list unknown, another running copy can own a buffer, so a copy of it opens.</summary>
    [Fact]
    public void AStartThatDoesNotKnowTheListLeavesTheBufferToItsOwner()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings("{}", _ =>
        {
            var id = Guid.NewGuid();
            ScratchBufferStore.Write(id, "SELECT 1 AS shared;");

            var window = new MainWindow();
            var session = Assert.Single(Sessions(window));
            session.QueryEditor.Text = "SELECT 2 AS mine;";
            window.FlushPendingScratchPersistForTests();

            Assert.NotEqual(id, session.ScratchBufferId);
            Assert.Equal("SELECT 1 AS shared;", File.ReadAllText(ScratchBufferStore.BufferPathFor(id)));
        });
    }

    /// <summary>The file was read at the start and is in use when the list is written.</summary>
    [Fact]
    public void AListWriteThatFailsIsTriedAgainWithNoFurtherChange()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NeedsWindows);
        WithSettings("{}", hold =>
        {
            hold.Dispose();
            var window = new MainWindow();
            window.FlushPendingSessionPersistForTests();
            window.NewQuery_Click(window, new RoutedEventArgs());
            var session = Sessions(window).Last();
            session.QueryEditor.Text = "SELECT 1 AS typed;";
            using (new FileStream(AppSettingsService.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                window.FlushPendingScratchPersistForTests();
            Assert.Empty(ReadBack().OpenTabs);

            window.FlushPendingSessionPersistForTests();

            Assert.Equal([ScratchBufferStore.EntryFor(session.ScratchBufferId!.Value)], ReadBack().OpenTabs);
        });
    }

    [Theory]
    [InlineData("recent_plans")]
    [InlineData("open_tabs")]
    [InlineData("open_tab_names")]
    [InlineData("multi_qs_top_db_colors")]
    public void AFileWithANullListKeepsItsOtherSettings(string list)
    {
        WithSettings($$"""{ "query_store_slicer_days": 12, "{{list}}": null }""", hold =>
        {
            hold.Dispose();
            var settings = AppSettingsService.Load();
            Assert.Equal(12, settings.QueryStoreSlicerDays);
            Assert.Equal(AppSettingsService.DefaultTopDbColors, settings.MultiQsTopDbColors);
            AppSettingsService.AddRecentPlan(settings, "one.sqlplan");
            settings.OpenTabs.Add("one.sql");
            settings.QueryStoreTopLimit = 77;
            Assert.True(AppSettingsService.TrySave(settings, out _));

            var onDisk = ReadBack();
            Assert.Equal(12, onDisk.QueryStoreSlicerDays);
            Assert.Equal(77, onDisk.QueryStoreTopLimit);
        });
    }

    /// <summary>The clock was set back, or another copy wrote the same text again.</summary>
    [Fact]
    public void ABufferNewerThanItsMarkDoesNotOpenAgainWithTheSameText()
    {
        WithSettings("{}", hold =>
        {
            hold.Dispose();
            var id = Guid.NewGuid();
            var path = ScratchBufferStore.BufferPathFor(id);
            ScratchBufferStore.Write(id, "SELECT 1 AS once;");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));
            Assert.Single(Sessions(new MainWindow()));
            Assert.Single(Sessions(new MainWindow()));

            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(2));
            Assert.Single(Sessions(new MainWindow()));

            // Other text is not what the user saw.
            ScratchBufferStore.Write(id, "SELECT 2 AS more;");
            Assert.Contains(Sessions(new MainWindow()), s => s.QueryEditor.Text == "SELECT 2 AS more;");
        });
    }

    /// <summary>A start that dies while it opens a copy leaves the mark, which the next start reads.</summary>
    [Fact]
    public void ACopyIsMarkedOnlyWhileItOpens()
    {
        HeadlessUi.Run(() =>
        {
            var id = Guid.NewGuid();
            ScratchBufferStore.Write(id, "SELECT 1 AS copied;");
            var file = ScratchBufferStore.BufferPathFor(id);
            var copyId = Guid.NewGuid();
            var copy = ScratchBufferStore.BufferPathFor(copyId);
            try
            {
                Assert.True(ScratchBufferStore.TryCopyToOpen(file, copy));
                Assert.StartsWith(ScratchBufferStore.OpeningMark, File.ReadAllText(ScratchBufferStore.OrphanMarkerPathFor(copyId)));
                Assert.False(ScratchBufferStore.IsUnseen(copy));
                Assert.False(ScratchBufferStore.IsUnseen(file));

                ScratchBufferStore.EndOpening(copy);
                Assert.False(File.Exists(ScratchBufferStore.OrphanMarkerPathFor(copyId)));
            }
            finally
            {
                ScratchBufferPersistenceTests.ResetScratchState();
            }
        });
    }

    [Fact]
    public void ABufferLeftUnopenedIsNamedOnce()
    {
        WithSettings("{}", hold =>
        {
            hold.Dispose();
            var id = Guid.NewGuid();
            var path = ScratchBufferStore.BufferPathFor(id);
            ScratchBufferStore.Write(id, "SELECT 1 AS hidden;");
            File.WriteAllText(ScratchBufferStore.OrphanMarkerPathFor(id), ScratchBufferStore.OpeningMark);

            Assert.Contains(path, Status(new MainWindow()));
            Assert.DoesNotContain(path, Status(new MainWindow()));
            Assert.True(File.Exists(path));
        });

        static string Status(MainWindow window) =>
            Sessions(window).Last().FindControl<TextBlock>("StatusText")!.Text ?? "";
    }

    /// <summary>Both notices are for the one tab: why it was recovered, and that another was not opened.</summary>
    [Fact]
    public void TheNoticeOfAnUnopenedTabKeepsTheReasonOfARecoveredOne()
    {
        var recovered = Guid.NewGuid();
        var saved = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["open_tabs"] = new[] { ScratchBufferStore.EntryFor(recovered) },
        });
        WithSettings(saved, hold =>
        {
            hold.Dispose();
            ScratchBufferStore.Write(recovered, "SELECT 1 AS edited;");
            ScratchBufferStore.WriteOrigin(recovered, new FileOrigin(Path.GetFullPath("gone.sql"), null));
            var hidden = Guid.NewGuid();
            ScratchBufferStore.Write(hidden, "SELECT 2 AS hidden;");
            File.WriteAllText(ScratchBufferStore.OrphanMarkerPathFor(hidden), ScratchBufferStore.OpeningMark);

            var status = Assert.Single(Sessions(new MainWindow())).FindControl<TextBlock>("StatusText")!.Text;

            Assert.Contains("gone.sql", status);
            Assert.Contains(ScratchBufferStore.BufferPathFor(hidden), status);
        });
    }

    /// <summary>The tabs of an older version, under their old key, are no setting that was changed.</summary>
    [Fact]
    public void TheOldKeyOfTheTabsIsNoUnsavedChange()
    {
        WithSettings("""{"open_plans":["a.sql"]}""", hold =>
        {
            hold.Dispose();
            var settings = AppSettingsService.Load();

            Assert.Equal(["a.sql"], settings.OpenTabs);
            Assert.False(AppSettingsService.HasUnsavedChanges(settings));
            settings.QueryStoreTopLimit = 77;
            Assert.True(AppSettingsService.HasUnsavedChanges(settings));
        });
    }

    // ── plumbing ──────────────────────────────────────────────────────────

    /// <summary>Runs <paramref name="test"/> with this settings file, held so that nobody can read it until it is let go.</summary>
    private static void WithSettings(string json, Action<FileStream> test) => HeadlessUi.Run(() =>
    {
        try
        {
            AppSettingsService.RedirectStorageForTestHost(HeadlessUi.SettingsRedirectRoot);
            File.WriteAllText(AppSettingsService.SettingsFilePath, json);
            using var hold = new FileStream(
                AppSettingsService.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.None);
            test(hold);
        }
        finally
        {
            AppSettingsService.RedirectStorageForTestHost(HeadlessUi.SettingsRedirectRoot);
            File.Delete(AppSettingsService.SettingsFilePath);
            ScratchBufferPersistenceTests.ResetScratchState();
        }
    });

    private static void AssertMerged(AppSettings onDisk)
    {
        Assert.Equal(2, onDisk.FormatOptions!.IndentationSize);
        Assert.Equal("Lowercase", onDisk.FormatOptions.KeywordCasing);
        Assert.True(onDisk.FormatOptions.IncludeSemicolons);
        Assert.Equal(["#ABCDEF", "#123456"], onDisk.MultiQsTopDbColors.Take(2));
        Assert.Equal(12, onDisk.QueryStoreSlicerDays);
        Assert.Equal(25, onDisk.AccuracyRatioDivergenceLimit);
    }

    /// <summary>The settings file as it is now.</summary>
    private static AppSettings ReadBack() =>
        JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppSettingsService.SettingsFilePath))!;

    private static void Show(SettingsWindow window, int section)
    {
        window.FindControl<ListBox>("SectionList")!.SelectedIndex = section;
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(SettingsWindow window, string button)
    {
        window.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBox ColorBox(SettingsWindow window, int number) =>
        ((Control)window.FindControl<ContentControl>("DetailPanel")!.Content!).GetLogicalDescendants().OfType<TextBox>()
        .Single(b => AutomationProperties.GetName(b) == $"Top database color {number}");

    private static ObservableCollection<FormatOptionRow> Rows(SettingsWindow window) =>
        (ObservableCollection<FormatOptionRow>)typeof(SettingsWindow)
            .GetField("_formatRows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static AppSettings Draft(SettingsWindow window) =>
        (AppSettings)typeof(SettingsWindow)
            .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static FormatOptionRow Indentation(SettingsWindow window) =>
        Rows(window).Single(r => r.PropertyInfo.Name == "IndentationSize");

    private static List<QuerySessionControl> Sessions(MainWindow window) =>
        window.FindControl<TabControl>("MainTabControl")!.Items.OfType<TabItem>()
            .Select(t => t.Content).OfType<QuerySessionControl>().ToList();
}
