using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PlanViewer.Core.Output;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Cli.Commands;

public static class AnalyzeCommand
{
    /* #430: the depth ceiling and the null handling both live on AnalysisJson now. They used to be
       built here, which is how the identical pair in QueryStoreCommand got missed when #430 was
       fixed — see AnalysisJson.IndentedWithoutNulls. */
    private static readonly JsonSerializerOptions JsonOptions = AnalysisJson.IndentedWithoutNulls;

    private static readonly JsonSerializerOptions CompactJsonOptions = AnalysisJson.CompactWithoutNulls;

    public static Command Create(ICredentialService? credentialService = null)
    {
        var fileArg = new Argument<FileInfo?>("file")
        {
            Description = "Path to a .sqlplan file, .sql file, or directory of .sql files",
            Arity = ArgumentArity.ZeroOrOne,
            CustomParser = PlanAnalysisRunner.PathParser(static path => new FileInfo(path), "file")
        };

        var stdinOption = new Option<bool>("--stdin")
        {
            Description = "Read plan XML from stdin"
        };

        var outputOption = PlanAnalysisRunner.CreateOutputOption(
            "Output format. With --server, both writes a .json and a .txt file per plan. Without --server, both prints json",
            defaultFormat: "json");

        var compactOption = new Option<bool>("--compact")
        {
            Description = "Compact JSON output (no indentation)"
        };

        var warningsOnlyOption = new Option<bool>("--warnings-only")
        {
            Description = "Skip the operator tree. Operator warnings are still listed (operator_warnings in JSON)"
        };

        // Live execution options
        var serverOption = new Option<string?>("--server", "-s")
        {
            Description = "Server name (matches credential store key)"
        };

        var databaseOption = new Option<string?>("--database", "-d")
        {
            Description = "Database context for execution"
        };

        var queryOption = new Option<string?>("--query", "-q")
        {
            Description = "Inline SQL text to execute"
        };

        var outputDirOption = new Option<DirectoryInfo?>("--output-dir")
        {
            Description = "Directory for output files (default: current directory)",
            CustomParser = PlanAnalysisRunner.PathParser(static path => new DirectoryInfo(path), "--output-dir")
        };

        var estimatedOption = new Option<bool>("--estimated")
        {
            Description = "Use estimated plan (SET SHOWPLAN XML ON) instead of actual plan"
        };

        var authOption = CliConnectionResolver.CreateAuthOption(
            "Authentication type: windows, sql, entra (default: auto-detect)");

        var trustCertOption = new Option<bool>("--trust-cert")
        {
            Description = "Trust the server certificate (for dev/test environments)"
        };

        var timeoutOption = new Option<int>("--timeout")
        {
            Description = "Query timeout in seconds",
            DefaultValueFactory = _ => 60
        };

        var loginOption = new Option<string?>("--login")
        {
            Description = "SQL Server login name (bypasses credential store)"
        };

        var passwordOption = new Option<string?>("--password")
        {
            Description = "SQL Server password (bypasses credential store). Visible in process listings — prefer --password-stdin."
        };

        var passwordStdinOption = new Option<bool>("--password-stdin")
        {
            Description = "Read the SQL Server password from stdin (avoids process-listing exposure). Mutually exclusive with --password."
        };

        var configOption = new Option<string?>("--config")
        {
            Description = "Path to .planview.json config file (overrides auto-discovery)"
        };

        var cmd = new Command("analyze", "Analyze a SQL Server execution plan")
        {
            fileArg,
            stdinOption,
            outputOption,
            compactOption,
            warningsOnlyOption,
            serverOption,
            databaseOption,
            queryOption,
            outputDirOption,
            estimatedOption,
            authOption,
            trustCertOption,
            timeoutOption,
            loginOption,
            passwordOption,
            passwordStdinOption,
            configOption
        };

        cmd.SetAction(async (parseResult, ct) =>
        {
            var file = parseResult.GetValue(fileArg);
            var stdin = parseResult.GetValue(stdinOption);
            var output = PlanAnalysisRunner.ReadOutputFormat(parseResult, outputOption, "json");
            var compact = parseResult.GetValue(compactOption);
            var warningsOnly = parseResult.GetValue(warningsOnlyOption);
            var server = parseResult.GetValue(serverOption);
            var database = parseResult.GetValue(databaseOption);
            var query = parseResult.GetValue(queryOption);
            var outputDir = parseResult.GetValue(outputDirOption);
            var estimated = parseResult.GetValue(estimatedOption);
            var auth = parseResult.GetValue(authOption);
            var trustCert = CliConnectionResolver.ReadTrustCert(parseResult, trustCertOption);
            var timeout = parseResult.GetValue(timeoutOption);
            var login = parseResult.GetValue(loginOption);
            var passwordInline = parseResult.GetValue(passwordOption);
            var passwordStdin = parseResult.GetValue(passwordStdinOption);
            var configPath = parseResult.GetValue(configOption);

            // Load analyzer config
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

            // A .sqlplan file is only read, so it needs no .env file and no password, with --server or without.
            var savedPlan = string.IsNullOrEmpty(query) && file is { Exists: true }
                && file.Extension.Equals(".sqlplan", StringComparison.OrdinalIgnoreCase);

            // Load .env file if present (CLI args take precedence). A saved plan or plan XML on stdin needs no
            // server, so a .env file is not read for it unless --server was given on the command line.
            var env = savedPlan || server == null &&
                      ConnectionHelper.PlanInputNeedsNoServer(file, stdin, query, passwordStdin, Console.IsInputRedirected)
                ? EnvFile.None
                : ConnectionHelper.LoadEnvFile();
            if (env.Error is { } envError)
            {
                Console.Error.WriteLine(envError);
                Environment.ExitCode = 1;
                return;
            }

            var commandLineLogin = login;
            if (!CliConnectionResolver.TryFill(
                    env, new ConnectionSettings(server, database, login, trustCert), auth,
                    passwordInline, passwordStdin, credentialService, out var settings, out var refusal))
            {
                Console.Error.WriteLine(refusal);
                Environment.ExitCode = 1;
                return;
            }
            (server, database, login, trustCert) = settings;

            // Resolve password from --password-stdin, --password, or PLANVIEW_PASSWORD
            // (in that order). --stdin for plan XML conflicts with --password-stdin.
            string? password = null;
            if (!savedPlan && !PasswordResolver.TryResolve(
                    passwordInline, passwordStdin, stdin,
                    () => CliConnectionResolver.UsesPassword(auth) ? env.PasswordFor(settings) : null,
                    out password))
            {
                Environment.ExitCode = 1;
                return;
            }

            // A .env file can pick the server and turn off certificate validation (only for a server it names), so say when it did.
            if (env.Notice is { } envNotice)
                Console.Error.WriteLine(envNotice);
            foreach (var envWarning in env.Warnings)
                Console.Error.WriteLine(envWarning);

            bool Given(Option option) => parseResult.GetResult(option) is OptionResult { Implicit: false };

            if (server != null)
            {
                if (CliConnectionResolver.UnusedOptionsNote(auth, commandLineLogin, passwordInline, passwordStdin) is { } unusedNote)
                    Console.Error.WriteLine(unusedNote);
                foreach (var note in CliConnectionResolver.PasswordWithoutLoginNotes(auth, login, passwordInline, passwordStdin))
                    Console.Error.WriteLine(note);
                if (stdin)
                    Console.Error.WriteLine("Note: --stdin is ignored with --server.");
                if (file != null && !string.IsNullOrEmpty(query))
                    Console.Error.WriteLine("Note: the file is not read, because --query was given.");
                else if (file is { Exists: true } && file.Extension.Equals(".sqlplan", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var option in new Option[] { outputDirOption, estimatedOption, trustCertOption, timeoutOption })
                    {
                        if (Given(option))
                            Console.Error.WriteLine($"Note: {option.Name} is ignored for a .sqlplan file.");
                    }
                }
            }
            else
            {
                var serverOnly = new Option[]
                {
                    databaseOption, queryOption, outputDirOption, estimatedOption, authOption,
                    trustCertOption, timeoutOption, loginOption, passwordOption, passwordStdinOption
                };
                foreach (var option in serverOnly)
                {
                    if (Given(option))
                        Console.Error.WriteLine($"Note: {option.Name} is ignored without --server.");
                }
                if (stdin && file != null)
                    Console.Error.WriteLine("Note: the file is not read, because --stdin was given.");
            }

            if (compact && output == "text")
                Console.Error.WriteLine("Note: --compact is ignored with --output text.");

            if (server != null)
            {
                await RunLiveAsync(file, server, database, query, outputDir, estimated,
                    auth, trustCert ?? false, timeout, output, compact, warningsOnly,
                    credentialService, login, password, analyzerConfig);
            }
            else
            {
                await RunAsync(file, stdin, output, compact, warningsOnly, analyzerConfig);
            }
        });

        return cmd;
    }

