using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PlanViewer.Cli;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Tests;

/// <summary>The output and option faults of #883 (--warnings-only has its own class).</summary>
public class CliOutputFaultsTests
{
    private static string PlanPath(string plan) => Path.Combine(AppContext.BaseDirectory, "Plans", plan);

    private static Task<CliProcess.Outcome> Run(string directory, params string[] args) =>
        CliProcess.RunAsync(directory, TestContext.Current.CancellationToken, args);

    private static async Task InTempDirectory(Func<string, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("planview-883-");
        try
        {
            await test(directory.FullName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static AnalysisResult OneStatement(StatementResult statement) => new() { Statements = [statement] };

    // ---- Parameters

    [Theory]
    [InlineData("(4)", "(2)", "compiled (4), runtime (2)")]
    [InlineData("(4)", "(4)", "(4)")]
    [InlineData("(4)", null, "(4)")]
    [InlineData(null, "(100000)", "runtime (100000)")]
    [InlineData(null, null, "?")]
    public void TextPrintsTheParameterValuesThePlanHas(string? compiled, string? runtime, string expected)
    {
        var statement = new StatementResult
        {
            Parameters = [new ParameterResult { Name = "@r", DataType = "int", CompiledValue = compiled, RuntimeValue = runtime }]
        };

        var text = TextFormatter.Format(OneStatement(statement)).Replace("\r\n", "\n");

        Assert.Contains($"  @r int = {expected}\n", text);
    }

    // ---- Operator warning order

    private static WarningResult OperatorWarning(string name, double benefit, string message = "Data only") => new()
    {
        Type = "T",
        Severity = "Critical",
        Operator = name,
        NodeId = 0,
        MaxBenefitPercent = benefit,
        Message = message
    };

    private static string[] OperatorOrder(params WarningResult[] warnings)
    {
        var statement = new StatementResult { OperatorTree = new OperatorResult { Warnings = [.. warnings] } };
        var text = TextFormatter.Format(OneStatement(statement));
        return Regex.Matches(text, @"^  \[Critical\] (\w+)", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToArray();
    }

    [Fact]
    public void AWarningWithNoExplanation_IsNotPulledUpBesideALargerOne()
    {
        var order = OperatorOrder(
            OperatorWarning("small", 1),
            OperatorWarning("middle", 50, "Data. The explanation."),
            OperatorWarning("large", 90));

        Assert.Equal(["large", "middle", "small"], order);
    }

    [Fact]
    public void GroupsGoByTheirLargestBenefit_AndKeepBenefitOrderInside()
    {
        var order = OperatorOrder(
            OperatorWarning("groupSmall", 3, "B. The same."),
            OperatorWarning("alone", 80),
            OperatorWarning("groupLarge", 80, "A. The same."),
            OperatorWarning("largest", 95, "C. The other."),
            OperatorWarning("last", 2));

        // "alone" ties with the group's largest and has nothing smaller, so it goes before the group.
        Assert.Equal(["largest", "alone", "groupLarge", "groupSmall", "last"], order);
    }

    [Fact]
    public async Task OperatorWarningsOfARealPlan_ListTheLargestBenefitFirst()
    {
        var run = await Run(
            AppContext.BaseDirectory, "analyze", PlanPath("param-sniffing-posttypeid2.sqlplan"), "-o", "text");

        var section = run.StandardOutput[run.StandardOutput.IndexOf("Operator warnings:", StringComparison.Ordinal)..];
        var benefits = Regex.Matches(section, @"\(up to ([\d.,]+)% benefit\)")
            .Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .ToList();

        // Only the first: a group goes by its largest benefit and keeps smaller ones beside it.
        Assert.True(benefits.Count > 3);
        Assert.Equal(benefits.Max(), benefits[0]);
    }

    // ---- Bullets

    [Fact]
    public async Task TextHasHyphenBullets_AndJsonKeepsTheBullets()
    {
        var plan = PlanPath("spill_plan.sqlplan");

        var text = await Run(AppContext.BaseDirectory, "analyze", plan, "-o", "text");
        var json = await Run(AppContext.BaseDirectory, "analyze", plan);

        Assert.Contains("\\u2022 ", json.StandardOutput);
        Assert.DoesNotContain('\u2022', text.StandardOutput);
        Assert.Matches(@"(?m)^      - ", text.StandardOutput);
    }

    [Fact]
    public void WritingTheText_LeavesTheResultWithItsBullets()
    {
        const string message = "Spilled. \u2022 one \u2022 two";
        var statement = new StatementResult
        {
            Warnings = [OperatorWarning("statement", 1, message)],
            OperatorTree = new OperatorResult { Warnings = [OperatorWarning("node", 2, message)] },
            OperatorWarnings = [OperatorWarning("listed", 3, message)]
        };
        var writer = new StringWriter();

        CliTextReport.Write(OneStatement(statement), writer);

        Assert.DoesNotContain('\u2022', writer.ToString());
        Assert.Contains("- one - two", writer.ToString());
        Assert.Equal(message, statement.Warnings[0].Message);
        Assert.Equal(message, statement.OperatorTree.Warnings[0].Message);
        Assert.Equal(message, statement.OperatorWarnings[0].Message);
    }

    [Fact]
    public async Task FilesWithWarningsOnly_ListOperatorWarningsInBothFormats()
    {
        await InTempDirectory(async directory =>
        {
            var plan = PlanAnalysisRunner.Analyze(
                await File.ReadAllTextAsync(PlanPath("spill_plan.sqlplan"), TestContext.Current.CancellationToken),
                AnalyzerConfig.Default);
            var result = ResultMapper.Map(plan, "spill_plan.sqlplan");

            // The writer batch mode and query-store share.
            await PlanAnalysisRunner.WriteResultFilesAsync(
                result, directory, "q", "both", AnalysisJson.IndentedWithoutNulls, warningsOnly: true);

            var json = await File.ReadAllTextAsync(Path.Combine(directory, "q.analysis.json"), TestContext.Current.CancellationToken);
            var text = await File.ReadAllTextAsync(Path.Combine(directory, "q.analysis.txt"), TestContext.Current.CancellationToken);

            Assert.Contains("\"operator_warnings\"", json);
            Assert.DoesNotContain("\"operator_tree\"", json);
            Assert.Contains("\\u2022 ", json);
            Assert.Contains("Operator warnings:", text);
            Assert.DoesNotContain('\u2022', text);
            Assert.Equal(
                result.Summary.TotalWarnings + result.Summary.InfoFindings + result.Summary.SuppressedWarnings,
                Regex.Matches(text, @"^  \[(Critical|Warning|Info)\]", RegexOptions.Multiline).Count);
        });
    }

    [Fact]
    public async Task FullJson_HasNoOperatorWarningsKey()
    {
        var run = await Run(AppContext.BaseDirectory, "analyze", PlanPath("spill_plan.sqlplan"));

        Assert.DoesNotContain("operator_warnings", run.StandardOutput);
        using var json = JsonDocument.Parse(run.StandardOutput, AnalysisJson.Document);
        Assert.True(json.RootElement.GetProperty("statements")[0].TryGetProperty("operator_tree", out _));
    }

    // ---- Options and messages

    [Fact]
    public async Task ASqlFileWithoutAServer_SaysItNeedsOne()
    {
        await InTempDirectory(async directory =>
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "q.sql"), "SELECT 1;", TestContext.Current.CancellationToken);

            var run = await Run(directory, "analyze", "q.sql");

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("A .sql file needs --server", run.StandardError);
            Assert.DoesNotContain("Could not parse", run.StandardError);
        });
    }

    [Fact]
    public async Task ServerOptionsWithoutAServer_EachGetALine_AndTheExitCodeStays()
    {
        await InTempDirectory(async directory =>
        {
            var run = await Run(
                directory, "analyze", PlanPath("row_goal_plan.sqlplan"),
                "--output-dir", "out", "-q", "SELECT 1", "--password", "x", "--compact");

            Assert.Equal(0, run.ExitCode);
            foreach (var option in new[] { "--output-dir", "--query", "--password" })
                Assert.Contains($"Note: {option} is ignored without --server.", run.StandardError);
            Assert.DoesNotContain("--compact is ignored", run.StandardError);
            Assert.False(Directory.Exists(Path.Combine(directory, "out")));
        });
    }

    [Fact]
    public async Task StdinWithAFile_SaysTheFileIsNotRead()
    {
        var plan = PlanPath("row_goal_plan.sqlplan");
        var xml = (await File.ReadAllTextAsync(plan, TestContext.Current.CancellationToken))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");

        var run = await CliProcess.RunWithInputAsync(
            AppContext.BaseDirectory, xml, TestContext.Current.CancellationToken,
            "analyze", plan, "--stdin", "-o", "text", "--compact");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Note: the file is not read, because --stdin was given.", run.StandardError);
        Assert.Contains("Note: --compact is ignored with --output text.", run.StandardError);
    }

    [Fact]
    public async Task APasswordWithoutALogin_GetsALine_WithAServer()
    {
        await InTempDirectory(async directory =>
        {
            // No --database, so the command stops before it connects, and the assertion below says it did.
            var analyze = await Run(
                directory, "analyze", "--server", "no-such-server.invalid", "-q", "SELECT 1", "--password", "x", "--stdin");
            // --top 0 stops query-store before it connects.
            var queryStore = await Run(
                directory, "query-store", "--server", "no-such-server.invalid", "--database", "d",
                "--password", "x", "--escape-brackets", "--top", "0");

            Assert.Contains("Note: --password is ignored without --login.", analyze.StandardError);
            Assert.Contains("Note: --stdin is ignored with --server.", analyze.StandardError);
            Assert.Contains("Note: --password is ignored without --login.", queryStore.StandardError);
            Assert.Contains("Note: --escape-brackets is ignored", queryStore.StandardError);
            Assert.Contains("--database is required when using --server", analyze.StandardError);
            Assert.Contains("--top must be >= 1", queryStore.StandardError);
        });
    }

    [Fact]
    public async Task APlanFileWithAServer_IsReadWithoutIt_AndSaysWhatItIgnores()
    {
        await InTempDirectory(async directory =>
        {
            var run = await Run(
                directory, "analyze", PlanPath("row_goal_plan.sqlplan"),
                "--server", "no-such-server.invalid", "--database", "d", "--login", "u", "--password", "x",
                "--output-dir", "out", "--estimated", "--trust-cert", "--timeout", "5");

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("plan_source", run.StandardOutput);
            foreach (var option in new[] { "--output-dir", "--estimated", "--trust-cert", "--timeout" })
                Assert.Contains($"Note: {option} is ignored for a .sqlplan file.", run.StandardError);
            Assert.False(Directory.Exists(Path.Combine(directory, "out")));
        });
    }

    [Fact]
    public async Task AFileGivenWithAQueryAndAServer_SaysTheFileIsNotRead()
    {
        await InTempDirectory(async directory =>
        {
            // No --database, so the command stops before it connects.
            var run = await Run(
                directory, "analyze", PlanPath("row_goal_plan.sqlplan"),
                "--server", "no-such-server.invalid", "-q", "SELECT 1", "--estimated");

            Assert.Contains("Note: the file is not read, because --query was given.", run.StandardError);
            Assert.DoesNotContain("is ignored for a .sqlplan file", run.StandardError);
            Assert.Contains("--database is required when using --server", run.StandardError);
        });
    }

    [Theory]
    [InlineData("windows", "--password")]
    [InlineData("windows", "--password-stdin")]
    [InlineData("entra", "--password")]
    [InlineData("entra", "--password-stdin")]
    public async Task APasswordThatTheAuthValueDoesNotUse_IsNamedOnce(string auth, string option)
    {
        await InTempDirectory(async directory =>
        {
            // No --database, so the command stops before it connects.
            string[] args = ["analyze", "--server", "no-such-server.invalid", "--auth", auth, "-q", "SELECT 1", option];
            if (option == "--password")
                args = [.. args, "x"];

            var run = await CliProcess.RunWithInputAsync(directory, "x\n", TestContext.Current.CancellationToken, args);

            Assert.Contains($"Note: --auth {auth} does not use {option}.", run.StandardError);
            Assert.DoesNotContain("is ignored without --login", run.StandardError);
            Assert.Contains("--database is required when using --server", run.StandardError);
        });
    }

    [Theory]
    [InlineData("plan.xml")]
    [InlineData("plan")]
    public async Task AFileTheLivePathDoesNotTake_IsAnsweredWithWhatItTakes(string name)
    {
        await InTempDirectory(async directory =>
        {
            File.Copy(PlanPath("row_goal_plan.sqlplan"), Path.Combine(directory, name));

            // Refused by its name, before anything connects.
            var run = await Run(
                directory, "analyze", name,
                "--server", "no-such-server.invalid", "--database", "d", "--login", "u", "--password", "x");

            Assert.Equal(1, run.ExitCode);
            Assert.Contains(
                $"Unsupported file type: {name}. With --server, use a .sql file to run or a .sqlplan file to read.",
                run.StandardError);
        });
    }

    [Theory]
    [InlineData("0x1AB2C3D4E5F60718", true)]
    [InlineData("0X00e1987cd1c28b4c", true)]
    [InlineData("0x1AB2C3D4", false)]
    [InlineData("0x1AB2C3D4E5F607", false)]
    [InlineData("1AB2C3D4E5F60718", true)]
    [InlineData(" 1ab2c3d4e5f60718 ", true)]
    [InlineData("0x", false)]
    [InlineData("0x123", false)]
    [InlineData("0x1AB2C3D4E5F6071899", false)]
    [InlineData("0xNOTHEX", false)]
    [InlineData("", false)]
    public void AHashValueTheQueryCannotConvert_IsRefusedByName(string value, bool accepted)
    {
        foreach (var option in new[] { "--query-hash", "--plan-hash" })
        {
            var parsed = CliRoot.Create(null).Parse(["query-store", "-s", "x", "-d", "y", option, value]);

            if (accepted)
                Assert.Empty(parsed.Errors);
            else
                Assert.Contains(parsed.Errors, e => e.Message.Contains($"not recognized for {option}.")
                    && e.Message.Contains("16 hex digits, with or without 0x"));
        }
    }

    [Theory]
    [InlineData("1AB2C3D4E5F60718", "0x1AB2C3D4E5F60718")]
    [InlineData(" 0X00e1987cd1c28b4c ", "0x00e1987cd1c28b4c")]
    public void AHashValue_IsPassedOnWithIts0x(string value, string passedOn)
    {
        foreach (var option in new[] { "--query-hash", "--plan-hash" })
        {
            var parsed = CliRoot.Create(null).Parse(["query-store", "-s", "x", "-d", "y", option, value]);

            Assert.Equal(passedOn, parsed.GetValue<string>(option));
        }
    }

    [Theory]
    [InlineData("memory", "Total Mem Used")]
    [InlineData("avg-memory", "Avg Mem Used")]
    public async Task TheMemoryRankings_AreLabelledAsMemoryUsed(string orderBy, string header)
    {
        await InTempDirectory(async directory =>
        {
            await QueryStoreCommand.AnalyzePlansAsync(
                [], "TestServer", "TestDb", orderBy, hoursBack: 24, directory, outputFormat: "text",
                compact: false, warningsOnly: false, AnalyzerConfig.Default, serverMetadata: null, new StringWriter());

            var summary = await File.ReadAllTextAsync(
                Path.Combine(directory, QueryStoreCommand.SummaryFileName), TestContext.Current.CancellationToken);
            Assert.Contains(header, summary);
            Assert.DoesNotContain("Grant", summary);
        });
    }

    [Theory]
    [InlineData("a\r\nb", "a\nb")]
    [InlineData("a\rb", "a?b")]
    public void ALineBreakInErrorText_IsANewLine_NotAQuestionMark(string text, string expected) =>
        Assert.Equal(expected, TerminalText.Safe(text));

    // ---- .env

    [Theory]
    [InlineData("PLANVIEW_SERVER= # put your server here", "")]
    [InlineData("PLANVIEW_PASSWORD= \t# old: hunter2", "")]
    [InlineData("PLANVIEW_PASSWORD=#starts-with-hash", "#starts-with-hash")]
    [InlineData("PLANVIEW_PASSWORD=\"# quoted\"", "# quoted")]
    [InlineData("PLANVIEW_PASSWORD=pa#ss # note", "pa#ss")]
    public void AValueThatIsOnlyAComment_IsEmpty(string line, string expected) =>
        Assert.Equal(expected, ConnectionHelper.ParseEnvLine(line)!.Value.Value);

    private static EnvFile Env(params string[] lines) => new(
        ".env",
        lines.Select(l => ConnectionHelper.ParseEnvLine(l)!.Value)
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase));

