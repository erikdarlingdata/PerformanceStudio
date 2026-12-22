using System;
using System.Text.Json.Serialization;
using PlanViewer.Core.Output;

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
    public required string Source { get; init; }
    public required ParsedPlan Plan { get; init; }
    public AnalysisResult? Analysis { get; init; }
    public string? RawPlanXml { get; init; }
    public string? DatabaseName { get; init; }
    public string? QueryText { get; init; }
    /// <summary>The server the plan came from, by name only, or null when unknown.</summary>
    public string? ConnectionInfo { get; init; }

    /// <summary>
    /// The database the plan was captured in, when that is not already <see cref="DatabaseName"/>.
    /// Kept apart because a repro script takes the plan's own database before this one.
    /// </summary>
    public string? OriginDatabase { get; init; }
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
