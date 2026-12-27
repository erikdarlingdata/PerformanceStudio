using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Models;

/// <summary>
/// Container for a loaded plan and its detached analysis projection. The references are
/// init-only; the historical nested plan and output models remain mutable.
/// </summary>
public sealed class PlanSession
{
    public required string SessionId { get; init; }
    /// <summary>
    /// The name the plan goes by. With <see cref="LabelSource"/> set it is read each time, so a
    /// renamed tab needs no update here; the label set at load is the fallback.
    /// </summary>
    public required string Label
    {
        get => LabelSource?.Invoke() ?? _label;
        init => _label = value;
    }
    private readonly string _label = "";

    /// <summary>
    /// Reads the current name, or null to keep the one set at load. It is called on whatever
    /// thread asks for <see cref="Label"/>, so it must be safe to call from any thread.
    /// </summary>
    public Func<string?>? LabelSource { get; init; }

    /// <summary>The name <see cref="LabelSource"/> read last, given without reading it again.</summary>
    public Func<string?>? KeptLabelSource { get; init; }

    /// <summary><see cref="Label"/> for a caller that must not wait for a new read.</summary>
    internal string KeptLabel => KeptLabelSource?.Invoke() ?? _label;
    public required string Source { get; init; }
    public required ParsedPlan Plan { get; init; }
    public AnalysisResult? Analysis { get; init; }
    public string? RawPlanXml { get; init; }
    public string? DatabaseName { get; init; }
    public string? QueryText { get; init; }

    /// <summary>The note and each batch's values, when <see cref="QueryText"/> was rebuilt from another plan's
    /// statements for a run. Null for any other text.</summary>
    public PlanQueryText? RunText { get; init; }

    /// <summary>The server the plan came from, by name only, or null when unknown.</summary>
    public string? ConnectionInfo { get; init; }

    /// <summary>
    /// The database the plan was captured in, when that is not already <see cref="DatabaseName"/>.
    /// A repro script and the plan list take it before a name read from the plan.
    /// </summary>
    public string? OriginDatabase { get; init; }

    /// <summary>
    /// Whether the plan was captured on a server that cannot <c>USE</c> another database, which a
    /// repro script has to know. Null for a plan from no server. It is read when the script is
    /// asked for, on whatever thread asks, because the server's facts can arrive after the plan.
    /// </summary>
    public Func<bool>? CapturedOnAzureSqlDatabase { get; init; }

    /// <summary>
    /// Reads the facts of the server the plan came from, for a session without an
    /// <see cref="Analysis"/>. It is read when a report is asked for, on whatever thread asks,
    /// because the facts can arrive after the plan.
    /// </summary>
    public Func<ServerMetadata?>? ServerFacts { get; init; }

    /// <summary>
    /// The database the plan list names, for the whole plan: <see cref="DatabaseName"/>, else
    /// <see cref="OriginDatabase"/>, else the one its statements' object references name, those inside
    /// a function included. Null when those name none or several. The repro script reads them for each
    /// statement on its own and leaves the statements inside a function out.
    /// </summary>
    internal string? ListedDatabase
    {
        get
        {
            if ((DatabaseName ?? OriginDatabase) is { } capturedIn)
                return capturedIn;

            /* Kept, because the plan XML does not change. Two calls at the same time can both parse
               it. They get the same names, so it does not matter whose are kept. */
            var named = _namedDatabases ??= PlanDatabase.Names(RawPlanXml ?? Plan.RawXml);
            return named.Count == 1 ? named[0] : null;
        }
    }

    private IReadOnlyList<string>? _namedDatabases;
    public int StatementCount { get; init; }
    public bool HasActualStats { get; init; }
    public int WarningCount { get; init; }
    public int CriticalWarningCount { get; init; }
    public int MissingIndexCount { get; init; }
}

public sealed class PlanSessionSummary
{
    public string SessionId { get; init; } = "";
    public string Label { get; init; } = "";
    public string Source { get; init; } = "";

    [JsonPropertyName("server")]
    public string? Server { get; init; }

    [JsonPropertyName("database")]
    public string? Database { get; init; }

    public int StatementCount { get; init; }
    public int WarningCount { get; init; }
    public int CriticalWarningCount { get; init; }
    public int MissingIndexCount { get; init; }
    public bool HasActualStats { get; init; }
}
