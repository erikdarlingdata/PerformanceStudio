using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Cli.Commands;

/// <summary>
/// Shared plan-analysis pipeline and per-result file output for the CLI commands.
/// Previously the parse -> analyze -> score sequence and the json/text/both file
/// writing were duplicated across analyze (offline + live) and querystore.
/// </summary>
public static class PlanAnalysisRunner
{
    /// <summary>
    /// Parses plan XML and runs the analysis + benefit-scoring pipeline. Pass
    /// serverMetadata for live captures (enables server-context rules); pass null
    /// for offline .sqlplan files.
    /// </summary>
    public static ParsedPlan Analyze(string planXml, AnalyzerConfig config, ServerMetadata? serverMetadata = null) =>
        PlanAnalysisPipeline.Analyze(planXml, config, serverMetadata);

    /// <summary>
    /// The message to show when the plan XML could not be parsed into a plan with at least one
    /// statement, or null when it could. The pipeline skips analysis for such a plan, and whatever
    /// parsed before a failure is partial, so writing it out would look like a clean result with no
    /// findings. A plan nested deeper than MaxParseDepth is refused this way (#589). So is XML that
    /// parses but holds no statement, such as a file that is not a showplan: it used to be caught
    /// only by the single-file path, and the live and Query Store paths wrote an empty result for it.
    /// </summary>
    public static string? ParseFailure(ParsedPlan plan) =>
        !string.IsNullOrWhiteSpace(plan.ParseError)
            ? $"Could not parse the plan XML: {plan.ParseError}"
            : PlanStatements.NoStatementsMessage(plan);

    /// <summary>
    /// The parser of a file or folder value. A value the platform takes for no path at all ("" anywhere,
    /// spaces on Windows, as an unset variable in a script gives) is a parse error. Without this parser
    /// System.CommandLine ends some of them in a stack trace.
    /// </summary>
    /// <param name="create">Makes the FileInfo or DirectoryInfo.</param>
    /// <param name="name">The option or argument, as the message names it.</param>
    public static Func<ArgumentResult, T?> PathParser<T>(Func<string, T> create, string name)
        where T : FileSystemInfo =>
        result =>
        {
            if (result.Tokens.Count == 0)
                return null;
            try
            {
                return create(result.Tokens[^1].Value);
            }
            catch (ArgumentException)
            {
                result.AddError($"{name} needs a path, and the value given is blank.");
                return null;
            }
        };

    /// <summary>
    /// Creates the output directory. When it cannot, it writes one line that names the folder to
    /// <paramref name="error"/> and returns false.
    /// </summary>
    public static bool TryCreateOutputDirectory(string outDir, TextWriter error)
    {
        try
        {
            Directory.CreateDirectory(outDir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine(TerminalText.Safe($"Could not create the output directory {outDir}: {ex.Message}"));
            return false;
        }
    }

    /// <summary>
    /// Serializes an analysis result, and says what went wrong when the operator tree is too
    /// deep for AnalysisJson.MaxDepth, instead of the serializer's "possible object cycle" (#589).
    /// </summary>
    public static string SerializeResult(AnalysisResult result, JsonSerializerOptions jsonOptions)
    {
        try
        {
            return JsonSerializer.Serialize(result, jsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"{AnalysisJson.TooDeepMessage} Use --output text, or --warnings-only to leave out the operator tree.",
                exception);
        }
    }

    /// <summary>
    /// What --warnings-only does to a result: each statement's operator tree goes, and the warnings that
    /// were on its operators move to <see cref="StatementResult.OperatorWarnings"/>. The summary counts
    /// them, so dropping them with the tree would report warnings that the output does not list.
    /// </summary>
    public static void KeepWarningsOnly(AnalysisResult result)
    {
        foreach (var statement in result.Statements)
        {
            if (statement.OperatorTree is not { } root)
            {
                // No operators, so none to move. The key is still written, as for every other statement.
                statement.OperatorWarnings = [];
                continue;
            }

            var warnings = new List<WarningResult>();
            // A stack of its own, not recursion: a plan can nest about 1,000 operators deep (#589).
            var pending = new Stack<OperatorResult>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                warnings.AddRange(node.Warnings);
                for (var i = node.Children.Count - 1; i >= 0; i--)
                    pending.Push(node.Children[i]);
            }

            statement.OperatorWarnings = warnings;
            statement.OperatorTree = null;
        }
    }

    /// <summary>The values --output accepts.</summary>
    public static readonly IReadOnlyList<string> OutputFormats = new[] { "json", "text", "both" };

    /// <summary>
    /// Builds the --output option for a command, so every command that takes it accepts the same
    /// values and refuses anything else while the command line is parsed, before the command does
    /// any work. An unknown value used to get through: the query-store command and "analyze
    /// --server" wrote no files for it and exited 0, and "analyze &lt;file&gt;" printed json.
    ///
    /// <para>Any letter case is accepted, as --order-by accepts it: "-o JSON" printed json for a
    /// single file before, and refusing it now would break a command line that worked. Read the
    /// value with <see cref="ReadOutputFormat"/>, which lowercases it.</para>
    /// </summary>
    public static Option<string> CreateOutputOption(string description, string defaultFormat)
    {
        var option = new Option<string>("--output", "-o")
        {
            Description = description,
            DefaultValueFactory = _ => defaultFormat
        };
        // Help shows <both|json|text> from these, and shell completion offers them.
        option.CompletionSources.Add(OutputFormats.ToArray());
        option.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<string>();
            if (value is not null && !OutputFormats.Contains(value.ToLowerInvariant()))
            {
                result.AddError(
                    $"Argument '{TerminalText.Safe(value)}' not recognized for --output. Must be one of: {string.Join(", ", OutputFormats)}");
            }
        });
        return option;
    }

    /// <summary>
    /// The --output value in lowercase, the form the commands and <see cref="WriteResultFilesAsync"/>
    /// compare against.
    /// </summary>
    public static string ReadOutputFormat(ParseResult parseResult, Option<string> option, string defaultFormat) =>
        (parseResult.GetValue(option) ?? defaultFormat).ToLowerInvariant();

    /// <summary>
    /// Writes {label}.analysis.json and/or {label}.analysis.txt into outDir per
    /// outputFormat ("json", "text", or "both"), honoring warningsOnly (see
    /// <see cref="KeepWarningsOnly"/>). Refuses any other format
    /// before it writes anything or changes the result, so a caller that did not go
    /// through <see cref="CreateOutputOption"/> cannot get an empty run that looks fine.
    /// </summary>
    public static async Task WriteResultFilesAsync(
        AnalysisResult result, string outDir, string label,
        string outputFormat, JsonSerializerOptions jsonOptions, bool warningsOnly)
    {
        if (!OutputFormats.Contains(outputFormat))
        {
            throw new ArgumentException(
                $"Unknown output format '{outputFormat}'. Use one of: {string.Join(", ", OutputFormats)}.",
                nameof(outputFormat));
        }

        if (warningsOnly)
            KeepWarningsOnly(result);

        if (outputFormat == "json" || outputFormat == "both")
        {
            var json = SerializeResult(result, jsonOptions);
            await File.WriteAllTextAsync(Path.Combine(outDir, $"{label}.analysis.json"), json);
        }

        if (outputFormat == "text" || outputFormat == "both")
        {
            var txtPath = Path.Combine(outDir, $"{label}.analysis.txt");
            using var writer = new StreamWriter(txtPath);
            CliTextReport.Write(result, writer);
        }
    }
}
