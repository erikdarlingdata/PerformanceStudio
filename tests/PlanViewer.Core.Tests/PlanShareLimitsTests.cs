using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PlanShare;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The limits that keep the share server's store and memory bounded: the page-view row limit and
/// referrer length, the cap on share bodies read at once, the store size, and the daily budget for
/// long-lived shares. Each test starts its own server, so the in-memory limits start fresh.
/// </summary>
public class PlanShareLimitsTests
{
    private const string Caller = "203.0.113.10";
    private const string SmallShare = """{"result":{},"text":"report","ttl_days":7}""";

    private static async Task<(HttpStatusCode Status, string Body)> Send(
        HttpClient http, string url, string caller, string body)
    {
        using var request = PlanShareApp.Request(HttpMethod.Post, url, caller, body);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static string ErrorText(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("error").GetString()!;
    }

    private static string?[] StoredReferrers(PlanShareApp app)
    {
        using var conn = new SqliteConnection($"Data Source={app.DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT referrer FROM page_views ORDER BY id";
        using var reader = cmd.ExecuteReader();
        var found = new List<string?>();
        while (reader.Read())
            found.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        return found.ToArray();
    }

    // A host of exactly this many characters, in labels of at most 63
    private static string Host(int length)
    {
        var labels = new List<string>();
        var left = length;
        while (left > 0)
        {
            var take = Math.Min(left, 63);
            // A label needs a dot after it unless it is the last one, so leave room for it
            if (left - take == 1)
                take--;
            labels.Add(new string('a', take));
            left -= take + 1;
        }
        return string.Join('.', labels);
    }

    // --- Page views ---

    [Theory]
    [InlineData(253, true)]
    [InlineData(254, false)]
    [InlineData(2000, false)]
    public async Task Event_ReferrerHostLongerThan253Characters_IsNotStored(int hostLength, bool stored)
    {
        var host = Host(hostLength);
        Assert.Equal(hostLength, host.Length);
        using var app = new PlanShareApp();

        var (status, _) = await Send(app.CreateClient(), "/api/event", Caller, $$"""{"path":"/","referrer":"https://{{host}}/page"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var referrers = StoredReferrers(app);
        Assert.Single(referrers);
        Assert.Equal(stored ? host : null, referrers[0]);
    }

    [Fact]
    public async Task Event_PastTheDailyLimit_IsDroppedWith200_AndStoresNothingMore()
    {
        using var app = new PlanShareApp(dailyEventLimit: 3);
        var http = app.CreateClient();

        for (var i = 0; i < 6; i++)
        {
            var (status, _) = await Send(http, "/api/event", $"203.0.113.{i + 1}", """{"path":"/"}""");
            Assert.Equal(HttpStatusCode.OK, status);
        }

        Assert.Equal(3, app.Count("page_views"));
    }

    // --- Share bodies read at once ---

    [Fact]
    public async Task Share_WhenEveryBodySlotIsTaken_Returns503Busy_AndAcceptsAgainOnceItIsFree()
    {
        using var app = new PlanShareApp(maxConcurrentShares: 1);
        var http = app.CreateClient();
        using var held = PlanShareApp.Request(HttpMethod.Post, "/api/share", "203.0.113.200", SmallShare);
        held.Headers.Add(PlanShareApp.HoldBodyHeader, "1");

        Task<HttpResponseMessage>? heldResponse = null;
        try
        {
            // The server reads this body only after it has taken a slot, and the read does not return
            heldResponse = http.SendAsync(held, TestContext.Current.CancellationToken);
            await app.HeldBodyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            var (status, reply) = await Send(http, "/api/share", "198.51.100.1", SmallShare);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.Equal("Plan sharing is busy right now. Please try again in a moment.", ErrorText(reply));
            Assert.Equal(0, app.Count("plans"));
        }
        finally
        {
            app.HeldBodyRelease.TrySetResult();
        }

        using var finished = await heldResponse!;
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);

        var (after, _) = await Send(http, "/api/share", "198.51.100.250", SmallShare);
        Assert.Equal(HttpStatusCode.OK, after);
    }

    [Fact]
    public async Task Share_BodiesThatFail_GiveTheirSlotBack()
    {
        using var app = new PlanShareApp(maxConcurrentShares: 1);
        var http = app.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            var (bad, _) = await Send(http, "/api/share", $"198.51.100.{i + 1}", "not json at all");
            Assert.Equal(HttpStatusCode.BadRequest, bad);
        }

        var (good, _) = await Send(http, "/api/share", Caller, SmallShare);
        Assert.Equal(HttpStatusCode.OK, good);
    }

    // --- Store size ---

    [Fact]
    public void StoreLimit_LeavesRoomForTheNightlyDumpsOnTheSameDisk()
    {
        // 14 dumps at about 75 percent of the database, the live database and one copy made at
        // deploy time, on a 40 GB disk: the limit must be well under 3 GiB
        Assert.True(StorageCheck.DefaultMaxBytes <= 2L * 1024 * 1024 * 1024);
        Assert.True(StorageCheck.DefaultMaxBytes * (2 + 14 * 0.75) < 30d * 1024 * 1024 * 1024);
    }

    // --- Daily budget by lifetime ---

    [Theory]
    [InlineData(7, HttpStatusCode.OK)]
    [InlineData(8, HttpStatusCode.ServiceUnavailable)]
    [InlineData(365, HttpStatusCode.ServiceUnavailable)]
    public async Task Share_LivingMoreThan7Days_DrawsOnTheSmallerLongLivedBudget(int ttlDays, HttpStatusCode expected)
    {
        // The long-lived budget is spent from the start; the budget for 7 days or fewer is not
        using var app = new PlanShareApp(globalLongDailyUploadBytes: 1);

        var (status, reply) = await Send(app.CreateClient(), "/api/share", Caller, $$"""{"result":{},"ttl_days":{{ttlDays}}}""");

        Assert.Equal(expected, status);
        if (expected == HttpStatusCode.ServiceUnavailable)
        {
            Assert.Equal(
                "Sharing for more than 7 days has reached today's overall limit. Please choose a shorter expiry or try again tomorrow.",
                ErrorText(reply));
            Assert.Equal(0, app.Count("plans"));
        }
    }

    [Fact]
    public async Task Share_LongLivedBudgetSpent_StillAcceptsShortSharesAndDoesNotSpendTheClientAllowance()
    {
        var longShare = """{"result":{},"ttl_days":30}""";
        var size = Encoding.UTF8.GetByteCount(longShare);
        using var app = new PlanShareApp(dailyUploadBytes: size + Encoding.UTF8.GetByteCount(SmallShare), globalLongDailyUploadBytes: size);
        var http = app.CreateClient();

        var (first, _) = await Send(http, "/api/share", Caller, longShare);
        var (refused, _) = await Send(http, "/api/share", Caller, longShare);
        // The refused long share gave its client charge back, so the same client can still send a short one
        var (shortShare, _) = await Send(http, "/api/share", Caller, SmallShare);

        Assert.Equal(HttpStatusCode.OK, first);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused);
        Assert.Equal(HttpStatusCode.OK, shortShare);
        Assert.Equal(2, app.Count("plans"));
    }

    // --- The stats page ---

    [Fact]
    public void Dashboard_LoadsEveryCdnScriptAtAnExactVersionWithAnIntegrityHash()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "server", "PlanShare", "dashboard.html")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var html = File.ReadAllText(Path.Combine(dir!.FullName, "server", "PlanShare", "dashboard.html"));

        var tags = Regex.Matches(html, "<script[^>]*src=\"https://[^\"]*\"[^>]*>")
            .Select(m => m.Value)
            .ToList();

        Assert.NotEmpty(tags);
        foreach (var tag in tags)
        {
            Assert.Matches("src=\"https://cdn\\.jsdelivr\\.net/npm/[^\"@]+@\\d+\\.\\d+\\.\\d+\"", tag);
            Assert.Matches("integrity=\"sha384-[A-Za-z0-9+/]{64}\"", tag);
            Assert.Contains("crossorigin=\"anonymous\"", tag);
        }
    }
}
