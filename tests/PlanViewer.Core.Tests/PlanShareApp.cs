using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using PlanShare;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The share server, started in memory with its database in a temp folder. The limits are passed the
/// way an operator would set them, as PlanShare:* settings, so a test can use a 1 KB budget instead of
/// uploading 100 MB. The type argument is only a way to name the server's assembly.
/// </summary>
internal sealed class PlanShareApp : WebApplicationFactory<UploadBudget>
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "planshare-app-" + Guid.NewGuid().ToString("N"));
    private readonly long? _maxDatabaseBytes;
    private readonly long? _dailyUploadBytes;
    private readonly long? _globalDailyUploadBytes;
    private readonly long? _globalLongDailyUploadBytes;
    private readonly int? _maxConcurrentShares;
    private readonly long? _dailyEventLimit;
    private readonly long? _longDailyUploadBytes;
    private readonly long? _clientDailyEventLimit;
    private readonly bool _dropContentLength;

    /// <param name="dropContentLength">
    /// Hides the request's Content-Length from the server, as for a chunked upload. The test client
    /// works out a length for every body it sends, so this is the only way to send one without.
    /// </param>
    public PlanShareApp(long? maxDatabaseBytes = null, long? dailyUploadBytes = null, bool dropContentLength = false, long? globalDailyUploadBytes = null,
        long? globalLongDailyUploadBytes = null, int? maxConcurrentShares = null, long? dailyEventLimit = null,
        long? longDailyUploadBytes = null, long? clientDailyEventLimit = null)
    {
        _longDailyUploadBytes = longDailyUploadBytes;
        _clientDailyEventLimit = clientDailyEventLimit;
        _globalLongDailyUploadBytes = globalLongDailyUploadBytes;
        _maxConcurrentShares = maxConcurrentShares;
        _dailyEventLimit = dailyEventLimit;
        _dropContentLength = dropContentLength;
        _maxDatabaseBytes = maxDatabaseBytes;
        _dailyUploadBytes = dailyUploadBytes;
        _globalDailyUploadBytes = globalDailyUploadBytes;
    }

    /// <summary>Set once the server starts reading the body of a request that carries <see cref="HoldBodyHeader"/>.</summary>
    public TaskCompletionSource HeldBodyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Let the held body's first read go on. Hold stays on until a test sets this.</summary>
    public TaskCompletionSource HeldBodyRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// A request with this header has its body stalled at the first read, until <see cref="HeldBodyRelease"/>
    /// is set: the way to leave the server in the middle of a share, holding whatever it holds then.
    /// </summary>
    public const string HoldBodyHeader = "X-Test-Hold-Body";

    public string DbPath => Path.Combine(_dataDir, "plans.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("PlanShare:DataDir", _dataDir);
        if (_maxDatabaseBytes is { } max)
            builder.UseSetting("PlanShare:MaxDatabaseBytes", max.ToString());
        if (_dailyUploadBytes is { } budget)
            builder.UseSetting("PlanShare:DailyUploadBytes", budget.ToString());
        if (_globalDailyUploadBytes is { } global)
            builder.UseSetting("PlanShare:GlobalDailyUploadBytes", global.ToString());
        if (_globalLongDailyUploadBytes is { } globalLong)
            builder.UseSetting("PlanShare:GlobalLongDailyUploadBytes", globalLong.ToString());
        if (_longDailyUploadBytes is { } clientLong)
            builder.UseSetting("PlanShare:LongDailyUploadBytes", clientLong.ToString());
        if (_clientDailyEventLimit is { } clientEvents)
            builder.UseSetting("PlanShare:ClientDailyEventLimit", clientEvents.ToString());
        if (_maxConcurrentShares is { } slots)
            builder.UseSetting("PlanShare:MaxConcurrentShares", slots.ToString());
        if (_dailyEventLimit is { } events)
            builder.UseSetting("PlanShare:DailyEventLimit", events.ToString());

        // The in-memory server has no remote address. Production sits behind nginx on loopback, and the
        // server only believes X-Forwarded-For from loopback, so give every request a loopback peer.
        // Tests then pick their client address the way nginx does, with X-Forwarded-For.
        builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(new LoopbackPeer(_dropContentLength, this)));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;
        // The server's pooled connections keep plans.db open, which stops the delete on Windows
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>A request as nginx would forward it: from loopback, with the caller in X-Forwarded-For.</summary>
    public static HttpRequestMessage Request(HttpMethod method, string url, string clientAddress, string? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Forwarded-For", clientAddress);
        if (body is not null)
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        return request;
    }

    public long Count(string table)
    {
        using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)cmd.ExecuteScalar()!;
    }

    private sealed class LoopbackPeer(bool dropContentLength, PlanShareApp owner) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
                if (dropContentLength)
                    context.Request.ContentLength = null;
                if (context.Request.Headers.ContainsKey(HoldBodyHeader))
                    context.Request.Body = new HeldBody(context.Request.Body, owner.HeldBodyStarted, owner.HeldBodyRelease.Task);
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class HeldBody(Stream inner, TaskCompletionSource started, Task release) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