    #region File/Stdin Analysis (existing)

    private static string NoSqlFilesMessage(string directory) =>
        TerminalText.Safe($"No .sql files found in {directory}");

    /// <summary>
    /// What to say when the path is a directory and there is no --server. An empty directory gets the
    /// same message as with --server. A directory with .sql files needs the server, which runs each
    /// query to capture its plan.
    /// </summary>
    private static string DirectoryWithoutServerMessage(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*.sql").Any()
                ? TerminalText.Safe($"{directory} is a directory. The .sql files in a directory are analyzed with --server and --database, which run each query to capture its plan.")
                : NoSqlFilesMessage(directory);
        }
        catch (Exception ex) when (FileReadError.Is(ex))
        {
            return FileReadError.Describe(directory, ex);
        }
    }

    private static async Task RunAsync(FileInfo? file, bool stdin, string output, bool compact, bool warningsOnly, AnalyzerConfig analyzerConfig)
    {
        string planXml;
        string source;

        try
        {
            if (stdin || (file == null && Console.IsInputRedirected))
            {
                // Piped bytes get the same encoding detection as a file. Typed text stays with the console.
                planXml = Console.IsInputRedirected
                    ? await PlanXml.ReadStreamAsync(Console.OpenStandardInput())
                    : await PlanXml.ReadLimitedAsync(Console.In);
                source = "stdin";
            }
            else if (file != null)
            {
                if (!file.Exists)
                {
                    // A directory is not a plan, and without --server there is no use for its .sql files.
                    Console.Error.WriteLine(Directory.Exists(file.FullName)
                        ? DirectoryWithoutServerMessage(file.FullName)
                        : TerminalText.Safe($"File not found: {file.FullName}"));
                    Environment.ExitCode = 1;
                    return;
                }

                // A query is not plan XML, so say what a .sql file needs rather than fail to parse it.
                if (file.Extension.Equals(".sql", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine(TerminalText.Safe(
                        $"{file.FullName} is a .sql file. A .sql file needs --server and --database to capture its plan."));
                    Environment.ExitCode = 1;
                    return;
                }

                // Refused by length before it is read, and the read stops at the plan size limit.
                try
                {
                    planXml = await PlanXml.ReadFileAsync(file.FullName);
                }
                catch (Exception ex) when (FileReadError.Is(ex))
                {
                    // The file exists but cannot be read: no permission, or another process has it open.
                    Console.Error.WriteLine(FileReadError.Describe(file.FullName, ex));
                    Environment.ExitCode = 1;
                    return;
                }
                source = file.Name;
            }
            else
            {
                Console.Error.WriteLine("Provide a .sqlplan file path or use --stdin");
                Environment.ExitCode = 1;
                return;
            }
        }
        catch (System.Xml.XmlException ex)
        {
            // The plan is over the size limit: the same message the parser gives for it.
            Console.Error.WriteLine($"Could not parse the plan XML: {TerminalText.Safe(ex.Message)}");
            Environment.ExitCode = 1;
            return;
        }

        if (string.IsNullOrWhiteSpace(planXml))
        {
            Console.Error.WriteLine("Empty plan XML");
            Environment.ExitCode = 1;
            return;
        }

        var plan = PlanAnalysisRunner.Analyze(planXml, analyzerConfig);

        // Covers a plan that failed to parse and a plan with no statements, with the same messages as before.
        if (PlanAnalysisRunner.ParseFailure(plan) is { } parseFailure)
        {
            Console.Error.WriteLine(TerminalText.Safe(parseFailure));
            Environment.ExitCode = 1;
            return;
        }

        var result = ResultMapper.Map(plan, source);

        if (warningsOnly)
            PlanAnalysisRunner.KeepWarningsOnly(result);

        if (output == "text")
        {
            CliTextReport.Write(result, TerminalText.ForTerminal(Console.Out, Console.IsOutputRedirected));
        }
        else
        {
            var opts = compact ? CompactJsonOptions : JsonOptions;
            string json;
            try
            {
                json = PlanAnalysisRunner.SerializeResult(result, opts);
            }
            catch (InvalidOperationException exception)
            {
                Console.Error.WriteLine(TerminalText.Safe(exception.Message));
                Environment.ExitCode = 1;
                return;
            }
            Console.WriteLine(json);
        }
    }

    #endregion

    #region Live Execution

    /// <summary>
    /// The text of one .sql file. A file that is not UTF-8 is read with the ANSI code page, and a
    /// line on <paramref name="error"/> says which, because the code page is the machine's choice.
    /// </summary>
    internal static async Task<string> ReadSqlFileAsync(string path, TextWriter error)
    {
        var (text, ansi) = await SqlFileText.ReadAsync(path);
        if (ansi != null)
            error.WriteLine(TerminalText.Safe($"{path} is not UTF-8. It is read with code page {ansi.CodePage}."));
        return text;
    }

    private static async Task RunLiveAsync(
        FileInfo? fileOrDir, string server, string? database, string? query,
        DirectoryInfo? outputDir, bool estimated, string? auth, bool trustCert,
        int timeout, string outputFormat, bool compact, bool warningsOnly,
        ICredentialService? credentialService, string? login, string? password,
        AnalyzerConfig analyzerConfig)
    {
        // A saved plan is only read, so it needs no database, login or output directory. The caller has
        // read no .env file and no password for it.
        if (string.IsNullOrEmpty(query) && fileOrDir is { Exists: true }
            && fileOrDir.Extension.Equals(".sqlplan", StringComparison.OrdinalIgnoreCase))
        {
            await RunAsync(fileOrDir, false, outputFormat, compact, warningsOnly, analyzerConfig);
            return;
        }

        if (timeout < 0)
        {
            Console.Error.WriteLine("--timeout must be >= 0");
            Environment.ExitCode = 1;
            return;
        }

        if (string.IsNullOrEmpty(database))
        {
            Console.Error.WriteLine("--database is required when using --server");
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
                server, database, auth, login, password, trustCert, credentialService, multipleActiveResultSets: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(TerminalText.Safe(ex.Message));
            Environment.ExitCode = 1;
            return;
        }

        // Determine inputs
        var sqlInputs = new List<(string Name, string SqlText)>();

        if (!string.IsNullOrEmpty(query))
        {
            sqlInputs.Add(("inline-query", query));
        }
        else if (fileOrDir == null)
        {
            Console.Error.WriteLine("Provide a .sql file, directory, or --query with --server");
            Environment.ExitCode = 1;
            return;
        }
        else if (Directory.Exists(fileOrDir.FullName))
        {
            // Directory: batch all *.sql files
            string[] sqlFiles;
            try
            {
                sqlFiles = Directory.GetFiles(fileOrDir.FullName, "*.sql")
                    .OrderBy(f => f)
                    .ToArray();
            }
            catch (Exception ex) when (FileReadError.Is(ex))
            {
                Console.Error.WriteLine(FileReadError.Describe(fileOrDir.FullName, ex));
                Environment.ExitCode = 1;
                return;
            }

            if (sqlFiles.Length == 0)
            {
                Console.Error.WriteLine(NoSqlFilesMessage(fileOrDir.FullName));
                Environment.ExitCode = 1;
                return;
            }

            foreach (var sqlFile in sqlFiles)
            {
                try
                {
                    var sqlText = await ReadSqlFileAsync(sqlFile, Console.Error);
                    sqlInputs.Add((Path.GetFileNameWithoutExtension(sqlFile), sqlText));
                }
                catch (Exception ex) when (FileReadError.Is(ex))
                {
                    Console.Error.WriteLine(FileReadError.Describe(sqlFile, ex));
                    Environment.ExitCode = 1;
                    return;
                }
            }
        }
        else if (fileOrDir.Exists)
        {
            var ext = fileOrDir.Extension.ToLowerInvariant();
            if (ext != ".sql")
            {
                Console.Error.WriteLine(TerminalText.Safe(
                    $"Unsupported file type: {fileOrDir.Name}. With --server, use a .sql file to run or a .sqlplan file to read. " +
                    "Without --server, any file that does not end in .sql is read as a plan file."));
                Environment.ExitCode = 1;
                return;
            }
            string text;
            try
            {
                text = await ReadSqlFileAsync(fileOrDir.FullName, Console.Error);
            }
            catch (Exception ex) when (FileReadError.Is(ex))
            {
                Console.Error.WriteLine(FileReadError.Describe(fileOrDir.FullName, ex));
                Environment.ExitCode = 1;
                return;
            }
            sqlInputs.Add((Path.GetFileNameWithoutExtension(fileOrDir.Name), text));
        }
        else
        {
            Console.Error.WriteLine(TerminalText.Safe($"File or directory not found: {fileOrDir.FullName}"));
            Environment.ExitCode = 1;
            return;
        }

        // Resolve output directory
        var outDir = outputDir?.FullName ?? Directory.GetCurrentDirectory();
        if (!PlanAnalysisRunner.TryCreateOutputDirectory(outDir, Console.Error))
        {
            Environment.ExitCode = 1;
            return;
        }

        var planType = estimated ? "estimated" : "actual";
        Console.Error.WriteLine($"Capturing {planType} plans from {server}/{database}");

        var (serverMetadata, captureActual) = await ReadFactsForCaptureAsync(
            server,
            () => CliConnectionResolver.FetchServerMetadataAsync(connectionString),
            (sqlText, isAzureSqlDb, leftOpen) => ActualPlanExecutor.ExecuteForActualPlanAsync(
                connectionString, database, sqlText,
                planXml: null, isolationLevel: null,
                isAzureSqlDb: isAzureSqlDb, timeoutSeconds: timeout,
                CancellationToken.None,
                transactionLeftOpen: leftOpen));

        Console.Error.WriteLine();

        // Process each SQL input sequentially
        var total = sqlInputs.Count;
        var errors = 0;

        for (int i = 0; i < total; i++)
        {
            var (name, sqlText) = sqlInputs[i];
            var label = total > 1 ? $"[{i + 1}/{total}] {name}" : name;

            var succeeded = await CaptureAndWriteAsync(
                name, label, sqlText,
                leftOpen => estimated
                    ? EstimatedPlanExecutor.GetEstimatedPlanAsync(connectionString, database, sqlText, timeout)
                    : captureActual(sqlText, leftOpen),
                outDir, outputFormat, compact, warningsOnly, analyzerConfig, serverMetadata, Console.Error);
            if (!succeeded)
                errors++;
        }

        // Summary
        if (total > 1)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Processed {total} files: {total - errors} succeeded, {errors} failed");
        }
        Console.Error.WriteLine(TerminalText.Safe($"Output: {outDir}"));

        if (errors > 0)
            Environment.ExitCode = 1;
    }

    /// <summary>
    /// Reads the server's facts, for the analysis, and gives back the actual-plan run of one input,
    /// which writes no USE where the facts say the server cannot take one.
    /// </summary>
    /// <param name="fetchFacts">Reads the facts, or gives null when they cannot be read.</param>
    /// <param name="runActual">Runs one input's SQL; its second argument is whether to leave USE out.</param>
    internal static async Task<(ServerMetadata? Facts, Func<string, Action, Task<string?>> CaptureActual)>
        ReadFactsForCaptureAsync(
            string server,
            Func<Task<ServerMetadata?>> fetchFacts,
            Func<string, bool, Action, Task<string?>> runActual)
    {
        var facts = await fetchFacts();
        var isAzureSqlDb = AzureSql.IsAzureSqlDatabase(facts?.EngineEdition, server);
        return (facts, (sqlText, leftOpen) => runActual(sqlText, isAzureSqlDb, leftOpen));
    }

    /// <summary>
    /// Captures the plan of one SQL input and writes its .sqlplan and analysis files. A run that fails
    /// after it captured plans writes those the same way, and says so on <paramref name="error"/>.
    /// </summary>
    /// <param name="capture">Runs the SQL and returns the plan XML. It calls the action it is given when
    /// the script leaves a transaction open.</param>
    /// <returns>False when the input failed.</returns>
    internal static async Task<bool> CaptureAndWriteAsync(
        string name, string label, string sqlText, Func<Action, Task<string?>> capture,
        string outDir, string outputFormat, bool compact, bool warningsOnly,
        AnalyzerConfig analyzerConfig, ServerMetadata? serverMetadata, TextWriter error)
    {
        var planPath = Path.Combine(outDir, $"{name}.sqlplan");
        var planWritten = false;
        var succeeded = false;

        /* The files this input can write, as they were before it ran. One that is still so after a
           failure is from an earlier run, and could be taken for the output of this one. */
        var earlier = new[] { planPath, Path.Combine(outDir, $"{name}.analysis.json"), Path.Combine(outDir, $"{name}.analysis.txt") }
            .Where(File.Exists)
            .Select(path => (Name: path, Written: File.GetLastWriteTimeUtc(path)))
            .ToList();

        // Writes the .sqlplan file and the analysis files, and returns how many statements the plan has.
        async Task<int> WriteFilesAsync(string planXml, string? capturedQueryText)
        {
            await OutputFile.WriteAsync(planPath, planXml);
            planWritten = true;

            var plan = PlanAnalysisRunner.Analyze(planXml, analyzerConfig, serverMetadata);
            if (PlanAnalysisRunner.ParseFailure(plan) is { } parseFailure)
                throw new InvalidOperationException(parseFailure);
            var result = ResultMapper.Map(plan, $"{name}.sql", serverMetadata, capturedQueryText);
            var statements = result.Summary.TotalStatements;

            await PlanAnalysisRunner.WriteResultFilesAsync(
                result, outDir, name, outputFormat, compact ? CompactJsonOptions : JsonOptions, warningsOnly);
            return statements;
        }

        try
        {
            error.Write($"{TerminalText.Safe(label)} ... ");
            var sw = Stopwatch.StartNew();
            var leftOpen = false;
            var planXml = await capture(() => leftOpen = true);
            sw.Stop();

            if (string.IsNullOrEmpty(planXml))
            {
                error.WriteLine($"NO PLAN ({sw.Elapsed.TotalSeconds:F1}s)");
                if (leftOpen) error.WriteLine(ActualPlanExecutor.OpenTransactionRollsBack);
                return false;
            }

            /* This path just executed sqlText itself, so a single-statement query past the showplan
               cap gets its full text in the output instead of the plan's 4,000-character stub (#502). */
            await WriteFilesAsync(planXml, sqlText);

            error.WriteLine($"OK ({sw.Elapsed.TotalSeconds:F1}s)");
            if (leftOpen) error.WriteLine(ActualPlanExecutor.OpenTransactionRollsBack);
            return succeeded = true;
        }
        catch (CaptureFailedException ex) when (ex.PlanXml != null)
        {
            error.WriteLine(DescribeFailure(ex));
            try
            {
                /* No captured text: it is the whole script, and these plans are only part of its run. */
                var kept = await WriteFilesAsync(ex.PlanXml, capturedQueryText: null);
                error.WriteLine(TerminalText.Safe(
                    $"Kept {kept} {(kept == 1 ? "plan" : "plans")} from the statements that ran: {planPath}"));
            }
            catch (Exception writeError)
            {
                error.WriteLine(
                    $"Could not write all the files for the plans from the statements that ran: {TerminalText.Safe(writeError.Message)}");
                if (planWritten) error.WriteLine(TerminalText.Safe($"The plans are in {planPath}"));
            }
            return false;
        }
        catch (Exception ex)
        {
            error.WriteLine(DescribeFailure(ex));
            return false;
        }
        finally
        {
            var left = succeeded
                ? []
                : earlier.Where(f => File.Exists(f.Name) && File.GetLastWriteTimeUtc(f.Name) == f.Written)
                    .Select(f => f.Name)
                    .ToList();
            if (left.Count > 0)
                error.WriteLine(TerminalText.Safe($"Left from an earlier run, not replaced: {string.Join(", ", left)}"));
        }
    }

    /// <summary>
    /// The line a failed capture prints: "SQL ERROR:" when the server said no, however the run
    /// wrapped what it said, and "ERROR:" for everything else.
    /// </summary>
    internal static string DescribeFailure(Exception error)
    {
        var cause = error;
        while (cause is CaptureFailedException or BatchExecutionException or SessionSetupException
            && cause.InnerException != null)
        {
            cause = cause.InnerException;
        }

        var prefix = cause is SqlException ? "SQL ERROR" : "ERROR";
        return $"{prefix}: {TerminalText.Safe(error.Message)}";
    }

    #endregion
}
