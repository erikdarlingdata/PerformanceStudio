using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PlanViewer.Core.Output;

namespace PlanViewer.Web.Services;

/// <summary>Result of uploading a plan analysis to the share server.</summary>
public record PlanShareResult(string? Id, string? DeleteToken);

/// <summary>A shared plan analysis fetched back from the share server.</summary>
public record SharedPlan(AnalysisResult? Result, string? Text);

/// <summary>
/// Thrown when the share server returns a non-success response. The message is
/// already user-facing, so callers can surface it directly.
/// </summary>
public sealed class PlanShareException : Exception
{
    public PlanShareException(string message) : base(message) { }
}

/// <summary>
/// Talks to the public plan-share API (upload / fetch / delete). Pulled out of
/// Index.razor so the page no longer news up an <see cref="HttpClient"/> per call
/// and the HTTP/JSON plumbing is testable in isolation. UI concerns (clipboard,
/// state, error display) stay in the component.
/// </summary>
public interface IPlanShareService
{
    Task<PlanShareResult> ShareAsync(AnalysisResult result, string text, int ttlDays);
    /// <summary>False when the server had no such share: it has expired or is already gone.</summary>
    Task<bool> DeleteAsync(string shareId, string deleteToken);
    Task<SharedPlan> LoadAsync(string id);
}

public sealed class PlanShareService : IPlanShareService
{
    public const string ApiBase = "https://stats.erikdarling.com";

    /// <summary>
    /// The largest request body the share server takes: 10 MiB. It mirrors the server's own body
    /// limit (Kestrel in server/PlanShare/Program.cs) and the proxy in front of it. The proxy
    /// refuses a larger body before the app sees it, and its refusal carries no cross-origin
    /// header, so the browser hides it and shows only a network error. The client therefore
    /// measures the payload itself and sends nothing when it is over this size.
    /// </summary>
    public const int MaxShareBytes = 10 * 1024 * 1024;

    public const string TooLargeMessage = "This plan is too large to share. The limit is 10 MB.";
    public const string UnreachableMessage = "The share service could not be reached. Try again later.";

    /* For a reply that can't be understood, such as a proxy's or captive portal's HTML page sent
       with a success status. The exception text says nothing to a user. */
    public const string ShareFailedMessage = "Failed to share the plan. Try again later.";
    public const string LoadFailedMessage = "Failed to load shared plan.";
    public const string DeleteFailedMessage = "Failed to delete shared plan.";

    /* A 404 can also come from something in front of the service, so say what was answered
       rather than report a delete. */
    public const string AlreadyGoneMessage = "The share was already gone or expired.";

    private readonly HttpClient _http;

    public PlanShareService(HttpClient http) => _http = http;

