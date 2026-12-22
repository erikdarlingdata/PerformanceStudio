using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The dashboard's share figures. They count shares as they are made, so a plan that expires or that
/// its owner deletes stays in them.
/// </summary>
public sealed class PlanShareShareCountTests : IDisposable
{
    private const string Caller = "203.0.113.10";
    private const string SmallShare = """{"result":{},"text":"report","ttl_days":7}""";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "planshare-count-" + Guid.NewGuid().ToString("N"));

    public PlanShareShareCountTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task Share_StaysCounted_AfterItsOwnerDeletesIt()
    {
        using var app = new PlanShareApp();
        var http = app.CreateClient();
        var (id, token) = await ShareOne(http);
        await ShareOne(http);

        using var delete = PlanShareApp.Request(HttpMethod.Delete, $"/api/plans/{id}", Caller);
        delete.Headers.Add("X-Delete-Token", token);
        using var deleted = await http.SendAsync(delete, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        var stats = await Stats(http);
        Assert.Equal(2, stats.Total);
        Assert.Equal(1, stats.Active);
        Assert.Equal([(Day(0), 2L)], stats.Daily);
    }

    [Fact]
    public async Task Share_StaysCounted_AfterTheCleanupRemovesItAsExpired()
    {
        using (var first = new PlanShareApp(dataDir: _dataDir))
        {
            await ShareOne(first.CreateClient());
            Execute("UPDATE plans SET expires_at = '2000-01-01T00:00:00.0000000Z'");
        }

        // The cleanup runs when the server starts
        using var second = new PlanShareApp(dataDir: _dataDir);
        var http = second.CreateClient();
        await WaitForPlans(second, 0);

        var stats = await Stats(http);
        Assert.Equal(1, stats.Total);
        Assert.Equal([(Day(0), 1L)], stats.Daily);
    }

    [Fact]
    public async Task Upgrade_CountsThePlansAlreadyStored_Once()
    {
        // The plans table as the server made it before it counted shares
        Execute("""
            CREATE TABLE plans (
                id TEXT PRIMARY KEY,
                data TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                delete_token TEXT NOT NULL
            );
            """);
        SeedPlan("aaaaaaaa", daysAgo: 0, expiresInDays: 7);
        SeedPlan("bbbbbbbb", daysAgo: 2, expiresInDays: 5);
        // Expired, and not yet removed by the cleanup: it was shared, so it counts
        SeedPlan("cccccccc", daysAgo: 2, expiresInDays: -1);
        // Older than the chart, so only the total has it
        SeedPlan("dddddddd", daysAgo: 40, expiresInDays: 300);

        using (var first = new PlanShareApp(dataDir: _dataDir))
        {
            var http = first.CreateClient();
            await WaitForPlans(first, 3);

            var upgraded = await Stats(http);
            Assert.Equal(4, upgraded.Total);
            Assert.Equal([(Day(2), 2L), (Day(0), 1L)], upgraded.Daily);
        }

        using var second = new PlanShareApp(dataDir: _dataDir);
        var again = second.CreateClient();

        Assert.Equal(4, (await Stats(again)).Total);

        await ShareOne(again);
        var after = await Stats(again);
        Assert.Equal(5, after.Total);
        Assert.Equal([(Day(2), 2L), (Day(0), 2L)], after.Daily);
    }

    [Fact]
    public async Task Share_ThatCannotBeCounted_IsNotStored()
    {
        using var app = new PlanShareApp(dataDir: _dataDir);
        var http = app.CreateClient();
        Execute("CREATE TRIGGER refuse_count BEFORE INSERT ON share_days BEGIN SELECT RAISE(ABORT, 'refused'); END;");

        using var request = PlanShareApp.Request(HttpMethod.Post, "/api/share", Caller, SmallShare);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(0, app.Count("plans"));
    }

    private static string Day(int daysAgo) => DateTime.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-dd");

    private static async Task<(string Id, string Token)> ShareOne(HttpClient http)
    {
        using var request = PlanShareApp.Request(HttpMethod.Post, "/api/share", Caller, SmallShare);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (doc.RootElement.GetProperty("id").GetString()!, doc.RootElement.GetProperty("delete_token").GetString()!);
    }

    private static async Task<(long Total, long Active, (string Day, long Count)[] Daily)> Stats(HttpClient http)
    {
        using var request = PlanShareApp.Request(HttpMethod.Get, "/api/stats", Caller);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var sharing = doc.RootElement.GetProperty("sharing");
        return (
            sharing.GetProperty("total_shared").GetInt64(),
            sharing.GetProperty("active_plans").GetInt64(),
            sharing.GetProperty("daily").EnumerateArray()
                .Select(d => (d.GetProperty("day").GetString()!, d.GetProperty("count").GetInt64()))
                .ToArray());
    }

    /// <summary>The cleanup runs in the background, so wait for it to leave this many plans.</summary>
    private static async Task WaitForPlans(PlanShareApp app, long count)
    {
        for (var attempt = 0; attempt < 200 && app.Count("plans") != count; attempt++)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(count, app.Count("plans"));
    }

    private void SeedPlan(string id, int daysAgo, int expiresInDays)
    {
        var created = DateTime.UtcNow.AddDays(-daysAgo).ToString("o");
        var expires = DateTime.UtcNow.AddDays(expiresInDays).ToString("o");
        Execute($"INSERT INTO plans VALUES ('{id}', '{{}}', '{created}', '{expires}', 'token')");
    }

    private void Execute(string sql)
    {
        // No pooling, so the file is closed again and the folder can be deleted
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_dataDir, "plans.db")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
