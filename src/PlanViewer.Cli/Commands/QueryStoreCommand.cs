using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PlanViewer.Core.Output;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Cli.Commands;

public static class QueryStoreCommand
{
    /// <summary>The --order-by values the Query Store query ranks by.</summary>
    internal static readonly IReadOnlyList<string> OrderByValues = QueryStoreService.OrderByValues;

    /* #430: these two were built inline and never got the depth ceiling, so `querystore` still
       failed on a plan deeper than ~30 operators long after the crash was "fixed" — one ERROR row
       in summary.txt per deep plan, which is quieter than the crash and no more correct. */
    private static readonly JsonSerializerOptions JsonOptions = AnalysisJson.IndentedWithoutNulls;

    private static readonly JsonSerializerOptions CompactJsonOptions = AnalysisJson.CompactWithoutNulls;

    public static Command Create(ICredentialService? credentialService = null)
    {
        var serverOption = new Option<string>("--server", "-s")
        {
            Description = "SQL Server instance name",
            Required = true
        };

        var databaseOption = new Option<string>("--database", "-d")
        {
            Description = "Database with Query Store enabled",
            Required = true
        };

        var topOption = new Option<int>("--top")
        {
            Description = "Number of top queries to analyze",
            DefaultValueFactory = _ => 25
        };

        var orderByOption = new Option<string>("--order-by")
        {
            Description = $"Ranking metric (total or avg): {string.Join(", ", OrderByValues)}. memory and avg-memory rank by memory used, not memory granted",
            DefaultValueFactory = _ => "cpu"
        };

        /* The query lowercases the value and falls back to CPU order for one it does not know, so a
           misspelled metric used to run to the end ranked by CPU, with the summary still saying "top
           by <the misspelling>". Refuse it while the command line is parsed, as --output does. Any
           letter case is accepted, because the query accepts it. */
        orderByOption.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<string>();
            if (value is not null && !OrderByValues.Contains(value.ToLowerInvariant()))
            {
                result.AddError(
                    $"Argument '{TerminalText.Safe(value)}' not recognized for --order-by. Must be one of: {string.Join(", ", OrderByValues)}");
            }
        });

        var hoursBackOption = new Option<int>("--hours-back")
        {
            Description = "Hours of history to analyze",
            DefaultValueFactory = _ => 24
        };

        var outputDirOption = new Option<DirectoryInfo?>("--output-dir")
        {
            Description = "Directory for output files (default: current directory)",
            CustomParser = PlanAnalysisRunner.PathParser(static path => new DirectoryInfo(path), "--output-dir")
        };

        var outputOption = PlanAnalysisRunner.CreateOutputOption(
            "Output format for each plan's file. both writes a .json and a .txt file per plan",
            defaultFormat: "text");

        var compactOption = new Option<bool>("--compact")
        {
            Description = "Compact JSON output"
        };

        var warningsOnlyOption = new Option<bool>("--warnings-only")
        {
            Description = "Skip the operator tree. Operator warnings are still listed (operator_warnings in JSON)"
        };

        var configOption = new Option<string?>("--config")
        {
            Description = "Path to .planview.json config file"
        };

        var authOption = CliConnectionResolver.CreateAuthOption("Authentication: windows, sql, entra");

        var trustCertOption = new Option<bool>("--trust-cert")
        {
            Description = "Trust the server certificate"
        };

        var loginOption = new Option<string?>("--login")
        {
            Description = "SQL Server login (bypasses credential store)"
        };

        var passwordOption = new Option<string?>("--password")
        {
            Description = "SQL Server password. Visible in process listings — prefer --password-stdin."
        };

        var passwordStdinOption = new Option<bool>("--password-stdin")
        {
            Description = "Read the SQL Server password from stdin (avoids process-listing exposure). Mutually exclusive with --password."
        };

        var queryIdOption = new Option<long?>("--query-id")
        {
            Description = "Filter by Query Store query ID (returns every plan of that query, not only its top plan)"
        };

        var planIdOption = new Option<long?>("--plan-id")
        {
            Description = "Filter by Query Store plan ID"
        };

        var queryHashOption = new Option<string?>("--query-hash")
        {
            Description = $"Filter by query hash (hex, e.g. {ExampleHash})"
        };

        var planHashOption = new Option<string?>("--plan-hash")
        {
            Description = $"Filter by query plan hash (hex, e.g. {ExampleHash})"
        };

        RequireHash(queryHashOption);
        RequireHash(planHashOption);

        var moduleOption = new Option<string?>("--module")
        {
            Description = "Filter by module name (schema.name, supports % wildcards)"
        };

        var queryTextSearchOption = new Option<string?>("--query-text-search")
        {
            Description = "Filter to queries whose text contains this string (SQL LIKE match, auto-wrapped in %; % _ [ ] are wildcards)"
        };

        var queryTextSearchNotOption = new Option<string?>("--query-text-search-not")
        {
            Description = "Exclude queries whose text contains this string (SQL LIKE match, auto-wrapped in %; % _ [ ] are wildcards)"
        };

        var escapeBracketsOption = new Option<bool>("--escape-brackets")
        {
            Description = "Treat [ ] _ in --query-text-search/--query-text-search-not as literals, not wildcards"
        };

        var executionTypeOption = new Option<string?>("--execution-type")
        {
            Description = "Filter by execution type: regular, aborted, exception, or failed (= aborted + exception)"
        };

        var minExecutionsOption = new Option<long?>("--min-executions")
        {
            Description = "Only include plans executed at least this many times (total count over the window)"
        };

        var minDurationMsOption = new Option<long?>("--min-duration-ms")
        {
            Description = "Only include plans whose average duration per execution is at least this many ms"
        };

        var minCpuMsOption = new Option<long?>("--min-cpu-ms")
        {
            Description = "Only include plans whose average CPU per execution is at least this many ms"
        };

        var includeQueryIdsOption = new Option<string?>("--include-query-ids")
        {
            Description = "Comma-separated Query Store query IDs to include (e.g. 123,456); returns every plan of each"
        };

        var ignoreQueryIdsOption = new Option<string?>("--ignore-query-ids")
        {
            Description = "Comma-separated Query Store query IDs to exclude (e.g. 123,456)"
        };

        var includePlanIdsOption = new Option<string?>("--include-plan-ids")
        {
            Description = "Comma-separated Query Store plan IDs to include (e.g. 12,34)"
        };

        var ignorePlanIdsOption = new Option<string?>("--ignore-plan-ids")
        {
            Description = "Comma-separated Query Store plan IDs to exclude (e.g. 12,34)"
        };

        var cmd = new Command("query-store", "Analyze top queries from Query Store")
        {
            serverOption, databaseOption, topOption, orderByOption, hoursBackOption,
            outputDirOption, outputOption, compactOption, warningsOnlyOption, configOption,
            authOption, trustCertOption, loginOption, passwordOption, passwordStdinOption,
            queryIdOption, planIdOption, queryHashOption, planHashOption, moduleOption,
            queryTextSearchOption, queryTextSearchNotOption, escapeBracketsOption, executionTypeOption,
            minExecutionsOption, minDurationMsOption, minCpuMsOption,
            includeQueryIdsOption, ignoreQueryIdsOption, includePlanIdsOption, ignorePlanIdsOption
        };

        cmd.SetAction(async (parseResult, ct) =>
        {
            var server = parseResult.GetValue(serverOption)!;
            var database = parseResult.GetValue(databaseOption)!;
            var top = parseResult.GetValue(topOption);
            var orderBy = parseResult.GetValue(orderByOption) ?? "cpu";
            var hoursBack = parseResult.GetValue(hoursBackOption);
            var outputDir = parseResult.GetValue(outputDirOption);
            var output = PlanAnalysisRunner.ReadOutputFormat(parseResult, outputOption, "text");
            var compact = parseResult.GetValue(compactOption);
            var warningsOnly = parseResult.GetValue(warningsOnlyOption);
            var configPath = parseResult.GetValue(configOption);
            var auth = parseResult.GetValue(authOption);
            var trustCert = CliConnectionResolver.ReadTrustCert(parseResult, trustCertOption);
            var login = parseResult.GetValue(loginOption);
            var passwordInline = parseResult.GetValue(passwordOption);
            var passwordStdin = parseResult.GetValue(passwordStdinOption);
            var filterQueryId = parseResult.GetValue(queryIdOption);
            var filterPlanId = parseResult.GetValue(planIdOption);
            var filterQueryHash = parseResult.GetValue(queryHashOption);
            var filterPlanHash = parseResult.GetValue(planHashOption);
            var filterModule = parseResult.GetValue(moduleOption);
            var filterQueryTextSearch = parseResult.GetValue(queryTextSearchOption);
            var filterQueryTextSearchNot = parseResult.GetValue(queryTextSearchNotOption);
            var filterEscapeBrackets = parseResult.GetValue(escapeBracketsOption);
            var filterExecutionType = parseResult.GetValue(executionTypeOption);
            var filterMinExecutions = parseResult.GetValue(minExecutionsOption);
            var filterMinDurationMs = parseResult.GetValue(minDurationMsOption);
            var filterMinCpuMs = parseResult.GetValue(minCpuMsOption);
            var filterIncludeQueryIds = parseResult.GetValue(includeQueryIdsOption);
            var filterIgnoreQueryIds = parseResult.GetValue(ignoreQueryIdsOption);
            var filterIncludePlanIds = parseResult.GetValue(includePlanIdsOption);
            var filterIgnorePlanIds = parseResult.GetValue(ignorePlanIdsOption);

            // Load .env file if present (CLI args take precedence)
            var env = ConnectionHelper.LoadEnvFile();
            if (env.Error is { } envError)
            {
                Console.Error.WriteLine(envError);
                Environment.ExitCode = 1;
                return;
            }

            if (CliConnectionResolver.UnusedOptionsNote(auth, login, passwordInline, passwordStdin) is { } unusedNote)
                Console.Error.WriteLine(unusedNote);
            if (compact && output == "text")
                Console.Error.WriteLine("Note: --compact is ignored with --output text.");
            if (filterEscapeBrackets && filterQueryTextSearch == null && filterQueryTextSearchNot == null)
                Console.Error.WriteLine("Note: --escape-brackets is ignored without --query-text-search or --query-text-search-not.");

            // --server and --database are required, so the file only fills the login, and the trust-cert setting when it names this server.
            if (!CliConnectionResolver.TryFill(
                    env, new ConnectionSettings(server, database, login, trustCert), auth,
                    passwordInline, passwordStdin, credentialService, out var settings, out var refusal))
            {
                Console.Error.WriteLine(refusal);
                Environment.ExitCode = 1;
                return;
            }
            login = settings.Login;
            trustCert = settings.TrustCert;

            foreach (var note in CliConnectionResolver.PasswordWithoutLoginNotes(auth, login, passwordInline, passwordStdin))
                Console.Error.WriteLine(note);

            // Resolve password from --password-stdin, --password, or PLANVIEW_PASSWORD
            if (!PasswordResolver.TryResolve(
                    passwordInline, passwordStdin, stdinAlreadyClaimed: false,
                    () => CliConnectionResolver.UsesPassword(auth) ? env.PasswordFor(settings) : null,
                    out var password))
            {
                Environment.ExitCode = 1;
                return;
            }

            // A .env file can turn off certificate validation, so say when it did.
            if (env.Notice is { } envNotice)
                Console.Error.WriteLine(envNotice);
            foreach (var envWarning in env.Warnings)
                Console.Error.WriteLine(envWarning);

            if (top < 1)
            {
                Console.Error.WriteLine("--top must be >= 1");
                Environment.ExitCode = 1;
                return;
            }

            if (hoursBack < 1)
            {
                Console.Error.WriteLine("--hours-back must be >= 1");
                Environment.ExitCode = 1;
                return;
            }

            string[]? executionTypes;
            long[]? includeQueryIds;
            long[]? ignoreQueryIds;
            long[]? includePlanIds;
            long[]? ignorePlanIds;
            try
            {
                executionTypes = QueryStoreFilter.ParseExecutionType(filterExecutionType);
                includeQueryIds = QueryStoreFilter.ParseIdList(filterIncludeQueryIds);
                ignoreQueryIds = QueryStoreFilter.ParseIdList(filterIgnoreQueryIds);
                includePlanIds = QueryStoreFilter.ParseIdList(filterIncludePlanIds);
                ignorePlanIds = QueryStoreFilter.ParseIdList(filterIgnorePlanIds);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(TerminalText.Safe(ex.Message));
                Environment.ExitCode = 1;
                return;
            }

            QueryStoreFilter? filter = null;
            if (filterQueryId != null || filterPlanId != null ||
                filterQueryHash != null || filterPlanHash != null || filterModule != null || filterQueryTextSearch != null ||
                executionTypes != null ||
                filterQueryTextSearchNot != null || filterMinExecutions != null || filterMinDurationMs != null || filterMinCpuMs != null ||
                includeQueryIds != null || ignoreQueryIds != null || includePlanIds != null || ignorePlanIds != null)
            {
                filter = new QueryStoreFilter
                {
                    QueryId = filterQueryId,
                    PlanId = filterPlanId,
                    QueryHash = filterQueryHash,
                    QueryPlanHash = filterPlanHash,
                    ModuleName = filterModule,
                    QueryTextSearch = filterQueryTextSearch,
                    QueryTextSearchNot = filterQueryTextSearchNot,
                    EscapeBrackets = filterEscapeBrackets,
                    ExecutionTypeDescs = executionTypes,
                    MinExecutions = filterMinExecutions,
                    MinDurationMs = filterMinDurationMs,
                    MinCpuMs = filterMinCpuMs,
                    IncludeQueryIds = includeQueryIds,
                    IgnoreQueryIds = ignoreQueryIds,
                    IncludePlanIds = includePlanIds,
                    IgnorePlanIds = ignorePlanIds,
                };
            }

            AnalyzerConfig analyzerConfig;
            try
            {
                analyzerConfig = ConfigLoader.Load(configPath);
            }
            catch (Exception ex) when (ex is System.IO.FileNotFoundException or System.IO.InvalidDataException)
            {
                Console.Error.WriteLine(TerminalText.Safe(ex.Message));
                Environment.ExitCode = 1;
                return;
            }

            if (CliConnectionResolver.WindowsFallbackNote(auth, login, credentialService) is { } fallbackNote)
                Console.Error.WriteLine(fallbackNote);

            // Build connection string
            string connectionString;
            try
            {
                connectionString = CliConnectionResolver.BuildConnectionString(
                    server, database, auth, login, password, trustCert ?? false, credentialService);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(TerminalText.Safe(ex.Message));
                Environment.ExitCode = 1;
                return;
            }

            try
            {
                await RunAsync(connectionString, server, database, top, orderBy, hoursBack,
                    outputDir, output, compact, warningsOnly, analyzerConfig, filter);
            }
            catch (SqlException ex)
            {
                Console.Error.WriteLine($"SQL Error: {TerminalText.Safe(ex.Message)}");
                Environment.ExitCode = 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {TerminalText.Safe(ex.Message)}");
                Environment.ExitCode = 1;
            }
        });

        return cmd;
    }

    private const string ExampleHash = "0x1AB2C3D4E5F60718";

    /* The query converts the value to binary(8), and a Query Store hash is all 8 bytes, so only 16 hex
       digits are taken, with or without 0x, and are passed on with it. Anything else is refused here, by
       option name, while the command line is parsed. */
    private static void RequireHash(Option<string?> option)
    {
        option.CustomParser = result =>
        {
            var value = result.Tokens.Count > 0 ? result.Tokens[^1].Value : null;
            return QueryStoreFilter.TryNormalizeHash(value, out var hash) ? hash : value;
        };
        option.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<string?>();
            if (value is not null && !QueryStoreFilter.TryNormalizeHash(value, out _))
            {
                result.AddError(
                    $"Argument '{TerminalText.Safe(value)}' not recognized for {option.Name}. " +
                    $"Use 16 hex digits, with or without 0x, such as {ExampleHash}.");
            }
        });
    }

    private static async Task RunAsync(
        string connectionString, string server, string database,
        int top, string orderBy, int hoursBack,
        DirectoryInfo? outputDir, string outputFormat, bool compact, bool warningsOnly,
        AnalyzerConfig analyzerConfig, QueryStoreFilter? filter = null)
    {
        // Before the connection: nothing is read or written for a folder that cannot take this export.
        var outDir = outputDir?.FullName ?? Directory.GetCurrentDirectory();
        await QueryStoreExportFolder.CheckAsync(outDir, server, database);

        // Verify Query Store is enabled
        Console.Error.Write($"Checking Query Store on {server}/{database}... ");
        var (enabled, state, readOnlyReplica) = await QueryStoreService.CheckEnabledAsync(connectionString);
        if (!enabled)
        {
            Console.Error.WriteLine($"NOT ENABLED (state: {TerminalText.Safe(state ?? "unknown")})");
            if (readOnlyReplica)
                Console.Error.WriteLine("This is a read-only replica with no Query Store data to read. Enable Query Store on the primary replica — it cannot be enabled here.");
            else
                Console.Error.WriteLine("Enable Query Store: ALTER DATABASE [" + database + "] SET QUERY_STORE = ON;");
            Environment.ExitCode = 1;
            return;
        }
        Console.Error.WriteLine($"OK ({TerminalText.Safe(state)})");

        // Fetch plans
        Console.Error.Write($"Fetching top {top} queries by {orderBy} (last {hoursBack}h)... ");
        var plans = await QueryStoreService.FetchTopPlansAsync(
            connectionString, top, orderBy, hoursBack, filter);

        var failed = await ExportAsync(
            plans, server, database, orderBy, hoursBack, outDir, outputFormat, compact, warningsOnly,
            analyzerConfig, () => CliConnectionResolver.FetchServerMetadataAsync(connectionString), Console.Error);

        /* Same as "analyze --server": the plans that worked keep their files and their rows in the
           summary, and the exit code says the run was incomplete. It used to exit 0 no matter how
           many plans failed, so a script or a CI job could not tell. */
        if (failed > 0)
            Environment.ExitCode = 1;
    }

    /// <summary>
    /// Writes the files of the fetched plans and says so on <paramref name="log"/>. No plans is a run
    /// like any other: its summary.txt has no rows. Returns how many plans failed. Throws
    /// <see cref="ExportRefusedException"/> when the folder holds another export.
    /// </summary>
    internal static async Task<int> ExportAsync(
        IReadOnlyList<QueryStorePlan> plans, string server, string database, string orderBy, int hoursBack,
        string outDir, string outputFormat, bool compact, bool warningsOnly,
        AnalyzerConfig analyzerConfig, Func<Task<ServerMetadata?>> fetchServerMetadata, TextWriter log)
    {
        ServerMetadata? serverMetadata = null;
        if (plans.Count == 0)
        {
            log.WriteLine("no data");
            log.WriteLine("No Query Store data found for the specified time range.");
        }
        else
        {
            log.WriteLine($"{plans.Count} plans");
            log.WriteLine();
            serverMetadata = await fetchServerMetadata();
        }

        Directory.CreateDirectory(outDir);
        var earlier = QueryStoreExportFolder.Plans(outDir);

        var failed = await AnalyzePlansAsync(
            plans, server, database, orderBy, hoursBack, outDir, outputFormat, compact, warningsOnly,
            analyzerConfig, serverMetadata, log);

        log.WriteLine();
        var notStored = plans.Count(p => string.IsNullOrEmpty(p.PlanXml));
        if (plans.Count > 1)
            log.WriteLine($"Processed {plans.Count} plans: {plans.Count - failed - notStored} succeeded, {failed} failed"
                + (notStored > 0 ? $", {notStored} with no plan stored" : ""));
        var left = earlier.Where(f => File.Exists(f.Name) && File.GetLastWriteTimeUtc(f.Name) == f.Written)
            .Select(f => Path.GetFileName(f.Name))
            .ToList();
        if (left.Count > 0)
            log.WriteLine(TerminalText.Safe($"Left from an earlier run, not replaced: {string.Join(", ", left)}"));
        log.WriteLine($"Output: {outDir}");
        log.WriteLine($"Summary: {Path.Combine(outDir, SummaryFileName)}");
        return failed;
    }

    internal const string SummaryFileName = "summary.txt";

    /// <summary>
    /// Analyzes each fetched plan, writes its .sqlplan and analysis files, then writes summary.txt.
    /// Returns how many plans failed. A failed plan gets an ERROR row in the summary and does not stop
    /// the plans after it, so every plan that worked still has its files. A summary.txt that says the
    /// run is not finished comes first, so a run that is stopped leaves the folder with its server and
    /// database, and not with the summary of the run before. Progress goes to
    /// <paramref name="log"/>, which is stderr for the command.
    /// </summary>
    internal static async Task<int> AnalyzePlansAsync(
        IReadOnlyList<QueryStorePlan> plans, string server, string database, string orderBy, int hoursBack,
        string outDir, string outputFormat, bool compact, bool warningsOnly,
        AnalyzerConfig analyzerConfig, ServerMetadata? serverMetadata, TextWriter log)
    {
        // Summary tracking — show the primary sort metric column
        var (metricHeader, metricFmt) = GetMetricFormatter(orderBy);

        var summaryLines = new List<string>();
        summaryLines.Add($"=== Query Store Analysis: {database} ({plans.Count} {(plans.Count == 1 ? "plan" : "plans")}, top by {orderBy}, last {hoursBack}h) ===");
        summaryLines.Add("");
        summaryLines.Add(string.Format(" {0,-4} {1,-10} {2,-10} {3,-20} {4,-20} {5,14} {6,12} {7,8} {8,8} {9,8}",
            "#", "Query ID", "Plan ID", "Query Hash", "Module", metricHeader, "Executions", "Warns", "Crit", "Info"));
        summaryLines.Add(new string('-', 130));

        IEnumerable<string> WithRecord(IEnumerable<string> lines) =>
            lines.Append("").Concat(QueryStoreExportFolder.Record(server, database));

        if (!await QueryStoreExportFolder.ClaimAsync(
                outDir, server, database, WithRecord(summaryLines.Append(QueryStoreExportFolder.NotFinished))))
        {
            log.WriteLine(TerminalText.Safe(
                $"The {SummaryFileName} in {outDir} is from an older version and names no server. " +
                "If its plans are from another server, this run can replace them."));
        }

        var failed = 0;
        for (int i = 0; i < plans.Count; i++)
        {
            var qsPlan = plans[i];
            var label = $"query_{qsPlan.QueryId}_plan_{qsPlan.PlanId}";
            var moduleName = string.IsNullOrEmpty(qsPlan.ModuleName) ? "(ad hoc)" : qsPlan.ModuleName;
            if (moduleName.Length > 18)
                moduleName = TextCut.Head(moduleName, 18) + "..";

            /* Not a failure: there is no file to write, and the row keeps its numbers. */
            if (string.IsNullOrEmpty(qsPlan.PlanXml))
            {
                log.WriteLine($"[{i + 1}/{plans.Count}] Query {qsPlan.QueryId} / Plan {qsPlan.PlanId}... no plan stored");
                summaryLines.Add(string.Format(" {0,-4} {1,-10} {2,-10} {3,-20} {4,-20} {5,14} {6,12:N0} no plan stored",
                    i + 1, qsPlan.QueryId, qsPlan.PlanId, qsPlan.QueryHash, moduleName, metricFmt(qsPlan), qsPlan.CountExecutions));
                continue;
            }

            try
            {
                log.Write($"[{i + 1}/{plans.Count}] Query {qsPlan.QueryId} / Plan {qsPlan.PlanId}... ");

                // Save .sqlplan
                var planPath = Path.Combine(outDir, $"{label}.sqlplan");
                await OutputFile.WriteAsync(planPath, qsPlan.PlanXml);

                /* Parse, analyze, map. Query Store keeps the full query_sql_text, so a statement
                   past the showplan cap gets its complete text in the output (#502) — the same
                   hand-off the MCP Query Store path makes. */
                var plan = PlanAnalysisRunner.Analyze(qsPlan.PlanXml, analyzerConfig, serverMetadata);
                if (PlanAnalysisRunner.ParseFailure(plan) is { } parseFailure)
                    throw new InvalidOperationException(parseFailure);
                var result = ResultMapper.Map(plan, $"{label}.sqlplan", serverMetadata, qsPlan.QueryText);

                await PlanAnalysisRunner.WriteResultFilesAsync(
                    result, outDir, label, outputFormat, compact ? CompactJsonOptions : JsonOptions, warningsOnly);

                var warnings = result.Summary.TotalWarnings;
                var critical = result.Summary.CriticalWarnings;
                var info = result.Summary.InfoFindings;
                var metricValue = metricFmt(qsPlan);

                summaryLines.Add(string.Format(" {0,-4} {1,-10} {2,-10} {3,-20} {4,-20} {5,14} {6,12:N0} {7,8} {8,8} {9,8}",
                    i + 1, qsPlan.QueryId, qsPlan.PlanId, qsPlan.QueryHash,
                    moduleName,
                    metricValue, qsPlan.CountExecutions, warnings, critical, info));

                log.WriteLine($"OK ({warnings} warnings, {critical} critical, {info} info)");
            }
            catch (Exception ex)
            {
                failed++;
                var errorText = TerminalText.Safe(ex.Message);
                log.WriteLine($"ERROR: {errorText}");
                summaryLines.Add(string.Format(" {0,-4} {1,-10} {2,-10} {3,-20} {4,-20} ERROR: {5}",
                    i + 1, qsPlan.QueryId, qsPlan.PlanId, qsPlan.QueryHash, "", errorText));
            }
        }

        await QueryStoreExportFolder.FinishAsync(outDir, WithRecord(summaryLines));

        return failed;
    }

    private static (string Header, Func<QueryStorePlan, string> Format) GetMetricFormatter(string orderBy)
    {
        static string FmtMs(double us) => $"{us / 1000.0:N1}ms";
        static string FmtPages(double pages) => $"{pages:N0}pg";
        static string FmtTotalMs(long us) => $"{us / 1000.0:N0}ms";
        static string FmtTotalPages(long pages) => $"{pages:N0}pg";
        static string FmtCount(long n) => $"{n:N0}";

        return orderBy.ToLowerInvariant() switch
        {
            "cpu"              => ("Total CPU",      p => FmtTotalMs(p.TotalCpuTimeUs)),
            "avg-cpu"          => ("Avg CPU",        p => FmtMs(p.AvgCpuTimeUs)),
            "duration"         => ("Total Duration", p => FmtTotalMs(p.TotalDurationUs)),
            "avg-duration"     => ("Avg Duration",   p => FmtMs(p.AvgDurationUs)),
            "reads"            => ("Total Reads",    p => FmtTotalPages(p.TotalLogicalIoReads)),
            "avg-reads"        => ("Avg Reads",      p => FmtPages(p.AvgLogicalIoReads)),
            "writes"           => ("Total Writes",   p => FmtTotalPages(p.TotalLogicalIoWrites)),
            "avg-writes"       => ("Avg Writes",     p => FmtPages(p.AvgLogicalIoWrites)),
            "physical-reads"   => ("Total Phys Rds", p => FmtTotalPages(p.TotalPhysicalIoReads)),
            "avg-physical-reads" => ("Avg Phys Rds", p => FmtPages(p.AvgPhysicalIoReads)),
            // The "MemoryGrantPages" properties hold the memory used (avg_query_max_used_memory).
            "memory"           => ("Total Mem Used", p => FmtTotalPages(p.TotalMemoryGrantPages)),
            "avg-memory"       => ("Avg Mem Used",   p => FmtPages(p.AvgMemoryGrantPages)),
            "executions"       => ("Executions",     p => FmtCount(p.CountExecutions)),
            _                  => ("Total CPU",      p => FmtTotalMs(p.TotalCpuTimeUs))
        };
    }

}