    public async Task<PlanShareResult> ShareAsync(AnalysisResult result, string text, int ttlDays)
    {
        /* AnalysisJson.Wire, not default options: this serializes an AnalysisResult, and #431's
           depth ceiling exists for "every writer of this object". Default MaxDepth is 64, an
           operator costs two JSON levels, so sharing a plan ~30 operators deep threw an "object
           cycle" JsonException here while the same analysis rendered fine everywhere else. */
        string payload;
        try
        {
            payload = JsonSerializer.Serialize(new
            {
                result = result,
                text = text,
                ttl_days = ttlDays
            }, AnalysisJson.Wire);
        }
        catch (JsonException)
        {
            /* #589: an analysis has no cycles, so the "object cycle" JsonException here is the
               depth limit. Only this call maps to TooDeepMessage: a reply that isn't JSON also
               throws JsonException below, and that has nothing to do with depth. */
            throw new PlanShareException($"Share failed. {AnalysisJson.TooDeepMessage}");
        }
        if (Encoding.UTF8.GetByteCount(payload) > MaxShareBytes)
            throw new PlanShareException(TooLargeMessage);

        var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await ReachAsync(() => _http.PostAsync($"{ApiBase}/api/share", content));

        if (!response.IsSuccessStatusCode)
            throw new PlanShareException(await ShareFailureMessageAsync(response));

        var json = await response.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var id = doc.RootElement.GetProperty("id").GetString();
            var deleteToken = doc.RootElement.GetProperty("delete_token").GetString();
            // Without both, the page would copy a dead link or show no way to delete the share
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(deleteToken))
                throw new PlanShareException(ShareFailedMessage);
            return new PlanShareResult(id, deleteToken);
        }
        catch (Exception ex) when (IsBadReply(ex))
        {
            throw new PlanShareException(ShareFailedMessage);
        }
    }

    private static async Task<HttpResponseMessage> ReachAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            return await send();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            /* No status means no reply reached the page: the server is down, the network is out,
               or the browser blocked the reply (a proxy error page has no cross-origin header).
               The exception text is the browser's own ("TypeError: Failed to fetch"), which tells
               a user nothing. */
            throw new PlanShareException(UnreachableMessage);
        }
        catch (TaskCanceledException)
        {
            // HttpClient's timeout. Nothing here cancels a request itself.
            throw new PlanShareException(UnreachableMessage);
        }
    }

    // Not JSON, or JSON without the expected members or types
    private static bool IsBadReply(Exception ex) =>
        ex is JsonException or KeyNotFoundException or InvalidOperationException;

    /* The server explains a refusal (store full, daily limit, bad request) as {"error": "..."} in
       a message meant for the user, so show that text. A reply without it, such as an HTML error
       page from the proxy in front of the server, gets the generic message with the status code.
       A 413 is the exception: a reply that reaches the page can still be a 413 without JSON (the
       limit is in server/PlanShare/Program.cs), and "server returned 413" explains nothing. */
    private static async Task<string> ShareFailureMessageAsync(HttpResponseMessage response)
    {
        try
        {
            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(error.GetString()))
            {
                return error.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Not JSON, so there is no server text to show
        }
        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
            return TooLargeMessage;
        return $"Share failed: server returned {(int)response.StatusCode}";
    }

    public async Task<bool> DeleteAsync(string shareId, string deleteToken)
    {
        /* The token goes in a header, not the query string: the proxy writes every request URL to
           its access log, and a ?token= there is a working delete link for anyone who reads the log. */
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{ApiBase}/api/plans/{Uri.EscapeDataString(shareId)}");
        request.Headers.Add("X-Delete-Token", deleteToken);
        var response = await ReachAsync(() => _http.SendAsync(request));
        // 404: the share has expired or is already gone, which is what Delete was asked for.
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        if (!response.IsSuccessStatusCode)
            throw new PlanShareException(DeleteFailedMessage);
        return true;
    }

    public async Task<SharedPlan> LoadAsync(string id)
    {
        var response = await ReachAsync(() => _http.GetAsync($"{ApiBase}/api/plans/{Uri.EscapeDataString(id)}"));
        if (!response.IsSuccessStatusCode)
        {
            throw new PlanShareException(response.StatusCode == HttpStatusCode.NotFound
                ? "This shared plan has expired or does not exist."
                : $"Failed to load shared plan: {(int)response.StatusCode}");
        }

        var json = await response.Content.ReadAsStringAsync();
        /* Reading a share hits the default 64 ceiling twice — JsonDocumentOptions and
           JsonSerializerOptions each carry their own MaxDepth — so a deep plan that ShareAsync
           could now write would still fail to load without both raised. A share must never be
           writable but not readable. */
        try
        {
            using var doc = JsonDocument.Parse(json, AnalysisJson.Document);
            var root = doc.RootElement;
            var result = JsonSerializer.Deserialize<AnalysisResult>(root.GetProperty("result").GetRawText(), AnalysisJson.Wire);
            var text = root.GetProperty("text").GetString();
            return new SharedPlan(result ?? throw new PlanShareException(LoadFailedMessage), text);
        }
        catch (Exception ex) when (IsBadReply(ex))
        {
            throw new PlanShareException(LoadFailedMessage);
        }
    }
}
