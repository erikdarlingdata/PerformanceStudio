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

    [Fact]
    public async Task Event_OneClientPastItsDailyLimit_IsDropped_WhileAnotherClientIsStillCounted()
    {
        using var app = new PlanShareApp(clientDailyEventLimit: 2);
        var http = app.CreateClient();

        for (var i = 0; i < 4; i++)
        {
            var (status, _) = await Send(http, "/api/event", "203.0.113.1", """{"path":"/"}""");
            Assert.Equal(HttpStatusCode.OK, status);
        }
        await Send(http, "/api/event", "203.0.113.2", """{"path":"/"}""");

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
    public void StoreLimit_HoldsEverythingTheBudgetsLetIn_WithTenPercentToSpare()
    {
        // The worst case: every daily budget used every day, for as long as each kind of row is kept
        Assert.True(ShareLimits.WorstCaseStoreBytes * 1.1 <= StorageCheck.DefaultMaxBytes,
            $"worst case {ShareLimits.WorstCaseStoreBytes} bytes, limit {StorageCheck.DefaultMaxBytes}");
    }

    [Fact]
    public void StoreLimit_LeavesRoomForTheNightlyDumpsAndDeployCopiesOnTheSameDisk()
    {
        // The store, 14 nightly dumps at 82 percent of its size each (random printable text compresses no
        // better) and 3 uncompressed deploy copies must fit in 28 GiB
        var onDisk = StorageCheck.DefaultMaxBytes * (1 + 14 * 0.82 + 3);
        Assert.True(onDisk <= 28d * 1024 * 1024 * 1024, $"{onDisk / (1024d * 1024 * 1024):F1} GiB");
    }

    [Fact]
    public void Budgets_AGlobalBudgetIsSeveralClientsWorth_SoOneClientCannotSpendItAlone()
    {
        // One client takes at most a third of the global short budget and a third of the long one
        Assert.True(ShareLimits.ClientDailyBytes * 3 <= ShareLimits.GlobalDailyBytes);
        Assert.True(ShareLimits.ClientLongDailyBytes * 3 <= ShareLimits.GlobalLongDailyBytes);
        Assert.True(ShareLimits.ClientDailyEvents * 10 <= ShareLimits.GlobalDailyEvents);
    }

    [Fact]
    public void Budgets_ALongLivedClientBudget_IsAtLeastOneMiB_AboveTheLargestLongLivedShareSeen()
    {
        const long largestLongLivedShareSeen = 589 * 1024;
        Assert.True(ShareLimits.ClientLongDailyBytes >= 1024 * 1024);
        Assert.True(ShareLimits.ClientLongDailyBytes > largestLongLivedShareSeen);
    }

    [Fact]
    public void Budgets_AShortLivedClientBudget_HoldsOneBodyOfTheLargestSizeTheServerReads()
    {
        Assert.True(ShareLimits.ClientDailyBytes > 10L * 1024 * 1024);
    }

    [Fact]
    public async Task Share_TheLargestAcceptedBody_With1DayExpiry_IsAcceptedForAFreshClient()
    {
        using var app = new PlanShareApp();
        const string prefix = "{\"result\":{},\"ttl_days\":1,\"text\":\"";
        const string tail = "\"}";
        var fill = 10 * 1024 * 1024 - prefix.Length - tail.Length;
        var body = prefix + new string('a', fill) + tail;
        Assert.Equal(10 * 1024 * 1024, Encoding.UTF8.GetByteCount(body));

        var (status, _) = await Send(app.CreateClient(), "/api/share", Caller, body);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, app.Count("plans"));
    }

    [Fact]
    public void StoreLimit_IsTheLimitTheSumsInTheComment_AreWrittenFor()
    {
        Assert.Equal(365, ShareLimits.MaxTtlDays);
        Assert.Equal(1800L * 1024 * 1024, StorageCheck.DefaultMaxBytes);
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
                "Sharing for more than 7 days has reached today's overall limit. Please choose an expiry of 7 days or less, or try again tomorrow.",
                ErrorText(reply));
            Assert.Equal(0, app.Count("plans"));
        }
    }

    [Fact]
    public async Task Share_LongLivedBudgetSpent_StillAcceptsShortShares_AndARefusedLongShareGivesTheClientChargeBack()
    {
        var charge = ShareLimits.MinShareCharge;
        const string longShare = """{"result":{},"ttl_days":30}""";
        // Each client may send one long share, and all clients together one
        using var app = new PlanShareApp(longDailyUploadBytes: charge, globalLongDailyUploadBytes: charge);
        var http = app.CreateClient();

        var (first, _) = await Send(http, "/api/share", "203.0.113.1", longShare);
        var (refused, _) = await Send(http, "/api/share", "203.0.113.2", longShare);
        // Had the refusal kept its client charge, this would be a client 429
        var (refusedAgain, _) = await Send(http, "/api/share", "203.0.113.2", longShare);
        var (shortShare, _) = await Send(http, "/api/share", "203.0.113.2", SmallShare);

        Assert.Equal(HttpStatusCode.OK, first);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refusedAgain);
        Assert.Equal(HttpStatusCode.OK, shortShare);
        Assert.Equal(2, app.Count("plans"));
    }

    [Fact]
    public async Task Share_OneClient_CannotSpendTheGlobalShortBudget()
    {
        var charge = ShareLimits.MinShareCharge;
        // A client may send two, all clients together five
        using var app = new PlanShareApp(dailyUploadBytes: charge * 2, globalDailyUploadBytes: charge * 5);
        var http = app.CreateClient();

        var (a1, _) = await Send(http, "/api/share", "203.0.113.1", SmallShare);
        var (a2, _) = await Send(http, "/api/share", "203.0.113.1", SmallShare);
        var (a3, reply) = await Send(http, "/api/share", "203.0.113.1", SmallShare);

        Assert.Equal(HttpStatusCode.OK, a1);
        Assert.Equal(HttpStatusCode.OK, a2);
        Assert.Equal(HttpStatusCode.TooManyRequests, a3);
        Assert.Equal("Daily sharing limit reached for your network. Please try again tomorrow.", ErrorText(reply));
        // Other clients still share: the first client left three of the five
        for (var i = 2; i <= 4; i++)
        {
            var (other, _) = await Send(http, "/api/share", $"203.0.113.{i}", SmallShare);
            Assert.Equal(HttpStatusCode.OK, other);
        }
    }

    [Fact]
    public async Task Share_OneClient_CannotSpendTheGlobalLongLivedBudget()
    {
        var charge = ShareLimits.MinShareCharge;
        const string longShare = """{"result":{},"ttl_days":30}""";
        // A client may send one long share, all clients together three
        using var app = new PlanShareApp(longDailyUploadBytes: charge, globalLongDailyUploadBytes: charge * 3);
        var http = app.CreateClient();

        var (a1, _) = await Send(http, "/api/share", "203.0.113.1", longShare);
        var (a2, reply) = await Send(http, "/api/share", "203.0.113.1", longShare);

        Assert.Equal(HttpStatusCode.OK, a1);
        Assert.Equal(HttpStatusCode.TooManyRequests, a2);
        Assert.Equal(
            "Daily limit for sharing more than 7 days reached for your network. Please choose an expiry of 7 days or less, or try again tomorrow.",
            ErrorText(reply));
        for (var i = 2; i <= 3; i++)
        {
            var (other, _) = await Send(http, "/api/share", $"203.0.113.{i}", longShare);
            Assert.Equal(HttpStatusCode.OK, other);
        }
    }

    // --- The charge for a small share ---

    [Fact]
    public async Task Share_ASmallBody_IsChargedTheFloor()
    {
        // The body is under 100 bytes. Charged by length, two would fit in the client's budget.
        using var app = new PlanShareApp(dailyUploadBytes: ShareLimits.MinShareCharge);
        var http = app.CreateClient();

        var (first, _) = await Send(http, "/api/share", Caller, SmallShare);
        var (second, _) = await Send(http, "/api/share", Caller, SmallShare);

        Assert.Equal(HttpStatusCode.OK, first);
        Assert.Equal(HttpStatusCode.TooManyRequests, second);
    }

    [Fact]
    public async Task Share_ASmallBodyRefusedByTheGlobalBudget_GivesBackTheFloorToTheClient()
    {
        var charge = ShareLimits.MinShareCharge;
        // The client may send two, all clients together one
        using var app = new PlanShareApp(dailyUploadBytes: charge * 2, globalDailyUploadBytes: charge);
        var http = app.CreateClient();

        var (first, _) = await Send(http, "/api/share", Caller, SmallShare);
        var (second, _) = await Send(http, "/api/share", Caller, SmallShare);
        // Had the refund been the body length only, the client's budget would be gone: 429
        var (third, _) = await Send(http, "/api/share", Caller, SmallShare);

        Assert.Equal(HttpStatusCode.OK, first);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, third);
    }

    [Fact]
    public async Task Share_ASmallDeclaredLength_IsChecked_AsTheFloor_BeforeTheBodyIsParsed()
    {
        // Budgets just under the floor, and a body of a few bytes that is not JSON: a 400 would mean the
        // length was checked as its own
        using var app = new PlanShareApp(
            globalDailyUploadBytes: ShareLimits.MinShareCharge - 1,
            globalLongDailyUploadBytes: ShareLimits.MinShareCharge - 1);

        var (status, _) = await Send(app.CreateClient(), "/api/share", Caller, "not json at all");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
    }

    // --- The lifetime ---

    [Theory]
    [InlineData(366)]
    [InlineData(1000)]
    public async Task Share_ALifetimeOver365Days_IsShortenedTo365(int ttlDays)
    {
        using var app = new PlanShareApp();
        var before = DateTime.UtcNow;

        var (status, reply) = await Send(app.CreateClient(), "/api/share", Caller, $$"""{"result":{},"ttl_days":{{ttlDays}}}""");

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(reply);
        var expires = doc.RootElement.GetProperty("expires_at").GetString();
        Assert.Contains(expires, new[]
        {
            before.AddDays(365).ToString("yyyy-MM-dd"),
            DateTime.UtcNow.AddDays(365).ToString("yyyy-MM-dd")
        });
    }

    [Theory]
    [InlineData(180)]
    [InlineData(365)]
    public async Task Share_ALongLifetimeUpTo365Days_IsAcceptedAsAsked(int ttlDays)
    {
        using var app = new PlanShareApp();
        var before = DateTime.UtcNow;

        var (status, reply) = await Send(app.CreateClient(), "/api/share", Caller, $$"""{"result":{},"ttl_days":{{ttlDays}}}""");

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(reply);
        var expires = doc.RootElement.GetProperty("expires_at").GetString();
        Assert.Contains(expires, new[]
        {
            before.AddDays(ttlDays).ToString("yyyy-MM-dd"),
            DateTime.UtcNow.AddDays(ttlDays).ToString("yyyy-MM-dd")
        });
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
