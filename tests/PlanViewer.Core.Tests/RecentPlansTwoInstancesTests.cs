using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #957: two instances share appsettings.json, and the one that saved last put its own Recent
/// Plans list over the other's.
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
        WithRecentPlans([], mine =>
        {
            Write([Plan("a").ToUpperInvariant(), Plan("x")]);

            Open(mine, "a");

            Assert.Equal(Plans("a", "x"), OnDisk());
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
