using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading; // Dispatcher.UIThread.RunJobs, see HeadlessUi's class doc for why
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #928: five faults in settings. A second instance put old values back, Indentation Size took
/// any value, a bad database colour stopped Save without a word, an emptied number box saved the
/// built-in default, and the MCP description sat out of line.
///
/// <para>The other instance is played by writing the settings file directly, which is all another
/// process can do to this one.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class SettingsIssue928Tests
{
    // ── two instances ─────────────────────────────────────────────────────

    [Fact]
    public void ASecondarysSaveKeepsWhatTheOwnerChanged()
    {
        WithSettingsFile("""{"query_store_top_limit":25,"query_store_slicer_days":30}""", () =>
        {
            SingleInstance.IsSecondaryInstance = true;
            var mine = AppSettingsService.Load();

            OtherInstanceSets("query_store_top_limit", 40);
            var first = TempPlanPath("first");
            AppSettingsService.AddRecentPlan(mine, first);
            AppSettingsService.Save(mine);

            Assert.Equal(40, (int)OnDisk()["query_store_top_limit"]!);
            Assert.Equal([first], Strings("recent_plans"));

            /* Again: what the save wrote must not become what this process counts as its own,
               or the next save puts its stale 25 back. */
            OtherInstanceSets("query_store_slicer_days", 7);
            var second = TempPlanPath("second");
            AppSettingsService.AddRecentPlan(mine, second);
            AppSettingsService.Save(mine);

            Assert.Equal(40, (int)OnDisk()["query_store_top_limit"]!);
            Assert.Equal(7, (int)OnDisk()["query_store_slicer_days"]!);
            Assert.Equal([second, first], Strings("recent_plans"));
        });
    }

    [Fact]
    public void AnOwnersTabSaveKeepsWhatTheSecondaryChanged()
    {
        WithSettingsFile("""{"query_store_top_limit":25,"query_store_slicer_days":30}""", () =>
        {
            var mine = AppSettingsService.Load();

            OtherInstanceSets("query_store_top_limit", 40);
            mine.OpenTabs = ["C:\\one.sql"];
            AppSettingsService.Save(mine);

            Assert.Equal(40, (int)OnDisk()["query_store_top_limit"]!);
            Assert.Equal(["C:\\one.sql"], Strings("open_tabs"));

            OtherInstanceSets("query_store_slicer_days", 7);
            mine.OpenTabs.Add("C:\\two.sql");
            AppSettingsService.Save(mine);

            Assert.Equal(40, (int)OnDisk()["query_store_top_limit"]!);
            Assert.Equal(7, (int)OnDisk()["query_store_slicer_days"]!);
            Assert.Equal(["C:\\one.sql", "C:\\two.sql"], Strings("open_tabs"));
        });
    }

    [Fact]
    public void AValueThisProcessChangesAndChangesBackIsWrittenBothTimes()
    {
        WithSettingsFile("""{"query_store_top_limit":25}""", () =>
        {
            var mine = AppSettingsService.Load();

            mine.QueryStoreTopLimit = 50;
            AppSettingsService.Save(mine);
            Assert.Equal(50, (int)OnDisk()["query_store_top_limit"]!);

            mine.QueryStoreTopLimit = 25;
            AppSettingsService.Save(mine);
            Assert.Equal(25, (int)OnDisk()["query_store_top_limit"]!);
        });
    }

    [Fact]
    public void ASettingChangedToNullLeavesTheFile()
    {
        WithSettingsFile("""{"format_options":{"IndentationSize":2}}""", () =>
        {
            var mine = AppSettingsService.Load();
            mine.FormatOptions = null;
            AppSettingsService.Save(mine);

            Assert.False(OnDisk().ContainsKey("format_options"));
        });
    }

    [Fact]
    public void APropertyThisBuildDoesNotKnowIsKept()
    {
        WithSettingsFile("""{"from_a_newer_version":{"a":[1,2]},"query_store_top_limit":25}""", () =>
        {
            var mine = AppSettingsService.Load();
            mine.QueryStoreTopLimit = 50;
            AppSettingsService.Save(mine);

            Assert.Equal("""{"a":[1,2]}""", OnDisk()["from_a_newer_version"]?.ToJsonString());
            Assert.Equal(50, (int)OnDisk()["query_store_top_limit"]!);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOldOpenPlansKeyLeavesTheFileAndItsListStays(bool secondary)
    {
        WithSettingsFile("""{"open_plans":["C:\\old.sqlplan"]}""", () =>
        {
            SingleInstance.IsSecondaryInstance = secondary;
            AppSettingsService.Save(AppSettingsService.Load());

            Assert.False(OnDisk().ContainsKey("open_plans"));
            Assert.Equal(["C:\\old.sqlplan"], Strings("open_tabs"));
        });
    }

    [Fact]
    public void AValueLoadBroughtIntoRangeDoesNotGoOverWhatAnotherCopySaved()
    {
        WithSettingsFile("""{"query_store_top_limit":9999,"format_options":{"IndentationSize":99}}""", () =>
        {
            var mine = AppSettingsService.Load();
            Assert.Equal(200, mine.QueryStoreTopLimit);

            OtherInstanceSets("query_store_top_limit", 40);
            OtherInstanceSets("format_options", new JsonObject { ["IndentationSize"] = 2 });
            mine.QueryStoreSlicerDays = 7;
            AppSettingsService.Save(mine);

            Assert.Equal(40, (int)OnDisk()["query_store_top_limit"]!);
            Assert.Equal(2, (int)OnDisk()["format_options"]!["IndentationSize"]!);

            // Changed by this copy's user, it is written.
            mine.QueryStoreTopLimit = 100;
            AppSettingsService.Save(mine);

            Assert.Equal(100, (int)OnDisk()["query_store_top_limit"]!);
        });
    }

    [Fact]
    public void ARepairedPaletteDoesNotGoOverColoursAnotherCopySaved()
    {
        // The ninth colour repeats the first, which Load repairs.
        var repeated = AppSettingsService.DefaultTopDbColors.Take(8).Append(AppSettingsService.DefaultTopDbColors[0]);
        var json = new JsonObject { ["multi_qs_top_db_colors"] = ColourArray(repeated) }.ToJsonString();

        WithSettingsFile(json, () =>
        {
            var mine = AppSettingsService.Load();

            OtherInstanceSets("multi_qs_top_db_colors", ColourArray(["#111111", "#222222"]));
            mine.QueryStoreSlicerDays = 7;
            AppSettingsService.Save(mine);

            Assert.Equal(["#111111", "#222222"], Strings("multi_qs_top_db_colors"));
        });
    }

    [Fact]
    public void FormatOptionsFromTheOldFileAreBroughtIntoRangeBeforeTheyAreWritten()
    {
        var old = Path.Combine(
            Path.GetDirectoryName(AppSettingsService.SettingsFilePath)!, "perfstudio_format_settings.json");

        WithSettingsFile("{}", () =>
        {
            File.WriteAllText(old, """{"IndentationSize":99}""");
            try
            {
                AppSettingsService.Load();

                Assert.Equal(16, (int)OnDisk()["format_options"]!["IndentationSize"]!);
            }
            finally
            {
                File.Delete(old);
            }
        });
    }

    /// <summary>The old file is the only copy until the settings are written (#1050).</summary>
    [Fact]
    public void AFailedMigrationKeepsTheOldFormatFile()
    {
        var old = Path.Combine(
            Path.GetDirectoryName(AppSettingsService.SettingsFilePath)!, "perfstudio_format_settings.json");

        WithSettingsFile("{}", () =>
        {
            File.WriteAllText(old, """{"IndentationSize":7}""");
            var file = new FileInfo(AppSettingsService.SettingsFilePath) { IsReadOnly = true };
            try
            {
                AppSettingsService.Load();
                Assert.True(File.Exists(old));

                file.IsReadOnly = false;
                AppSettingsService.Invalidate();
                AppSettingsService.Load();
                Assert.Equal(7, (int)OnDisk()["format_options"]!["IndentationSize"]!);
                Assert.False(File.Exists(old));
            }
            finally
            {
                file.IsReadOnly = false;
                File.Delete(old);
            }
        });
    }

    [Fact]
    public void TwoCopiesThatChangeDifferentFormatOptionsLeaveTheLastWritersSet()
    {
        WithSettingsFile("""{"format_options":{"IndentationSize":4,"SqlVersion":160}}""", () =>
        {
            var mine = AppSettingsService.Load();

            OtherInstanceSets("format_options", new JsonObject { ["IndentationSize"] = 4, ["SqlVersion"] = 150 });
            mine.FormatOptions!.IndentationSize = 2;
            AppSettingsService.Save(mine);

            // format_options is one setting: this copy's whole object, with its older SqlVersion.
            Assert.Equal(2, (int)OnDisk()["format_options"]!["IndentationSize"]!);
            Assert.Equal(160, (int)OnDisk()["format_options"]!["SqlVersion"]!);
        });
    }

    // ── two saves at once ─────────────────────────────────────────────────

    [Fact]
    public void TwoCopiesThatSaveAtTheSameTimeLoseNothing()
    {
        // A wait no stall reaches, so neither save goes ahead without the lock.
        using var wait = SaveLockWait.Of(TimeSpan.FromMinutes(1));
        WithSettingsFile("{}", () =>
        {
            var first = AppSettingsService.Load().Clone();
            var second = first.Clone();
            var firstBaseline = AppSettingsService.WriteChanges(first, null);
            var secondBaseline = firstBaseline;

            using var together = new Barrier(2);
            for (var round = 1; round <= 100; round++)
            {
                var one = TempPlanPath($"one-{round}");
                var two = TempPlanPath($"two-{round}");
                first.QueryStoreSlicerDays = round;
                second.QueryStoreTopLimit = round;
                AppSettingsService.AddRecentPlan(first, one);
                AppSettingsService.AddRecentPlan(second, two);

                var saveFirst = SaveWhenBothAreReady(together, first, firstBaseline);
                var saveSecond = SaveWhenBothAreReady(together, second, secondBaseline);
                firstBaseline = saveFirst();
                secondBaseline = saveSecond();

                Assert.Equal(round, (int)OnDisk()["query_store_slicer_days"]!);
                Assert.Equal(round, (int)OnDisk()["query_store_top_limit"]!);
                Assert.Contains(one, Strings("recent_plans"));
                Assert.Contains(two, Strings("recent_plans"));
            }
        });
    }

    /// <summary>The other copy holds the lock, reads, and writes while this one's save waits.</summary>
    [Fact]
    public void ASaveWaitsForTheCopyThatHoldsTheLock()
    {
        using var wait = SaveLockWait.Of(TimeSpan.FromMinutes(1));
        WithSettingsFile("{}", () =>
        {
            var mine = AppSettingsService.Load().Clone();
            var baseline = AppSettingsService.WriteChanges(mine, null);
            mine.QueryStoreSlicerDays = 7;

            SaveLockWait.WhileHeld(
                AppSettingsService.SaveLockPath,
                () => AppSettingsService.WriteChanges(mine, baseline),
                read: OnDisk,
                write: theirs =>
                {
                    theirs["query_store_top_limit"] = 40;
                    File.WriteAllText(AppSettingsService.SettingsFilePath, theirs.ToJsonString());
                });

            Assert.Equal(7, (int)OnDisk()["query_store_slicer_days"]!);
            Assert.Equal(40, (int)OnDisk()["query_store_top_limit"]!);
        });
    }

    /// <summary>A missing folder is not a held file, so no wait would change it.</summary>
    [Fact]
    public void ALockThatNoWaitCanGetIsNotWaitedFor()
    {
        using var wait = SaveLockWait.Of(TimeSpan.FromMinutes(1));
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "x.lock");
        var waited = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(SettingsFileStore.TryLockForSave(path, "test"));
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), $"waited {waited.Elapsed}");
    }

    /// <summary>Written without the lock, it would go over what the other copy is saving (#1050).</summary>
    [Fact]
    public void ASaveThatFindsTheLockHeldTooLongWritesNothingAndGoesOutLater()
    {
        using var wait = SaveLockWait.Of(TimeSpan.FromMilliseconds(50));
        WithSettingsFile("{}", () =>
        {
            var mine = AppSettingsService.Load();
            mine.QueryStoreSlicerDays = 7;

            using (new FileStream(AppSettingsService.SaveLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                AppSettingsService.Save(mine);
            Assert.Empty(OnDisk());

            AppSettingsService.Save(mine);
            Assert.Equal(7, (int)OnDisk()["query_store_slicer_days"]!);
        });
    }

    /// <summary>A folder where the lock file goes: no wait gets a lock there, and settings still save.</summary>
    [Fact]
    public void ASaveWhereNoLockCanBeHadStillWrites()
    {
        WithSettingsFile("{}", () =>
        {
            var mine = AppSettingsService.Load();
            mine.QueryStoreSlicerDays = 7;

            SaveLockWait.WhereNoneCanBeHad(AppSettingsService.SaveLockPath, () => AppSettingsService.Save(mine));

            Assert.Equal(7, (int)OnDisk()["query_store_slicer_days"]!);
        });
    }

    /// <summary>A repeated key takes the last value, and a save keeps what is in the file (#1050).</summary>
    [Fact]
    public void ARepeatedKeyInAppSettingsLoadsAndSaves()
    {
        const string json = """
            {"query_store_top_limit":25,"query_store_top_limit":40,
             "format_options":{"IndentationSize":2,"IndentationSize":3},
             "a_newer_setting":{"x":1,"x":2}}
            """;
        WithSettingsFile(json, () =>
        {
            var mine = AppSettingsService.Load();
            Assert.Equal(40, mine.QueryStoreTopLimit);
            Assert.Equal(3, mine.FormatOptions!.IndentationSize);

            mine.QueryStoreSlicerDays = 7;
            AppSettingsService.Save(mine);
            AppSettingsService.Invalidate();

            var saved = AppSettingsService.Load();
            Assert.Equal(7, saved.QueryStoreSlicerDays);
            Assert.Equal(40, saved.QueryStoreTopLimit);
            Assert.Equal(3, saved.FormatOptions!.IndentationSize);
        });
    }

    /// <summary>
    /// Starts a save on a thread of its own, which waits for the other one first. The result
    /// waits for the save and returns its new baseline.
    /// </summary>
    private static Func<string?> SaveWhenBothAreReady(Barrier together, AppSettings settings, string? baseline)
    {
        string? written = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            together.SignalAndWait();
            try
            {
                written = AppSettingsService.WriteChanges(settings, baseline);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.Start();

        return () =>
        {
            thread.Join();
            Assert.Null(failure);
            Assert.NotNull(written);
            return written;
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatCannotBeReadIsLeftAloneAndTheNextSaveWritesTheChange(bool secondary)
    {
        /* Off Windows FileShare.None is an flock, which .NET's own read asks about, so this
           runs there too. A rename goes over an flock there, so an unchanged file also shows
           that the save wrote nothing. */
        WithSettingsFile("""{"query_store_top_limit":25,"query_store_slicer_days":30}""", () =>
        {
            SingleInstance.IsSecondaryInstance = secondary;
            var path = AppSettingsService.SettingsFilePath;
            var mine = AppSettingsService.Load();
            OtherInstanceSets("query_store_slicer_days", 7);
            var before = File.ReadAllText(path);

            mine.QueryStoreTopLimit = 50;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                AppSettingsService.Save(mine);

            Assert.Equal(before, File.ReadAllText(path));

            AppSettingsService.Save(mine);
            Assert.Equal(50, (int)OnDisk()["query_store_top_limit"]!);
            Assert.Equal(7, (int)OnDisk()["query_store_slicer_days"]!);
        });
    }

    [Fact]
    public void AnOwnersSaveMovesAFileThatWillNotParseAsideAndWritesItsOwnSettings()
    {
        WithSettingsFile("""{"query_store_top_limit":40}""", () =>
        {
            var path = AppSettingsService.SettingsFilePath;
            var mine = AppSettingsService.Load();
            File.WriteAllText(path, "{ broken by issue 928");

            mine.QueryStoreSlicerDays = 7;
            AppSettingsService.Save(mine);

            var aside = Assert.Single(Directory.GetFiles(
                Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".bad-*"));
            try
            {
                Assert.Equal("{ broken by issue 928", File.ReadAllText(aside));
                Assert.Equal(40, (int)OnDisk()["query_store_top_limit"]!);
                Assert.Equal(7, (int)OnDisk()["query_store_slicer_days"]!);
            }
            finally
            {
                File.Delete(aside);
            }
        });
    }

    // ── format options ────────────────────────────────────────────────────

    [Theory]
    [InlineData("IndentationSize", 2000000000, 16)]
    [InlineData("IndentationSize", -3, 0)]
    [InlineData("SqlVersion", 9999, 170)]
    [InlineData("SqlVersion", 1, 80)]
    public void AStoredFormatNumberOutsideItsLimitsIsBroughtInside(string name, int stored, int expected)
    {
        WithSettingsFile("{\"format_options\":{\"" + name + "\":" + stored + "}}", () =>
        {
            var options = AppSettingsService.Load().FormatOptions!;

            Assert.Equal(expected, name == "IndentationSize" ? options.IndentationSize : options.SqlVersion);
        });
    }

    [Fact]
    public void IndentationSizeIsABoundedNumberBox()
    {
        WithSettingsFile("{}", () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(2);
            var box = IndentationBox(window);

            Assert.Equal(0m, box.Minimum);
            Assert.Equal(16m, box.Maximum);
            Assert.Equal(4m, box.Value);

            box.Value = 8;
            Dispatcher.UIThread.RunJobs();

            Press(window, "SaveButton");
            Assert.Equal(8, (int)OnDisk()["format_options"]!["IndentationSize"]!);
        }));
    }

    [Fact]
    public void TheIndentationBoxFollowsRevertAndKeepsItsValueWhenEmptied()
    {
        WithSettingsFile("""{"format_options":{"IndentationSize":7}}""", () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(2);
            var box = IndentationBox(window);
            Assert.Equal(7m, box.Value);

            var revert = Detail(window).GetLogicalDescendants().OfType<Button>()
                .Single(b => b.Content as string == "Revert Format to Defaults");
            revert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4m, box.Value);

            Empty(box);
            LeaveFor(window, "CancelButton");
            Assert.Equal(4m, box.Value);

            // The box has its default back already, and its note goes too.
            Assert.NotNull(ToolTip.GetTip(box));
            revert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(ToolTip.GetTip(box));
            Assert.NotSame(box.FindResource("ErrorBrush"), box.BorderBrush);

            Press(window, "SaveButton");
            Assert.Equal(4, (int)OnDisk()["format_options"]!["IndentationSize"]!);
        }));
    }

    [Fact]
    public void TypingPastTheIndentationMaximumSavesTheMaximum()
    {
        WithSettingsFile("{}", () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(2);
            var text = IndentationBox(window).GetVisualDescendants().OfType<TextBox>().Single();
            Assert.True(text.Focus(), "the box takes the focus");
            Dispatcher.UIThread.RunJobs();

            // Key by key, as a user would type 200.
            foreach (var typed in new[] { "2", "20", "200" })
            {
                text.Text = typed;
                Dispatcher.UIThread.RunJobs();
            }

            LeaveFor(window, "CancelButton");
            Press(window, "SaveButton");

            // A number past the maximum is held to it (#970).
            Assert.Equal(16, (int)OnDisk()["format_options"]!["IndentationSize"]!);
        }));
    }

    [Fact]
    public void ALongBadColourIsCutInTheErrorLine()
    {
        var colors = AppSettingsService.DefaultTopDbColors.ToList();
        colors[0] = "notacolour" + new string('z', 300);
        var json = new JsonObject { ["multi_qs_top_db_colors"] = ColourArray(colors) }.ToJsonString();

        WithSettingsFile(json, () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(0);
            try
            {
                Press(window, "SaveButton");

                var error = window.FindControl<TextBlock>("SaveErrorText")!;
                Assert.Contains("\"notacolour" + new string('z', 10) + "…\"", error.Text);
                Assert.DoesNotContain(new string('z', 11), error.Text);
            }
            finally
            {
                CloseWithoutPrompting(window);
            }
        }));
    }

    [Fact]
    public void ABadColourIsNotCutInsideASurrogatePair()
    {
        var colors = AppSettingsService.DefaultTopDbColors.ToList();
        colors[0] = new string('z', 19) + "\U0001F600zzz";
        var json = new JsonObject { ["multi_qs_top_db_colors"] = ColourArray(colors) }.ToJsonString();

        WithSettingsFile(json, () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(0);
            try
            {
                Press(window, "SaveButton");

                var error = window.FindControl<TextBlock>("SaveErrorText")!;
                Assert.Contains("\"" + new string('z', 19) + "\u2026\"", error.Text, StringComparison.Ordinal);
            }
            finally
            {
                CloseWithoutPrompting(window);
            }
        }));
    }

    // ── a bad colour ──────────────────────────────────────────────────────

    [Fact]
    public void ABadColourIsNamedBesideSaveAndItsBoxIsScrolledTo()
    {
        var colors = AppSettingsService.DefaultTopDbColors.ToList();
        colors[17] = "zzz";
        var json = new JsonObject
        {
            ["multi_qs_top_db_count"] = 20,
            ["multi_qs_top_db_colors"] = new JsonArray(colors.Select(c => (JsonNode?)c).ToArray()),
        }.ToJsonString();

        WithSettingsFile(json, () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(1); // Save from another section
            try
            {
                Press(window, "SaveButton");
                window.UpdateLayout();

                Assert.True(window.IsVisible);
                var error = window.FindControl<TextBlock>("SaveErrorText")!;
                Assert.True(error.IsVisible, "the refusal must be said");
                Assert.Contains("#18", error.Text);
                Assert.Contains("zzz", error.Text);
                Assert.Contains("#4E79A7", error.Text);

                var box = Detail(window).GetLogicalDescendants().OfType<TextBox>().Single(t => t.Text == "zzz");
                var scroller = box.FindAncestorOfType<ScrollViewer>()!;
                var top = box.TranslatePoint(new Point(0, 0), scroller)!.Value.Y;
                Assert.InRange(top, 0, scroller.Bounds.Height - box.Bounds.Height);
            }
            finally
            {
                CloseWithoutPrompting(window);
            }
        }));
    }

    // ── an emptied number box ─────────────────────────────────────────────

    [Theory]
    [InlineData("Default history length (days)", 0, "query_store_slicer_days", 40, "4")]
    [InlineData("Top elements limit", 0, "query_store_top_limit", 40, "4")]
    [InlineData("Number of top databases", 0, "multi_qs_top_db_count", 12, "1")]
    [InlineData("Max plans shown in color (the rest are gray)", 1, "query_history_max_plans", 5, null)]
    public void AnEmptiedNumberBoxKeepsItsValue(
        string label, int section, string property, int stored, string? halfDeleted)
    {
        WithSettingsFile($$"""{"{{property}}":{{stored}}}""", () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(section);
            var box = NumberBox(window, label);

            // Backspaced digit by digit, so a shorter number is there for a moment.
            Empty(box, halfDeleted);
            // Nothing is said while the box is only empty.
            Assert.False(LimitNote(box).IsVisible);
            LeaveFor(window, "CancelButton");
            Assert.Equal(stored, box.Value);
            Assert.True(LimitNote(box).IsVisible, "the number came back with no word of why");

            // And emptied with Enter pressed straight away, so the box never loses the focus.
            Empty(box);
            Press(window, "SaveButton");

            Assert.Equal(stored, (int)OnDisk()[property]!);
        }));
    }

    [Theory]
    [InlineData("Default history length (days)", 0, "query_store_slicer_days", 40)]
    [InlineData("Top elements limit", 0, "query_store_top_limit", 40)]
    [InlineData("Number of top databases", 0, "multi_qs_top_db_count", 12)]
    [InlineData("Max plans shown in color (the rest are gray)", 1, "query_history_max_plans", 5)]
    public void EnterOnAnEmptiedNumberBoxShowsTheLimitsBeforeItSaves(
        string label, int section, string property, int stored)
    {
        WithSettingsFile($$"""{"{{property}}":{{stored}}}""", () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(section);
            try
            {
                var box = NumberBox(window, label);
                Empty(box);

                PressEnter(box);

                Assert.True(window.IsVisible, "the first Enter does not save");
                Assert.Equal(stored, box.Value);
                Assert.True(LimitNote(box).IsVisible, "the number came back with no word of why");
            }
            finally
            {
                CloseWithoutPrompting(window);
            }
        }));
    }

    [Fact]
    public void AnEmptiedPortBoxKeepsItsValue()
    {
        var path = SettingsFile.Path;
        var before = File.Exists(path) ? File.ReadAllText(path) : null;
        try
        {
            File.WriteAllText(path, """{"mcp_enabled":false,"mcp_port":5200}""");
            WithSettingsFile("{}", () => HeadlessUi.Run(() =>
            {
                var window = OpenSettings(3);
                var box = NumberBox(window, "Port");

                Empty(box, "520");
                LeaveFor(window, "CancelButton");
                Assert.Equal(5200m, box.Value);
                Assert.True(LimitNote(box).IsVisible, "the number came back with no word of why");

                Empty(box);
                Press(window, "SaveButton");

                Assert.Equal(5200, (int)SettingsFile.Read()["mcp_port"]!);
            }));
        }
        finally
        {
            if (before == null)
                File.Delete(path);
            else
                File.WriteAllText(path, before);
        }
    }

    // ── the MCP description ───────────────────────────────────────────────

    [Fact]
    public void TheMcpDescriptionStartsAtTheLeftLikeTheRest()
    {
        WithSettingsFile("{}", () => HeadlessUi.Run(() =>
        {
            var window = OpenSettings(3);
            try
            {
                var description = Detail(window).GetLogicalDescendants().OfType<TextBlock>()
                    .Single(t => t.Text?.StartsWith("Lets an AI assistant", StringComparison.Ordinal) == true);

                Assert.Equal(0, description.Bounds.X);
            }
            finally
            {
                CloseWithoutPrompting(window);
            }
        }));
    }

    // ── plumbing ──────────────────────────────────────────────────────────

    private static void WithSettingsFile(string json, Action body)
    {
        var path = AppSettingsService.SettingsFilePath;
        try
        {
            AppSettingsService.Invalidate();
            File.WriteAllText(path, json);
            body();
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
            File.Delete(path);
            AppSettingsService.Invalidate();
        }
    }

    private static JsonObject OnDisk() =>
        JsonNode.Parse(File.ReadAllText(AppSettingsService.SettingsFilePath))!.AsObject();

    private static JsonArray ColourArray(IEnumerable<string> colours) =>
        new(colours.Select(c => (JsonNode?)c).ToArray());

    private static List<string> Strings(string property) =>
        OnDisk()[property]!.AsArray().Select(n => (string)n!).ToList();

    private static void OtherInstanceSets(string property, JsonNode value)
    {
        var onDisk = OnDisk();
        onDisk[property] = value;
        File.WriteAllText(AppSettingsService.SettingsFilePath, onDisk.ToJsonString());
    }

    private static string TempPlanPath(string name) =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"issue928-{name}.sqlplan"));

    private static SettingsWindow OpenSettings(int section)
    {
        var window = new SettingsWindow(AppSettingsService.Load());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.FindControl<ListBox>("SectionList")!.SelectedIndex = section;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static Control Detail(SettingsWindow window) =>
        (Control)window.FindControl<ContentControl>("DetailPanel")!.Content!;

    private static NumericUpDown NumberBox(SettingsWindow window, string label) =>
        Detail(window).GetLogicalDescendants().OfType<TextBlock>()
            .Single(t => t.Text == label)
            .GetLogicalParent()!.GetLogicalDescendants().OfType<NumericUpDown>().Single();

    private static NumericUpDown IndentationBox(SettingsWindow window)
    {
        var boxes = window.GetVisualDescendants().OfType<NumericUpDown>().ToList();
        Assert.True(boxes.Count == 1, $"Indentation Size should be the one number box, found {boxes.Count}");
        return boxes[0];
    }

    /// <summary>Focuses the box and deletes its text, by way of <paramref name="halfDeleted"/> if given.</summary>
    private static void Empty(NumericUpDown box, string? halfDeleted = null)
    {
        var text = box.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.True(text.Focus(), "the box takes the focus");
        Dispatcher.UIThread.RunJobs();

        if (halfDeleted != null)
        {
            text.Text = halfDeleted;
            Dispatcher.UIThread.RunJobs();
        }

        text.Text = "";
        Dispatcher.UIThread.RunJobs();
        Assert.Null(box.Value);
    }

    private static TextBlock LimitNote(NumericUpDown box) =>
        box.GetLogicalParent()!.GetLogicalChildren().OfType<TextBlock>()
            .Single(t => t.Text?.StartsWith("Limit:", StringComparison.Ordinal) == true);

    private static void PressEnter(NumericUpDown box)
    {
        box.GetVisualDescendants().OfType<TextBox>().Single()
            .RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Dispatcher.UIThread.RunJobs();
    }

    private static void LeaveFor(SettingsWindow window, string button)
    {
        Assert.True(window.FindControl<Button>(button)!.Focus());
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(SettingsWindow window, string button)
    {
        window.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void CloseWithoutPrompting(SettingsWindow window)
    {
        typeof(SettingsWindow)
            .GetField("_isDirty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(window, false);
        window.Close();
    }
}
