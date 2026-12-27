using System.Net;
using System.Text;
using PlanViewer.Core.Output;
using PlanViewer.Web.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The web client's share service, run against a stub HTTP handler, so nothing goes to the real
/// server. The service source is compiled into this project (see the csproj) because the Blazor
/// WASM project is not referenced here.
/// </summary>
public class PlanShareServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _respond;

        public StubHandler(Func<HttpResponseMessage> respond) => _respond = respond;

        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public Dictionary<string, string> Headers { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Copied here because the service disposes the request when the call returns
            Method = request.Method;
            Uri = request.RequestUri;
            foreach (var header in request.Headers)
                Headers[header.Key] = string.Join(",", header.Value);
            return Task.FromResult(_respond());
        }
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body = "", string contentType = "application/json")
    {
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };
    }

    private static Task<PlanShareResult> Share(StubHandler handler)
    {
        var service = new PlanShareService(new HttpClient(handler));
        return service.ShareAsync(new AnalysisResult(), "text report", ttlDays: 7);
    }

    [Fact]
    public async Task Share_ReturnsTheIdAndDeleteToken()
    {
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, """{"id":"abc12345","delete_token":"0123abcd","expires_at":"2026-10-05"}"""));

        var result = await Share(handler);

        Assert.Equal("abc12345", result.Id);
        Assert.Equal("0123abcd", result.DeleteToken);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal($"{PlanShareService.ApiBase}/api/share", handler.Uri!.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.InsufficientStorage, "Plan sharing is full right now. Please try again later.")]
    [InlineData(HttpStatusCode.TooManyRequests, "Daily sharing limit reached for your network. Please try again tomorrow.")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Plan sharing has reached today's overall limit. Please try again tomorrow.")]
    [InlineData(HttpStatusCode.BadRequest, "The request body must be a JSON object.")]
    // Server text wins over the built-in 413 message below
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "Plans this large can't be shared.")]
    public async Task Share_ShowsTheErrorTextTheServerSent(HttpStatusCode status, string error)
    {
        var handler = new StubHandler(() => Reply(status, $$"""{"error":"{{error}}"}"""));

        var ex = await Assert.ThrowsAsync<PlanShareException>(() => Share(handler));

        Assert.Equal(error, ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "<html><body>502 Bad Gateway</body></html>", "text/html")]
    [InlineData(HttpStatusCode.TooManyRequests, "", "application/json")]
    [InlineData(HttpStatusCode.InsufficientStorage, """{"message":"no error property"}""", "application/json")]
    [InlineData(HttpStatusCode.InsufficientStorage, """{"error":5}""", "application/json")]
    [InlineData(HttpStatusCode.InsufficientStorage, """{"error":"  "}""", "application/json")]
    [InlineData(HttpStatusCode.BadRequest, """["error"]""", "application/json")]
    public async Task Share_FallsBackToTheStatusCode_WhenTheReplyHasNoErrorText(HttpStatusCode status, string body, string contentType)
    {
        var handler = new StubHandler(() => Reply(status, body, contentType));

        var ex = await Assert.ThrowsAsync<PlanShareException>(() => Share(handler));

        Assert.Equal($"Share failed: server returned {(int)status}", ex.Message);
    }

    // nginx refuses an oversized upload with its own HTML page, and Kestrel with an empty body
    [Theory]
    [InlineData("<html><head><title>413 Request Entity Too Large</title></head><body><center><h1>413 Request Entity Too Large</h1></center><hr><center>nginx</center></body></html>", "text/html")]
    [InlineData("", "application/json")]
    public async Task Share_ExplainsTheSizeLimit_WhenTheUploadIsTooLarge(string body, string contentType)
    {
        var handler = new StubHandler(() => Reply(HttpStatusCode.RequestEntityTooLarge, body, contentType));

        var ex = await Assert.ThrowsAsync<PlanShareException>(() => Share(handler));

        Assert.Equal("This plan is too large to share. The limit is 10 MB.", ex.Message);
    }

    private static Task<PlanShareResult> ShareText(StubHandler handler, string text)
    {
        var service = new PlanShareService(new HttpClient(handler));
        return service.ShareAsync(new AnalysisResult(), text, ttlDays: 7);
    }

    // The proxy in front of the server refuses a body over the limit with a reply the browser hides,
    // so the client measures first and sends nothing
    [Fact]
    public async Task Share_SendsNothing_WhenThePayloadIsOverTheLimit()
    {
        var calls = 0;
        var handler = new StubHandler(() => { calls++; return Reply(HttpStatusCode.OK, """{"id":"abc12345","delete_token":"0123abcd"}"""); });

        var ex = await Assert.ThrowsAsync<PlanShareException>(() => ShareText(handler, new string('a', PlanShareService.MaxShareBytes + 1)));

        Assert.Equal("This plan is too large to share. The limit is 10 MB.", ex.Message);
        Assert.Equal(0, calls);
    }

    // 6 million two-byte characters are fewer than 10 million characters but over 10 MiB as UTF-8
    [Fact]
    public async Task Share_MeasuresTheLimitInUtf8Bytes_NotCharacters()
    {
        var calls = 0;
        var handler = new StubHandler(() => { calls++; return Reply(HttpStatusCode.OK, """{"id":"abc12345","delete_token":"0123abcd"}"""); });

        var ex = await Assert.ThrowsAsync<PlanShareException>(() => ShareText(handler, new string('\u00e9', 6_000_000)));

        Assert.Equal(PlanShareService.TooLargeMessage, ex.Message);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Share_SendsAPayloadUnderTheLimit()
    {
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, """{"id":"abc12345","delete_token":"0123abcd"}"""));

        var result = await ShareText(handler, new string('a', PlanShareService.MaxShareBytes - 65536));

        Assert.Equal("abc12345", result.Id);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw _exception;
    }

    // A browser fetch that gets no usable reply throws with no status, and its text is the browser's own
    [Fact]
    public async Task Share_ShowsAPlainMessage_WhenTheServiceCannotBeReached()
    {
        var handler = new ThrowingHandler(new HttpRequestException("TypeError: Failed to fetch"));
        var service = new PlanShareService(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<PlanShareException>(() => service.ShareAsync(new AnalysisResult(), "text report", ttlDays: 7));

        Assert.Equal("The share service could not be reached. Try again later.", ex.Message);
        Assert.DoesNotContain("Failed to fetch", ex.Message);
    }

    [Fact]
    public async Task Delete_SendsTheTokenInAHeader_NotInTheUrl()
    {
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK));
        var service = new PlanShareService(new HttpClient(handler));

        Assert.True(await service.DeleteAsync("abc12345", "0123456789abcdef0123456789abcdef"));

        Assert.Equal(HttpMethod.Delete, handler.Method);
        Assert.Equal($"{PlanShareService.ApiBase}/api/plans/abc12345", handler.Uri!.ToString());
        Assert.Equal("0123456789abcdef0123456789abcdef", handler.Headers["X-Delete-Token"]);
    }

    [Fact]
    public async Task Delete_ThrowsTheUserFacingMessage_WhenTheServerRefuses()
    {
        var handler = new StubHandler(() => Reply(HttpStatusCode.TooManyRequests));
        var service = new PlanShareService(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<PlanShareException>(() => service.DeleteAsync("abc12345", "token"));

        Assert.Equal("Failed to delete shared plan.", ex.Message);
    }

    // Expired or already removed: there is nothing left to delete, so the page can drop the link (#882)
    [Fact]
    public async Task Delete_SaysWhenTheShareWasAlreadyGone()
    {
        var handler = new StubHandler(() => Reply(HttpStatusCode.NotFound));
        var service = new PlanShareService(new HttpClient(handler));

        Assert.False(await service.DeleteAsync("abc12345", "token"));
        Assert.Equal(HttpMethod.Delete, handler.Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAndLoad_ShowTheShareMessage_WhenTheServiceCannotBeReached(bool timedOut)
    {
        Exception failure = timedOut ? new TaskCanceledException() : new HttpRequestException("TypeError: Failed to fetch");
        var service = new PlanShareService(new HttpClient(new ThrowingHandler(failure)));

        var delete = await Assert.ThrowsAsync<PlanShareException>(() => service.DeleteAsync("abc12345", "token"));
        var load = await Assert.ThrowsAsync<PlanShareException>(() => service.LoadAsync("abc12345"));

        Assert.Equal(PlanShareService.UnreachableMessage, delete.Message);
        Assert.Equal(PlanShareService.UnreachableMessage, load.Message);
    }

    // A proxy's or captive portal's page sent with a success status, or JSON of some other shape
    [Theory]
    [InlineData("<!DOCTYPE html><html><body>Sign in</body></html>")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"id\":1,\"delete_token\":2,\"result\":3,\"text\":4}")]
    [InlineData("{\"result\":null,\"text\":null}")]
    [InlineData("{\"id\":null,\"delete_token\":null}")]
    [InlineData("{\"id\":\"\",\"delete_token\":\"\"}")]
    public async Task ShareAndLoad_ShowAPlainMessage_WhenTheReplyCannotBeRead(string body)
    {
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, body, "text/html"));

        var share = await Assert.ThrowsAsync<PlanShareException>(() => Share(handler));
        var load = await Assert.ThrowsAsync<PlanShareException>(() => new PlanShareService(new HttpClient(handler)).LoadAsync("abc12345"));

        Assert.Equal("Failed to share the plan. Try again later.", share.Message);
        Assert.Equal("Failed to load shared plan.", load.Message);
    }
}
