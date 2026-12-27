using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Two instances share appsettings.json. A save writes this one's own changes to Recent Plans
/// onto the list on disk, and the list is read again when the menu opens.
///
/// <para>The other instance is played by writing the settings file directly, which is all another
/// process can do to this one.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class RecentPlansTwoInstancesTests
{
    [Fact]
    public void PlansOpenedInEitherInstanceStayThroughSavesFromBoth()
    {
        WithRecentPlans([Plan("a")], mine =>
        {
            Open(mine, "b");
            OtherOpens("x");
            Assert.Equal(Plans("x", "b", "a"), OnDisk());

            Open(mine, "c");
            Assert.Equal(Plans("c", "x", "b", "a"), OnDisk());

            // Twice in a row: what the save before wrote must not count as this instance's.
            Open(mine, "d");
            Assert.Equal(Plans("d", "c", "x", "b", "a"), OnDisk());

            OtherOpens("y");
            OtherOpens("z");
            Open(mine, "e");
            Assert.Equal(Plans("e", "z", "y", "d", "c", "x", "b", "a"), OnDisk());

            // A save for something else leaves the list on disk alone.
            OtherOpens("w");
            mine.QueryStoreTopLimit = 50;
            AppSettingsService.Save(mine);
            Assert.Equal(Plans("w", "e", "z", "y", "d", "c", "x", "b", "a"), OnDisk());
        });
    }

    [Fact]
    public void APlanOpenedAgainGoesToTheTop()
    {
        WithRecentPlans([Plan("a"), Plan("b")], mine =>
        {
            OtherOpens("x");

            // Second in this instance's list.
            Open(mine, "b");
            Assert.Equal(Plans("b", "x", "a"), OnDisk());

            // At the top of this instance's list already, so the list itself does not change.
            OtherOpens("y");
            Open(mine, "b");
            Assert.Equal(Plans("b", "y", "x", "a"), OnDisk());
        });
    }

    [Fact]
    public void APlanThisInstanceRemovesLeavesAndTheOthersStay()
    {
        WithRecentPlans([Plan("a"), Plan("b")], mine =>
        {
            OtherOpens("x");

            AppSettingsService.RemoveRecentPlan(mine, Plan("b"));
            AppSettingsService.Save(mine);
            Assert.Equal(Plans("x", "a"), OnDisk());

            OtherOpens("y");
            Open(mine, "c");
            Assert.Equal(Plans("c", "y", "x", "a"), OnDisk());
        });
    }

    [Fact]
    public void ClearTakesWhatThisInstanceKnewOfAndKeepsWhatCameSince()
    {
        WithRecentPlans([Plan("a"), Plan("b")], mine =>
        {
            OtherOpens("x");

            mine.RecentPlans.Clear();
            AppSettingsService.Save(mine);
            Assert.Equal(Plans("x"), OnDisk());

            OtherOpens("y");
            Open(mine, "c");
            Assert.Equal(Plans("c", "y", "x"), OnDisk());
        });
    }

    /// <summary>
    /// A full list drops its last entry when a plan is added. That is not the user removing it, so
    /// it stays when the other instance has since moved it up.
    /// </summary>
    [Fact]
    public void APlanThatFallsOffThisInstancesFullListIsNotTakenFromTheOthers()
    {
        var ten = Enumerable.Range(0, 10).Select(i => Plan($"p{i}")).ToList();
        WithRecentPlans(ten, mine =>
        {
            OtherOpens("p9");

            Open(mine, "n");

            Assert.Equal(Plans("n", "p9", "p0", "p1", "p2", "p3", "p4", "p5", "p6", "p7"), OnDisk());
        });
    }

    [Fact]
    public void APathWrittenInAnotherCaseIsTheSamePlan()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "elsewhere the disk decides, and these files are not on it");

        WithRecentPlans([], mine =>
        {
            Write([Plan("a").ToUpperInvariant(), Plan("x")]);

            Open(mine, "a");

            Assert.Equal(Plans("a", "x"), OnDisk());
        });
    }

    /// <summary>The running copy shows the other's new plan without a restart (#970).</summary>
    [Fact]
    public void ReadingTheListAgainTakesWhatTheOtherInstanceDid()
    {
        WithRecentPlans([Plan("a"), Plan("b")], mine =>
        {
            Open(mine, "c");
            OtherOpens("x");

            Assert.True(AppSettingsService.ReloadRecentPlans(mine));
            Assert.Equal(Plans("x", "c", "a", "b"), mine.RecentPlans);

            // What was read is not this instance's change: the other's later removal holds.
            Write([Plan("c")]);
            mine.QueryStoreTopLimit = 50;
            AppSettingsService.Save(mine);
            Assert.Equal(Plans("c"), OnDisk());

            Assert.True(AppSettingsService.ReloadRecentPlans(mine));
            Assert.Equal(Plans("c"), mine.RecentPlans);
            Assert.False(AppSettingsService.ReloadRecentPlans(mine));
        });
    }

    /// <summary>The File menu is rebuilt for a list that changed, and for nothing else (#970).</summary>
    [Fact]
    public void TheMenuIsRebuiltOnlyWhenTheListChanged()
    {
        WithRecentPlans([Plan("a")], _ => HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.Show();
            try
            {
                var menu = window.FindControl<MenuItem>("RecentPlansMenu")!;
                var first = menu.Items[0];

                // The other copy saved another setting, and the same list.
                var path = AppSettingsService.SettingsFilePath;
                var onDisk = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                onDisk["query_store_top_limit"] = 123;
                File.WriteAllText(path, onDisk.ToJsonString());
                window.ReadRecentPlansAgain();
                Assert.Same(first, menu.Items[0]);

                OtherOpens("x");
                window.ReadRecentPlansAgain();
                Assert.Equal(Plan("x"), ((MenuItem)menu.Items[0]!).Tag);
            }
            finally
            {
                window.Close();
            }
        }));
    }

    /// <summary>Without the settings lock another copy can write between a save's stamp and its
    /// read, so the file that save left is read again.</summary>
    [Fact]
    public void ASaveWithoutTheLockDoesNotCountTheFileAsSeen()
    {
        WithRecentPlans([Plan("a")], mine =>
        {
            var path = AppSettingsService.SettingsFilePath;
            using (new FileStream(
                AppSettingsService.SaveLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Open(mine, "b");
            }

            // The same length and time as the file that save left.
            var time = File.GetLastWriteTimeUtc(path);
            var length = new FileInfo(path).Length;
            File.WriteAllText(path, File.ReadAllText(path).Replace("issue957-b", "issue957-c"));
            File.SetLastWriteTimeUtc(path, time);
            Assert.Equal(length, new FileInfo(path).Length);

            Assert.True(AppSettingsService.ReloadRecentPlans(mine));
            Assert.Equal(Plans("c", "a"), mine.RecentPlans);
        });
    }

    /// <summary>
    /// A save that cannot write keeps its changes, and they go out with the next one (#963). A
    /// read-only settings file is what stops the write here.
    /// </summary>
    [Fact]
    public void ASaveThatFailsGoesOutWithTheNextOne()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.UserName == "root", "root can write any file");

        WithRecentPlans([Plan("a")], mine =>
        {
            File.SetAttributes(AppSettingsService.SettingsFilePath, FileAttributes.ReadOnly);
            try
            {
                mine.QueryStoreTopLimit = 50;
                Open(mine, "b");
                Assert.Equal(Plans("a"), OnDisk());

                // Read again while it still cannot be written: the unsaved plan stays.
                AppSettingsService.ReloadRecentPlans(mine);
                Assert.Equal(Plans("b", "a"), mine.RecentPlans);
            }
            finally
            {
                File.SetAttributes(AppSettingsService.SettingsFilePath, FileAttributes.Normal);
            }

            OtherOpens("x");
            AppSettingsService.Save(mine);

            Assert.Equal(Plans("b", "x", "a"), OnDisk());
            var written = JsonNode.Parse(File.ReadAllText(AppSettingsService.SettingsFilePath))!;
            Assert.Equal(50, (int)written["query_store_top_limit"]!);
        });
    }

    /// <summary>A number in the list is a file that will not parse, which leaves the list as it is.</summary>
    [Fact]
    public void AnEntryThatIsNotATextDoesNotThrowWhenReadAgain()
    {
        WithRecentPlans([Plan("a")], mine =>
        {
            var path = AppSettingsService.SettingsFilePath;
            File.WriteAllText(path, """{"recent_plans":[1,true,"b"]}""");

            AppSettingsService.ReloadRecentPlans(mine);

            Assert.Equal(Plans("a"), mine.RecentPlans);
        });
    }

    [Fact]
    public void AFileWithTheSameTimeAndLengthIsNotReadAgain()
    {
        WithRecentPlans([Plan("a")], mine =>
        {
            var path = AppSettingsService.SettingsFilePath;
            var time = File.GetLastWriteTimeUtc(path);

            // Same length, and the time it had.
            Write([Plan("b")]);
            File.SetLastWriteTimeUtc(path, time);
            AppSettingsService.ReloadRecentPlans(mine);
            Assert.Equal(Plans("a"), mine.RecentPlans);

            File.SetLastWriteTimeUtc(path, time.AddSeconds(1));
            AppSettingsService.ReloadRecentPlans(mine);
            Assert.Equal(Plans("b"), mine.RecentPlans);
        });
    }

    /// <summary>A save merges the other copy's plans into the file, not into this one's list.</summary>
    [Fact]
    public void APlanTheOtherCopyOpenedBeforeThisOnesSaveIsStillReadAgain()
    {
        WithRecentPlans([Plan("a")], mine =>
        {
            AppSettingsService.ReloadRecentPlans(mine);
            OtherOpens("x");
            Open(mine, "b");

            AppSettingsService.ReloadRecentPlans(mine);

            Assert.Equal(Plans("b", "x", "a"), mine.RecentPlans);
        });
    }

    // ── plumbing ──────────────────────────────────────────────────────────

    private static void WithRecentPlans(List<string> start, Action<AppSettings> body)
    {
        var path = AppSettingsService.SettingsFilePath;
        try
        {
            AppSettingsService.Invalidate();
            File.WriteAllText(path, "{}");
            Write(start);
            body(AppSettingsService.Load());
        }
        finally
        {
            File.Delete(path);
            AppSettingsService.Invalidate();
        }
    }

    private static string Plan(string name) =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"issue957-{name}.sqlplan"));

    private static List<string> Plans(params string[] names) => names.Select(Plan).ToList();

    /// <summary>What this instance does when it opens a plan.</summary>
    private static void Open(AppSettings mine, string name)
    {
        AppSettingsService.AddRecentPlan(mine, Plan(name));
        AppSettingsService.Save(mine);
    }

    /// <summary>What the other instance's save leaves behind when it opens a plan.</summary>
    private static void OtherOpens(string name)
    {
        var list = OnDisk();
        list.Remove(Plan(name));
        list.Insert(0, Plan(name));
        Write(list.Take(10).ToList());
    }

    private static void Write(List<string> list)
    {
        var path = AppSettingsService.SettingsFilePath;
        var onDisk = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        onDisk["recent_plans"] = new JsonArray(list.Select(p => (JsonNode?)p).ToArray());
        File.WriteAllText(path, onDisk.ToJsonString());
    }

    private static List<string> OnDisk() =>
        JsonNode.Parse(File.ReadAllText(AppSettingsService.SettingsFilePath))!["recent_plans"]?
            .AsArray().Select(n => (string)n!).ToList() ?? [];
}