    private static readonly ConnectionSettings NoSettings = new(null, null, null, null);

    [Fact]
    public void EmptyServerLoginAndPassword_CountAsNotSet()
    {
        var noServer = Env("PLANVIEW_SERVER=", "PLANVIEW_LOGIN=sa");
        Assert.Null(noServer.Fill(NoSettings).Server);

        var env = Env("PLANVIEW_SERVER=a", "PLANVIEW_LOGIN= # optional", "PLANVIEW_PASSWORD=");
        var settings = env.Fill(NoSettings);
        Assert.Null(settings.Login);
        Assert.Null(env.PasswordFor(settings with { Login = "sa" }));
        Assert.Contains("PLANVIEW_SERVER", env.Notice);
        Assert.DoesNotContain("PLANVIEW_LOGIN", env.Notice);
        Assert.DoesNotContain("PLANVIEW_PASSWORD", env.Notice);

        // Nothing to ignore on another server either.
        var other = Env("PLANVIEW_SERVER=a", "PLANVIEW_LOGIN=");
        other.Fill(NoSettings with { Server = "b" });
        Assert.Empty(other.Warnings);
    }

    [Theory]
    [InlineData("PLANVIEW_SERVER=SqlOne", "SqlOne", true)]
    [InlineData("PLANVIEW_SERVER=SqlOne", "sqlone", true)]
    [InlineData("PLANVIEW_SERVER=SqlOne", "SqlTwo", false)]
    [InlineData("PLANVIEW_SERVER=SqlOne", "SqlOne,1433", false)]
    [InlineData("PLANVIEW_SERVER=", "SqlOne", false)]
    [InlineData("PLANVIEW_DATABASE=d", "SqlOne", false)]
    public void TrustCertFromTheFile_AppliesOnlyToTheServerTheFileNames(string fileLine, string server, bool trusted)
    {
        var env = Env(fileLine, "PLANVIEW_TRUST_CERT=true");

        var settings = env.Fill(NoSettings with { Server = server });

        Assert.Equal(trusted, settings.TrustCert);
        Assert.Equal(!trusted, env.Warnings.Any(w => w.Contains("PLANVIEW_TRUST_CERT")));
    }

    [Theory]
    [InlineData("good.xml")]
    [InlineData("good")]
    public async Task APlanInAnyFileThatIsNotSql_IsReadOffline_BesideAnEnvFile(string name)
    {
        await InTempDirectory(async directory =>
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, ".env"),
                "PLANVIEW_SERVER=no-such-server.invalid\nPLANVIEW_DATABASE=d",
                TestContext.Current.CancellationToken);
            File.Copy(PlanPath("row_goal_plan.sqlplan"), Path.Combine(directory, name));

            var run = await Run(directory, "analyze", name);

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("plan_source", run.StandardOutput);
            Assert.DoesNotContain("Using settings from", run.StandardError);
        });
    }
}
