using System.ComponentModel;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using Repl;
using Repl.Mcp;

namespace PlanViewer.Cli.ReplSurface;

public sealed class PlanReplModule(IPlanCatalog catalog, PlanOperations operations) : IReplModule
{
    private const string OpenUsage = "Usage: plan open <file.sqlplan>";

    private const string PlanUsage =
        "Usage: plan list, plan open <file.sqlplan>, "
        + "plan <id> summary|warnings|expensive-operators|operators|missing-indexes|close";

    public void Map(IReplMap map)
    {
        map.Map("open", () => Results.Error("usage", "Give the file to open. Usage: open <file.sqlplan>"))
            .Hidden();

        map.Map(
                "open {path}",
                [Description("Open a .sqlplan file and enter its plan context")]
        (string path, CancellationToken cancellationToken, IMcpClientRoots? roots = null) =>
                    OpenAsync(path, roots, cancellationToken))
            .WithDescription("Open a SQL Server execution plan");

        map.Context("plan", plan =>
        {
            plan.Map("list", () => catalog.GetAllSessions())
                .WithDescription("List plans loaded in this process")
                .ReadOnly();

            plan.Map("open", () => Results.Error("usage", "Give the file to open. " + OpenUsage))
                .Hidden();

            plan.Map(
                    "open {path}",
                    [Description("Open a .sqlplan file and enter its plan context")]
            (string path, CancellationToken cancellationToken, IMcpClientRoots? roots = null) =>
                        OpenAsync(path, roots, cancellationToken))
                .WithDescription(
                    "Open a SQL Server execution plan. "
                    + "If the client's roots list is empty or has no file root, every path is refused.");

            plan.Context(
                "{id}",
                scope =>
                {
                    scope.Map("summary", (string id) => Execute(() => operations.GetSummary(id)))
                        .WithDescription("Show a concise plan summary. " + CollectedTextNotice.Sentence)
                        .ReadOnly();

                    scope.Map(
                            "warnings",
                            (string id, CancellationToken cancellationToken,
                                [Description("Critical, Warning, or Info")] string? severity = null) =>
                                Execute(() => operations.GetWarnings(id, severity, cancellationToken)))
                        .WithDescription("List plan warnings, optionally filtered by severity. " + CollectedTextNotice.Sentence)
                        .ReadOnly();

                    scope.Map(
                            "expensive-operators",
                            (string id, CancellationToken cancellationToken,
                                [Description("Number of operators to return (1-100)")] int top = 10) =>
                                Execute(() => operations.GetExpensiveOperators(id, top, cancellationToken)))
                        .WithDescription("List the most expensive operators (cost for estimated plans; own time, children subtracted, for actual plans). " + CollectedTextNotice.Sentence)
                        .ReadOnly();

                    scope.Map(
                            "operators",
                            (string id, CancellationToken cancellationToken,
                                [Description("Number of operators to return (1-100)")] int top = 10) =>
                                Execute(() => operations.GetExpensiveOperators(id, top, cancellationToken)))
                        .WithDescription("Alias for expensive-operators")
                        .ReadOnly();

                    scope.Map(
                            "missing-indexes",
                            (string id, CancellationToken cancellationToken) =>
                                Execute(() => operations.GetMissingIndexes(id, cancellationToken)))
                        .WithDescription("List missing-index suggestions. " + CollectedTextNotice.Sentence)
                        .ReadOnly();

                    scope.Map("close", (string id) => Close(id))
                        .WithDescription("Close this in-memory plan session");
                },
                // An empty string passes. Any other text is the message the caller sees, and
                // an unknown subcommand lands here too, read as a plan id.
                validation: (string id, IMcpClientRoots? roots = null) => catalog.GetSession(id) is not null
                    ? ""
                    : UnknownPlanId(id, fromMcp: roots is not null));
        });
    }

    // An MCP client calls tools and cannot type a command, so it is told tool names.
    private static string UnknownPlanId(string id, bool fromMcp) => fromMcp
        ? $"'{id}' is not the id of an open plan. Call plan_list to see the open plans, or plan_open to open a .sqlplan file."
        : $"'{id}' is not a plan command or the id of an open plan. {PlanUsage}";

    // The answer to the client does not say why its roots could not be read. This does. Standard
    // error, because standard output carries the protocol.
    internal TextWriter ErrorLog { get; init; } = Console.Error;

    internal async Task<object> OpenAsync(
        string path,
        IMcpClientRoots? roots,
        CancellationToken cancellationToken,
        TimeSpan? rootsTimeout = null)
    {
        try
        {
            PlanSessionSummary opened;
            if (roots is null)
            {
                opened = await operations.OpenAsync(path, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                opened = await operations.OpenOwnedStreamAsync(
                    async token =>
                    {
                        var authorized = await McpPlanPathPolicy
                            .OpenAsync(path, roots, token, rootsTimeout)
                            .ConfigureAwait(false);
                        return (authorized.Stream, authorized.Label, (IAsyncDisposable)authorized);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            return Results.NavigateTo($"plan {opened.SessionId}", opened);
        }
        catch (UnauthorizedAccessException ex)
        {
            // With client roots, never say whether a file outside them exists.
            return roots is null
                ? Results.Error("file_error", ex.Message)
                : Results.Error("path_not_allowed", McpPlanPathPolicy.RefusedMessage);
        }
        catch (TimeoutException ex)
        {
            return Results.Error("roots_timeout", ex.Message);
        }
        catch (McpClientRootsUnavailableException ex)
        {
            ErrorLog.WriteLine(TerminalText.Safe(ex.ToString()));
            return Results.Error("roots_unavailable", ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            return roots is null
                ? Results.NotFound(ex.Message)
                : Results.NotFound("Plan file was not found within the allowed roots.");
        }
        catch (IOException ex)
        {
            return roots is null
                ? Results.Error("file_error", ex.Message)
                : Results.Error("file_error", "Plan file could not be read within the allowed roots.");
        }
        catch (ArgumentException ex)
        {
            return roots is null
                ? Results.Error("invalid_path", ex.Message)
                : Results.Error("invalid_path", "Plan path is invalid.");
        }
        catch (InvalidDataException ex)
        {
            return Results.Error("invalid_plan", ex.Message);
        }
        catch (PlanTooLargeException ex)
        {
            return Results.Error("plan_too_large", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Error("session_limit", ex.Message);
        }
    }

    private object Close(string id)
    {
        if (!operations.Close(id))
            return Results.NotFound("Plan session was not found.");

        return Results.NavigateTo("plan", new PlanCloseResult { SessionId = id, Closed = true });
    }

    private static object Execute<T>(Func<T> operation)
        where T : notnull
    {
        try
        {
            return operation();
        }
        catch (ArgumentException ex)
        {
            return Results.Error("invalid_argument", ex.Message);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound("Plan session was not found.");
        }
        catch (InvalidOperationException ex)
        {
            return Results.Error("server_busy", ex.Message);
        }
    }
}
