using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using PlanViewer.Cli.ReplSurface;

// The MCP spec deprecated the Roots feature (SEP-2577, spec version 2026-07-28), so the SDK's
// Roots types are marked obsolete (MCP9005). The deprecation is advisory: it changes nothing on
// the wire, the spec keeps Roots for at least twelve months, and the earliest removal is the first
// revision released on or after 2027-07-28. ModelContextProtocol 2.4.0 still ships every Roots
// type, and Repl.Mcp 0.12.0 still resolves client roots through IMcpClientRoots; it has adopted
// neither multi-round-trip requests (SEP-2322) nor any other scoping mechanism in their place.
// Roots is therefore still the contract the server's plan-path sandbox enforces (McpPlanPathPolicy
// via Repl.Mcp), and these tests are the regression coverage for that guard, so they must keep
// exercising it. Remove this suppression when the sandbox migrates off Roots — tracked in issue
// #514, which waits for an SDK release that removes the Roots types, a Repl.Mcp release that adopts
// a replacement, or the 2027-07-28 removal window.
#pragma warning disable MCP9005

namespace PlanViewer.Core.Tests;

public sealed class McpSmokeTests
{
    // For a hang only. A loaded runner has taken 46 seconds for the whole of one of these tests.
    private static readonly TimeSpan HangLimit = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task GeneratedMcpServer_ExposesOnlyBoundedPlanToolsOverStdio()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(HangLimit);
        var cancellationToken = timeout.Token;
        var assemblyPath = GetCliAssemblyPath();
        var fixture = Path.Combine(AppContext.BaseDirectory, "Plans", "top_above_scan_plan.sqlplan");
        // The advertised root is a directory of this test's own rather than the shared Plans fixture
        // directory: the escape probe below plants a symbolic link inside the root, and the
        // characterization tests enumerate Plans/*.sqlplan while this test runs.
        var plansRoot = Path.Combine(Path.GetTempPath(), $"mcp-smoke-root-{Guid.NewGuid():N}");
        var outsidePath = Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.sqlplan");
        Directory.CreateDirectory(plansRoot);
        try
        {
            File.Copy(fixture, Path.Combine(plansRoot, "top_above_scan_plan.sqlplan"));
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "PerformanceStudio test",
                Command = "dotnet",
                Arguments = [assemblyPath, "mcp", "serve"],
                WorkingDirectory = Path.GetDirectoryName(assemblyPath)
            });
            var clientOptions = new McpClientOptions
            {
                Capabilities = new ClientCapabilities
                {
                    Roots = new RootsCapability { ListChanged = true }
                },
                Handlers = new McpClientHandlers
                {
                    RootsHandler = (_, _) => ValueTask.FromResult(new ListRootsResult
                    {
                        Roots = [new Root { Uri = new Uri(plansRoot + Path.DirectorySeparatorChar).AbsoluteUri, Name = "plans" }]
                    })
                }
            };

            await using var client = await McpClient.CreateAsync(
                transport,
                clientOptions,
                cancellationToken: cancellationToken);
            Assert.Equal("planview", client.ServerInfo?.Name);
            var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
            var names = tools.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray();

            Assert.Equal(
                [
                    "plan_close",
                    "plan_expensive-operators",
                    "plan_list",
                    "plan_missing-indexes",
                    "plan_open",
                    "plan_summary",
                    "plan_warnings"
                ],
                names);
            Assert.NotEqual(true, tools.Single(tool => tool.Name == "plan_open").ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.Contains(
                "If the client's roots list is empty or has no file root, every path is refused.",
                tools.Single(tool => tool.Name == "plan_open").Description,
                StringComparison.Ordinal);
            Assert.True(tools.Single(tool => tool.Name == "plan_summary").ProtocolTool.Annotations?.ReadOnlyHint);
            /* The library has no server-instructions option, so each tool that returns text taken
               from a plan carries the data-not-instructions sentence in its description. */
            foreach (var name in new[] { "plan_summary", "plan_warnings", "plan_expensive-operators", "plan_missing-indexes" })
                Assert.Contains(
                    PlanViewer.Core.Services.CollectedTextNotice.Sentence,
                    tools.Single(tool => tool.Name == name).Description,
                    StringComparison.Ordinal);
            Assert.Empty(await client.ListResourcesAsync(cancellationToken: cancellationToken));

            File.Copy(fixture, outsidePath);
            var denied = await client.CallToolAsync(
                "plan_open",
                new Dictionary<string, object?> { ["path"] = outsidePath },
                cancellationToken: cancellationToken);
            Assert.True(denied.IsError);
            var deniedText = string.Join(
                "\n",
                denied.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.DoesNotContain(outsidePath, deniedText, StringComparison.Ordinal);
            Assert.Contains(McpPlanPathPolicy.RefusedMessage, deniedText, StringComparison.Ordinal);

            // An MCP client cannot type a command, so an unknown id is answered with tool names.
            var unknown = await client.CallToolAsync(
                "plan_summary",
                new Dictionary<string, object?> { ["id"] = "no-such-plan" },
                cancellationToken: cancellationToken);
            Assert.True(unknown.IsError);
            var unknownText = string.Join(
                "\n",
                unknown.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.Contains("plan_list", unknownText, StringComparison.Ordinal);
            Assert.Contains("plan_open", unknownText, StringComparison.Ordinal);
            Assert.DoesNotContain("Usage:", unknownText, StringComparison.Ordinal);

            var linkPath = Path.Combine(plansRoot, $"outside-link-{Guid.NewGuid():N}.sqlplan");
            try
            {
                var linkCreated = false;
                try
                {
                    File.CreateSymbolicLink(linkPath, outsidePath);
                    linkCreated = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // Some platforms do not permit unprivileged symbolic-link creation.
                }

                if (linkCreated)
                {
                    var linked = await client.CallToolAsync(
                        "plan_open",
                        new Dictionary<string, object?> { ["path"] = linkPath },
                        cancellationToken: cancellationToken);
                    Assert.True(linked.IsError);
                }
            }
            finally
            {
                File.Delete(linkPath);
            }

            var opened = await client.CallToolAsync(
                "plan_open",
                new Dictionary<string, object?> { ["path"] = "top_above_scan_plan.sqlplan" },
                cancellationToken: cancellationToken);
            Assert.False(opened.IsError);

            var openedText = string.Join(
                "\n",
                opened.Content.OfType<TextContentBlock>().Select(block => block.Text));
            var id = System.Text.RegularExpressions.Regex.Match(
                openedText,
                "top_above_scan_plan-[0-9a-f]{12}",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Value;
            Assert.NotEmpty(id);
            var summary = await client.CallToolAsync(
                "plan_summary",
                new Dictionary<string, object?> { ["id"] = id },
                cancellationToken: cancellationToken);
            Assert.False(summary.IsError);

            await File.WriteAllTextAsync(
                Path.Combine(plansRoot, "too_large.sqlplan"),
                PlanResourceBudgetTests.PlanXmlOverTheWholeBudget(),
                cancellationToken);
            var tooLarge = await client.CallToolAsync(
                "plan_open",
                new Dictionary<string, object?> { ["path"] = "too_large.sqlplan" },
                cancellationToken: cancellationToken);
            Assert.True(tooLarge.IsError);
            Assert.Contains(
                "plan_too_large",
                string.Join("\n", tooLarge.Content.OfType<TextContentBlock>().Select(block => block.Text)),
                StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(outsidePath);
            Directory.Delete(plansRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratedMcpServer_DeniesEmptyAdvertisedRoots()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(HangLimit);
        var cancellationToken = timeout.Token;
        var assemblyPath = GetCliAssemblyPath();
        var workingDirectory = Path.GetDirectoryName(assemblyPath)!;
        var fileName = $"empty-roots-{Guid.NewGuid():N}.sqlplan";
        var probePath = Path.Combine(workingDirectory, fileName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"), probePath);
        try
        {
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "PerformanceStudio empty-roots test",
                Command = "dotnet",
                Arguments = [assemblyPath, "mcp", "serve"],
                WorkingDirectory = workingDirectory
            });
            var clientOptions = new McpClientOptions
            {
                Capabilities = new ClientCapabilities
                {
                    Roots = new RootsCapability { ListChanged = true }
                },
                Handlers = new McpClientHandlers
                {
                    RootsHandler = (_, _) => ValueTask.FromResult(new ListRootsResult { Roots = [] })
                }
            };

            await using var client = await McpClient.CreateAsync(
                transport,
                clientOptions,
                cancellationToken: cancellationToken);
            var denied = await client.CallToolAsync(
                "plan_open",
                new Dictionary<string, object?> { ["path"] = fileName },
                cancellationToken: cancellationToken);

            Assert.True(denied.IsError);
        }
        finally
        {
            File.Delete(probePath);
        }
    }

    [Fact]
    public async Task GeneratedMcpServer_WithRootsThatNeverAnswer_DoesNotSayThePathWasRefused()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(HangLimit);
        var cancellationToken = timeout.Token;
        var assemblyPath = GetCliAssemblyPath();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "PerformanceStudio silent-roots test",
            Command = "dotnet",
            Arguments = [assemblyPath, "mcp", "serve"],
            WorkingDirectory = Path.GetDirectoryName(assemblyPath)
        });
        var clientOptions = new McpClientOptions
        {
            // In this revision the server asks for the roots and waits for them. Later revisions leave
            // the waiting to the client.
            ProtocolVersion = "2025-11-25",
            Capabilities = new ClientCapabilities
            {
                Roots = new RootsCapability { ListChanged = true }
            },
            Handlers = new McpClientHandlers
            {
                RootsHandler = async (_, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new ListRootsResult { Roots = [] };
                }
            }
        };

        await using var client = await McpClient.CreateAsync(
            transport,
            clientOptions,
            cancellationToken: cancellationToken);
        var answer = await client.CallToolAsync(
            "plan_open",
            new Dictionary<string, object?> { ["path"] = "any.sqlplan" },
            cancellationToken: cancellationToken);

        // The library gives up on the request before the command runs, with its own general error.
        Assert.True(answer.IsError);
        var text = string.Join("\n", answer.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.DoesNotContain(McpPlanPathPolicy.RefusedMessage, text, StringComparison.Ordinal);
    }

    // A client that does not say it has roots gets the folder the server runs in, and nothing else.
    [Fact]
    public async Task GeneratedMcpServer_ForAClientWithoutRoots_OpensOnlyUnderItsWorkingDirectory()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(HangLimit);
        var cancellationToken = timeout.Token;
        var assemblyPath = GetCliAssemblyPath();
        var workingDirectory = Directory.CreateTempSubdirectory("planview-no-roots-").FullName;
        var outsidePath = Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.sqlplan");
        var fixture = Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan");
        try
        {
            File.Copy(fixture, Path.Combine(workingDirectory, "inside.sqlplan"));
            File.Copy(fixture, outsidePath);
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "PerformanceStudio no-roots test",
                Command = "dotnet",
                Arguments = [assemblyPath, "mcp", "serve"],
                WorkingDirectory = workingDirectory
            });

            await using var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions { Capabilities = new ClientCapabilities() },
                cancellationToken: cancellationToken);
            var refused = await client.CallToolAsync(
                "plan_open",
                new Dictionary<string, object?> { ["path"] = outsidePath },
                cancellationToken: cancellationToken);
            var opened = await client.CallToolAsync(
                "plan_open",
                new Dictionary<string, object?> { ["path"] = "inside.sqlplan" },
                cancellationToken: cancellationToken);

            Assert.True(refused.IsError);
            var refusal = string.Join("\n", refused.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.Contains(McpPlanPathPolicy.RefusedMessage, refusal, StringComparison.Ordinal);
            var answer = string.Join("\n", opened.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.True(opened.IsError != true, answer);
        }
        finally
        {
            File.Delete(outsidePath);
            // The server can hold its working directory for a moment after the client is gone.
            try
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string GetCliAssemblyPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = directory.Parent?.Name
            ?? throw new InvalidOperationException("Could not determine the build configuration.");
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PlanViewer.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        var assemblyPath = Path.Combine(
            directory.FullName,
            "src",
            "PlanViewer.Cli",
            "bin",
            configuration,
            "net10.0",
            "planview.dll");
        Assert.True(File.Exists(assemblyPath), $"CLI assembly not found: {assemblyPath}");
        return assemblyPath;
    }
}
