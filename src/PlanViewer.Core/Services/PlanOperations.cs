using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Services;

/// <summary>
/// Typed, renderer-free operations over plans loaded in a shared catalog.
/// </summary>
public sealed class PlanOperations
{
    internal const long DefaultMaxPlanFileBytes = 16L * 1024 * 1024;
    internal const int DefaultMaxSessions = 32;
    internal const int DefaultMaxStatements = 10_000;
    internal const int DefaultMaxOperators = 100_000;
    internal const int DefaultMaxConcurrentOpens = 2;
    internal const int DefaultMaxConcurrentQueries = 4;
    internal const int DefaultMaxWarningResults = 500;
    internal const int DefaultMaxMissingIndexResults = 100;
    internal const int DefaultMaxResponseTextLength = 4_096;

    private readonly IPlanCatalog _catalog;
    private readonly AnalyzerConfig _config;
    private readonly PlanResourceBudget _budget;
    private readonly bool _enforceQueryAdmission;

    public PlanOperations(IPlanCatalog catalog, AnalyzerConfig? config = null)
        : this(catalog, config, enforceQueryAdmission: true)
    {
    }

    internal PlanOperations(
        IPlanCatalog catalog,
        AnalyzerConfig? config,
        bool enforceQueryAdmission)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _config = config ?? ConfigLoader.Load();
        _budget = PlanResourceBudget.ForCatalog(_catalog);
        _enforceQueryAdmission = enforceQueryAdmission;
    }

    public async Task<PlanSessionSummary> OpenAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.GetExtension(path).Equals(".sqlplan", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only .sqlplan files can be opened.");

        using var openSlot = await _budget.AcquireOpenSlotAsync(cancellationToken).ConfigureAwait(false);
        return await OpenPathCoreAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlanSessionSummary> OpenAsync(
        FileStream stream,
        string label,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (!Path.GetExtension(label).Equals(".sqlplan", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(label).Equals(label, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The plan label must be a .sqlplan file name.");
        }

        using var openSlot = await _budget.AcquireOpenSlotAsync(cancellationToken).ConfigureAwait(false);
        return await OpenStreamCoreAsync(stream, label, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<PlanSessionSummary> OpenOwnedStreamAsync(
        Func<CancellationToken, ValueTask<(FileStream Stream, string Label, IAsyncDisposable Owner)>> streamFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamFactory);
        using var openSlot = await _budget.AcquireOpenSlotAsync(cancellationToken).ConfigureAwait(false);
        var source = await streamFactory(cancellationToken).ConfigureAwait(false);
        await using var owner = source.Owner.ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(source.Stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.Label);
        if (!Path.GetExtension(source.Label).Equals(".sqlplan", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(source.Label).Equals(source.Label, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The plan label must be a .sqlplan file name.");
        }

        return await OpenStreamCoreAsync(source.Stream, source.Label, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PlanSessionSummary> OpenPathCoreAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await OpenStreamCoreAsync(
            stream,
            Path.GetFileName(fullPath),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<PlanSessionSummary> OpenStreamCoreAsync(
        FileStream stream,
        string label,
        CancellationToken cancellationToken)
    {
        _budget.EnsureSessionCapacity(DefaultMaxSessions);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("The plan stream must be readable and seekable.", nameof(stream));
        if (stream.Position != 0)
            throw new ArgumentException("The plan stream must be positioned at the beginning.", nameof(stream));
        if (stream.Length > DefaultMaxPlanFileBytes)
        {
            throw new InvalidDataException(
                $"Plan file exceeds the {DefaultMaxPlanFileBytes / (1024 * 1024)} MiB size limit.");
        }

        var preflight = await PlanXmlPreflight.ValidateAsync(stream, cancellationToken).ConfigureAwait(false);
        using var retainedEstimate = _budget.ReserveRetainedEstimate(
            EstimateRetainedAnalysisBytes(stream.Length, preflight));
        var decodedPlan = await ReadPlanXmlAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(preflight.ContentHash, decodedPlan.ContentHash))
            throw new InvalidDataException("Plan file changed while it was being read.");
        cancellationToken.ThrowIfCancellationRequested();
        var planXml = decodedPlan.Content;
        if (string.IsNullOrWhiteSpace(planXml))
            throw new InvalidDataException("Plan file is empty.");

        var plan = await PlanAnalysisPipeline.AnalyzeAsync(
            planXml,
            _config,
            serverMetadata: null,
            cancellationToken,
            ValidateComplexity).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(plan.ParseError))
            throw new InvalidDataException($"Could not parse plan XML: {plan.ParseError}");
        if (!plan.Batches.SelectMany(batch => batch.Statements).Any())
            throw new InvalidDataException("Could not parse any statements from the plan XML.");

        var analysis = ResultMapper.MapCancellable(
            plan, label, metadata: null, capturedQueryText: null, cancellationToken);
        plan.RawXml = string.Empty;
        plan.Batches.Clear();
        var baseId = CreateBaseSessionId(Path.GetFileNameWithoutExtension(label));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var opaqueId = Guid.NewGuid().ToString("N")[..12];
            var sessionId = $"{baseId}-{opaqueId}";
            var session = new PlanSession
            {
                SessionId = sessionId,
                Label = label,
                Source = label,
                Plan = plan,
                Analysis = analysis,
                StatementCount = analysis.Summary.TotalStatements,
                HasActualStats = analysis.Summary.HasActualStats,
                WarningCount = analysis.Summary.TotalWarnings,
                CriticalWarningCount = analysis.Summary.CriticalWarnings,
                MissingIndexCount = analysis.Summary.MissingIndexes
            };

            if (_budget.TryRegister(session, DefaultMaxSessions, retainedEstimate))
                return ToSummary(session);
            _budget.EnsureSessionCapacity(DefaultMaxSessions);
        }
    }

    internal PlanSessionSummary AdmitSnapshot(
        PlanSession session,
        long sourceBytes,
        CancellationToken cancellationToken)
    {
        var result = TryAdmitSnapshot(session, sourceBytes, cancellationToken, out var summary);
        return result switch
        {
            PlanAdmissionResult.Admitted => summary!,
            PlanAdmissionResult.SessionLimit => throw new InvalidOperationException(
                $"The plan session limit of {DefaultMaxSessions} has been reached. Close a session before opening another plan."),
            _ => throw new InvalidOperationException(
                $"Opening this plan would exceed the aggregate {PlanResourceBudget.DefaultMaxEstimatedRetainedBytes / (1024 * 1024)} MiB retained-analysis estimate budget. Close a session before opening another plan.")
        };
    }

    /// <summary>
    /// Admits a detached analysis snapshot, or says which limit refused it. Closing other sessions can cure
    /// <see cref="PlanAdmissionResult.SessionLimit"/> and <see cref="PlanAdmissionResult.RetainedBytesBudget"/>,
    /// but not <see cref="PlanAdmissionResult.TooLargeForBudget"/>: that plan alone is over the whole budget.
    /// Any other failure (a duplicate session id, a bad argument, the operator limit) still throws.
    /// </summary>
    internal PlanAdmissionResult TryAdmitSnapshot(
        PlanSession session,
        long sourceBytes,
        CancellationToken cancellationToken,
        out PlanSessionSummary? summary)
    {
        summary = null;
        ArgumentNullException.ThrowIfNull(session);
        if (sourceBytes is < 0 or > DefaultMaxPlanFileBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceBytes),
                sourceBytes,
                $"Source bytes must be between 0 and {DefaultMaxPlanFileBytes}.");
        }
        if (session.Analysis is null)
            throw new ArgumentException("A detached analysis snapshot is required.", nameof(session));
        if (session.Plan.Batches.Count > 0 || !string.IsNullOrEmpty(session.Plan.RawXml))
            throw new ArgumentException("The parser graph must be released before snapshot admission.", nameof(session));

        cancellationToken.ThrowIfCancellationRequested();
        var estimate = EstimateSnapshotBytes(session, sourceBytes, cancellationToken);
        if (estimate > PlanResourceBudget.DefaultMaxEstimatedRetainedBytes)
            return PlanAdmissionResult.TooLargeForBudget;
        using var reservation = _budget.TryReserveRetainedEstimate(estimate);
        if (reservation is null)
            return PlanAdmissionResult.RetainedBytesBudget;
        switch (_budget.TryRegisterOutcome(session, DefaultMaxSessions, reservation))
        {
            case PlanResourceBudget.RegisterOutcome.SessionLimit:
                return PlanAdmissionResult.SessionLimit;
            case PlanResourceBudget.RegisterOutcome.Duplicate:
                throw new InvalidOperationException($"A plan session with ID '{session.SessionId}' is already registered.");
        }

        summary = ToSummary(session);
        return PlanAdmissionResult.Admitted;
    }

    /// <summary>
    /// The retained-bytes estimate charged for a detached snapshot: its source, its statements and
    /// operators, and the query text the session keeps (two bytes a character). The budget returns the
    /// same number when the session closes.
    /// </summary>
    internal static long EstimateSnapshotBytes(
        PlanSession session,
        long sourceBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Analysis is null)
            throw new ArgumentException("A detached analysis snapshot is required.", nameof(session));

        var operatorCount = CountSnapshotOperators(session.Analysis, cancellationToken);
        return checked(
            (sourceBytes * 2) +
            ((long)session.Analysis.Statements.Count * 2 * 1024) +
            (operatorCount * 4 * 1024) +
            ((long)(session.QueryText?.Length ?? 0) * 2));
    }

    /// <summary>
    /// True when closing all of <paramref name="sessionIds"/> would leave room for a plan with this
    /// estimate under both the session limit and the retained-bytes budget.
    /// </summary>
    internal bool CanMakeRoomByClosing(IEnumerable<string> sessionIds, long estimate) =>
        _budget.CanMakeRoomByClosing(sessionIds, estimate, DefaultMaxSessions);

    /// <summary>Bytes now reserved or retained against the budget.</summary>
    internal long RetainedEstimateBytes => _budget.ReservedAndRetainedEstimate;

    internal enum PlanAdmissionResult
    {
        Admitted,
        SessionLimit,
        RetainedBytesBudget,
        TooLargeForBudget
    }

    private static long CountSnapshotOperators(
        AnalysisResult analysis,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<OperatorResult>(
            analysis.Statements
                .Select(statement => statement.OperatorTree)
                .Where(operatorTree => operatorTree is not null)
                .Cast<OperatorResult>());
        long count = 0;
        while (pending.TryPop(out var operatorResult))
        {
            cancellationToken.ThrowIfCancellationRequested();
            count++;
            if (count > DefaultMaxOperators)
                throw new InvalidDataException($"Plan exceeds the {DefaultMaxOperators} operator complexity limit.");
            foreach (var child in operatorResult.Children)
                pending.Push(child);
        }
        return count;
    }

    private static long EstimateRetainedAnalysisBytes(
        long sourceBytes,
        PlanXmlPreflightResult preflight) =>
        checked(
            (sourceBytes * 2) +
            ((long)preflight.StatementCount * 2 * 1024) +
            ((long)preflight.OperatorCount * 4 * 1024) +
            ((long)preflight.ElementCount * 256) +
            ((long)preflight.AttributeCount * 128));

    private static async Task<DecodedPlan> ReadPlanXmlAsync(
        FileStream stream,
        CancellationToken cancellationToken)
    {
        stream.Position = 0;
        using var sha256 = SHA256.Create();
        await using var hashingStream = new CryptoStream(
            stream,
            sha256,
            CryptoStreamMode.Read,
            leaveOpen: true);
        using var reader = new StreamReader(
            hashingStream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 64 * 1024,
            leaveOpen: true);
        var content = new StringBuilder((int)Math.Min(stream.Length, DefaultMaxPlanFileBytes));
        var buffer = ArrayPool<char>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var charactersRead = await reader
                    .ReadAsync(buffer.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                if (charactersRead == 0)
                    break;
                if (stream.Position > DefaultMaxPlanFileBytes ||
                    content.Length + charactersRead > DefaultMaxPlanFileBytes)
                {
                    throw new InvalidDataException(
                        $"Plan file exceeds the {DefaultMaxPlanFileBytes / (1024 * 1024)} MiB size limit.");
                }

                content.Append(buffer, 0, charactersRead);
            }

            return new DecodedPlan(
                content.ToString(),
                sha256.Hash?.ToArray()
                    ?? throw new InvalidDataException("Could not hash the decoded plan XML."));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private readonly record struct DecodedPlan(string Content, byte[] ContentHash);

    public bool Close(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _budget.TryUnregister(sessionId);
    }

    public PlanSummaryResult GetSummary(string sessionId) =>
        GetSummary(GetRequiredSession(sessionId));

    public PlanSummaryResult GetSummary(PlanSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var analysis = GetAnalysis(session);
        return new PlanSummaryResult
        {
            SessionId = session.SessionId,
            Label = session.Label,
            Source = session.Source,
            TotalStatements = analysis.Summary.TotalStatements,
            TotalWarnings = analysis.Summary.TotalWarnings,
            CriticalWarnings = analysis.Summary.CriticalWarnings,
            InfoFindings = analysis.Summary.InfoFindings,
            SuppressedWarnings = analysis.Summary.SuppressedWarnings,
            MissingIndexes = analysis.Summary.MissingIndexes,
            HasActualStats = analysis.Summary.HasActualStats,
            MaxEstimatedCost = analysis.Summary.MaxEstimatedCost,
            WarningTypes = analysis.Summary.WarningTypes
        };
    }

    public MissingIndexesResult GetMissingIndexes(string sessionId) =>
        GetMissingIndexes(sessionId, CancellationToken.None);

    internal MissingIndexesResult GetMissingIndexes(
        string sessionId,
        CancellationToken cancellationToken) =>
        GetMissingIndexes(GetRequiredSession(sessionId), cancellationToken);

    public MissingIndexesResult GetMissingIndexes(PlanSession session) =>
        GetMissingIndexes(session, CancellationToken.None);

    internal MissingIndexesResult GetMissingIndexes(
        PlanSession session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var querySlot = AcquireQuerySlot(cancellationToken);
        var indexes = new List<MissingIndexItem>(DefaultMaxMissingIndexResults);
        var totalIndexCount = 0;
        var columnsTruncated = false;
        foreach (var statement in GetAnalysisCancellable(session, cancellationToken).Statements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var index in statement.MissingIndexes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalIndexCount++;
                if (indexes.Count >= DefaultMaxMissingIndexResults)
                    continue;
                var equalityColumns = BoundColumns(index.EqualityColumns);
                var inequalityColumns = BoundColumns(index.InequalityColumns);
                var includeColumns = BoundColumns(index.IncludeColumns);
                var itemColumnsTruncated =
                    equalityColumns.Truncated ||
                    inequalityColumns.Truncated ||
                    includeColumns.Truncated;
                columnsTruncated |= itemColumnsTruncated;
                indexes.Add(new MissingIndexItem
                {
                    Database = Truncate(index.Database, 512),
                    SchemaName = Truncate(index.SchemaName, 512),
                    Table = Truncate(index.BareTable, 512),
                    Impact = index.Impact,
                    EqualityColumns = equalityColumns.Values,
                    InequalityColumns = inequalityColumns.Values,
                    IncludeColumns = includeColumns.Values,
                    CreateStatement = Truncate(index.CreateStatement, DefaultMaxResponseTextLength),
                    ColumnsTruncated = itemColumnsTruncated
                });
            }
        }

        return new MissingIndexesResult
        {
            SessionId = session.SessionId,
            MissingIndexCount = totalIndexCount,
            ReturnedIndexCount = indexes.Count,
            Truncated = indexes.Count < totalIndexCount || columnsTruncated,
            Indexes = indexes
        };
    }

    public ExpensiveOperatorsResult GetExpensiveOperators(string sessionId, int top = 10) =>
        GetExpensiveOperators(sessionId, top, CancellationToken.None);

    internal ExpensiveOperatorsResult GetExpensiveOperators(
        string sessionId,
        int top,
        CancellationToken cancellationToken) =>
        GetExpensiveOperators(GetRequiredSession(sessionId), top, useBareObjectNames: false, cancellationToken);

    public ExpensiveOperatorsResult GetExpensiveOperators(
        PlanSession session,
        int top = 10,
        bool useBareObjectNames = false) =>
        GetExpensiveOperators(session, top, useBareObjectNames, CancellationToken.None);

    internal ExpensiveOperatorsResult GetExpensiveOperators(
        PlanSession session,
        int top,
        CancellationToken cancellationToken) =>
        GetExpensiveOperators(session, top, useBareObjectNames: false, cancellationToken);

    internal ExpensiveOperatorsResult GetExpensiveOperators(
        PlanSession session,
        int top,
        bool useBareObjectNames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (top is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(top), top, "Top must be between 1 and 100.");

        using var querySlot = AcquireQuerySlot(cancellationToken);
        var analysis = GetAnalysisCancellable(session, cancellationToken);
        var topByActual = new List<RankedOperator>(top);
        var topByCost = new List<RankedOperator>(top);
        var costUnknown = new List<RankedOperator>();
        var hasActuals = false;
        foreach (var statement in analysis.Statements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (statement.OperatorTree is null)
                continue;
            var statementText = Truncate(statement.StatementText, 100);
            VisitOperators(statement.OperatorTree, cancellationToken, node =>
            {
                // The statement at the top of the tree (node_id -1) is not an operator (#941).
                if (node.NodeId < 0)
                    return;
                var candidate = new RankedOperator(node, statementText);
                hasActuals |= node.ActualElapsedMs > 0;
                if (IsEligibleForOwnTimeRanking(node))
                    AddRanked(topByActual, candidate, top, rankByActuals: true);
                // A capped subtree cost is the statement cost, not the operator's, and its parent
                // subtracts it: neither has a cost to rank by. They are listed apart (#741).
                if (node.CostNotRankedReason is not null)
                    costUnknown.Add(candidate);
                else
                    AddRanked(topByCost, candidate, top, rankByActuals: false);
            });
        }

        var ranked = hasActuals ? topByActual : topByCost;
        return new ExpensiveOperatorsResult
        {
            SessionId = session.SessionId,
            RankedBy = hasActuals ? "own_time_ms" : "estimated_cost",
            Operators = ranked.Select(item => new ExpensiveOperatorItem
            {
                NodeId = item.Node.NodeId,
                PhysicalOp = item.Node.PhysicalOp,
                LogicalOp = item.Node.LogicalOp,
                CostPercent = item.Node.CostPercent,
                EstimatedCost = item.Node.EstimatedCost,
                EstimatedRows = item.Node.EstimatedRows,
                ExpectedRows = item.Node.ExpectedRows,
                ActualRows = item.Node.ActualRows,
                ActualExecutions = item.Node.ActualExecutions,
                ActualElapsedMs = item.Node.ActualElapsedMs,
                ActualCpuMs = item.Node.ActualCpuMs,
                OwnElapsedMs = item.Node.OwnElapsedMs,
                OwnCpuMs = item.Node.OwnCpuMs,
                LogicalReads = item.Node.ActualLogicalReads,
                PhysicalReads = item.Node.ActualPhysicalReads,
                ReadAheads = item.Node.ActualReadAheads,
                LobLogicalReads = item.Node.ActualLobLogicalReads,
                LobPhysicalReads = item.Node.ActualLobPhysicalReads,
                LobReadAheads = item.Node.ActualLobReadAheads,
                ObjectName = useBareObjectNames ? item.Node.BareObjectName : item.Node.ObjectName,
                Statement = item.Statement
            }).ToList(),
            NotRankedCostUnknown = hasActuals || costUnknown.Count == 0
                ? null
                : costUnknown.Select(item => new UnrankedOperatorItem
                {
                    NodeId = item.Node.NodeId,
                    PhysicalOp = item.Node.PhysicalOp,
                    LogicalOp = item.Node.LogicalOp,
                    ObjectName = useBareObjectNames ? item.Node.BareObjectName : item.Node.ObjectName,
                    Statement = item.Statement,
                    Reason = item.Node.CostNotRankedReason!
                }).ToList()
        };
    }

    /// <summary>The warning severities a severity filter accepts.</summary>
    public static readonly IReadOnlyList<string> SeverityValues = new[] { "Critical", "Warning", "Info" };

    /// <summary>True when <paramref name="severity"/> is one of <see cref="SeverityValues"/>, in any letter case.</summary>
    public static bool IsKnownSeverity(string? severity) =>
        severity is not null && SeverityValues.Contains(severity, StringComparer.OrdinalIgnoreCase);

    public PlanWarningsResult GetWarnings(string sessionId, string? severity = null) =>
        GetWarnings(sessionId, severity, CancellationToken.None);

    internal PlanWarningsResult GetWarnings(
        string sessionId,
        string? severity,
        CancellationToken cancellationToken) =>
        GetWarnings(GetRequiredSession(sessionId), severity, includeOperatorWarnings: true, validateSeverity: true, cancellationToken);

    public PlanWarningsResult GetWarnings(
        PlanSession session,
        string? severity = null,
        bool includeOperatorWarnings = true,
        bool validateSeverity = true) =>
        GetWarnings(session, severity, includeOperatorWarnings, validateSeverity, CancellationToken.None);

    internal PlanWarningsResult GetWarnings(
        PlanSession session,
        string? severity,
        CancellationToken cancellationToken) =>
        GetWarnings(session, severity, includeOperatorWarnings: true, validateSeverity: true, cancellationToken);

    internal PlanWarningsResult GetWarnings(
        PlanSession session,
        string? severity,
        bool includeOperatorWarnings,
        bool validateSeverity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (validateSeverity && severity is not null && !IsKnownSeverity(severity))
        {
            throw new ArgumentException("Severity must be Critical, Warning, or Info.", nameof(severity));
        }

        using var querySlot = AcquireQuerySlot(cancellationToken);
        var analysis = GetAnalysisCancellable(session, cancellationToken);
        var returnedWarnings = new List<PlanWarningItem>(DefaultMaxWarningResults);
        var totalWarningCount = 0;
        var totalInfoCount = 0;
        var totalSuppressedCount = 0;
        var returnedWarningCount = 0;
        var returnedInfoCount = 0;
        foreach (var statement in analysis.Statements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var statementText = Truncate(statement.StatementText, 200);
            foreach (var warning in statement.Warnings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddWarning(warning, statementText);
            }
            if (includeOperatorWarnings && statement.OperatorTree is not null)
            {
                VisitOperators(statement.OperatorTree, cancellationToken, node =>
                {
                    foreach (var warning in node.Warnings)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AddWarning(warning, statementText);
                    }
                });
            }
        }

        return new PlanWarningsResult
        {
            SessionId = session.SessionId,
            WarningCount = totalWarningCount,
            ReturnedWarningCount = returnedWarningCount,
            InfoCount = totalInfoCount,
            ReturnedInfoCount = returnedInfoCount,
            SuppressedCount = totalSuppressedCount,
            Truncated = returnedWarnings.Count < totalWarningCount + totalInfoCount + totalSuppressedCount,
            Warnings = returnedWarnings
        };

        void AddWarning(WarningResult warning, string statementText)
        {
            if (severity is not null &&
                !warning.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var returned = returnedWarnings.Count < DefaultMaxWarningResults;
            if (returned)
                returnedWarnings.Add(ToWarningItem(warning, statementText));

            // Counted as the summary counts them: a suppressed finding is listed, and is neither a warning nor info.
            if (warning.IsSuppressed)
            {
                totalSuppressedCount++;
            }
            else if (warning.Severity == "Info")
            {
                totalInfoCount++;
                if (returned) returnedInfoCount++;
            }
            else
            {
                totalWarningCount++;
                if (returned) returnedWarningCount++;
            }
        }
    }

    internal IDisposable AcquireQueryScope(CancellationToken cancellationToken) =>
        AcquireQuerySlot(cancellationToken);

    private IDisposable AcquireQuerySlot(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _enforceQueryAdmission
            ? _budget.AcquireQuerySlot(cancellationToken)
            : NoopDisposable.Instance;
    }

    internal AnalysisResult GetAnalysisForRequest(
        PlanSession session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        return GetAnalysisCancellable(session, cancellationToken);
    }

    public AnalysisResult GetAnalysis(string sessionId) =>
        GetAnalysis(GetRequiredSession(sessionId));

    public AnalysisResult GetAnalysis(PlanSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Analysis ?? ResultMapper.Map(
            session.Plan, session.Source, capturedQueryText: session.QueryText);
    }

    private sealed class NoopDisposable : IDisposable
    {
        internal static NoopDisposable Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    private static AnalysisResult GetAnalysisCancellable(
        PlanSession session,
        CancellationToken cancellationToken) =>
        session.Analysis ?? ResultMapper.MapCancellable(
            session.Plan, session.Source, metadata: null, session.QueryText, cancellationToken);

    private static void ValidateComplexity(ParsedPlan plan, CancellationToken cancellationToken)
    {
        var pendingStatements = new Stack<PlanStatement>(
            plan.Batches.SelectMany(batch => batch.Statements).Reverse());
        var pendingOperators = new Stack<PlanNode>();
        var statements = 0;
        while (pendingStatements.TryPop(out var statement))
        {
            cancellationToken.ThrowIfCancellationRequested();
            statements++;
            if (statements > DefaultMaxStatements)
            {
                throw new InvalidDataException(
                    $"Plan exceeds the {DefaultMaxStatements} statement complexity limit.");
            }

            if (statement.RootNode is not null)
                pendingOperators.Push(statement.RootNode);
            if (statement.StoredProcPlan is not null)
                PushStatements(statement.StoredProcPlan.Statements, pendingStatements);
            for (var index = statement.UdfPlans.Count - 1; index >= 0; index--)
                PushStatements(statement.UdfPlans[index].Statements, pendingStatements);
        }

        var operators = 0;
        while (pendingOperators.TryPop(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            operators++;
            if (operators > DefaultMaxOperators)
            {
                throw new InvalidDataException(
                    $"Plan exceeds the {DefaultMaxOperators} operator complexity limit.");
            }

            foreach (var child in node.Children)
                pendingOperators.Push(child);
        }
    }

    private static void PushStatements(
        IReadOnlyList<PlanStatement> statements,
        Stack<PlanStatement> pending)
    {
        for (var index = statements.Count - 1; index >= 0; index--)
            pending.Push(statements[index]);
    }

    private readonly record struct RankedOperator(OperatorResult Node, string Statement);

    private static void VisitOperators(
        OperatorResult node,
        CancellationToken cancellationToken,
        Action<OperatorResult> visit)
    {
        var pending = new Stack<OperatorResult>();
        pending.Push(node);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            visit(current);
            for (var index = current.Children.Count - 1; index >= 0; index--)
                pending.Push(current.Children[index]);
        }
    }

    // Same inclusion rule as the "Expensive operators" list in TextFormatter.CollectNodeTimings:
    // exchanges are skipped, and a node counts with own CPU or own elapsed (a wait uses no CPU).
    private static bool IsEligibleForOwnTimeRanking(OperatorResult node) =>
        node.PhysicalOp != "Parallelism" && OwnTimeScore(node) > 0;

    private static long OwnTimeScore(OperatorResult node) =>
        Math.Max(node.OwnCpuMs ?? 0, node.OwnElapsedMs ?? 0);

    private static void AddRanked(
        List<RankedOperator> ranked,
        RankedOperator candidate,
        int maximum,
        bool rankByActuals)
    {
        // Estimated plans rank by the operator's own cost, which compares across statements.
        // CostPercent is a share of its own statement and does not.
        var candidateScore = rankByActuals
            ? OwnTimeScore(candidate.Node)
            : candidate.Node.EstimatedCost;
        var insertAt = 0;
        while (insertAt < ranked.Count)
        {
            var item = ranked[insertAt];
            var score = rankByActuals ? OwnTimeScore(item.Node) : item.Node.EstimatedCost;
            // An own cost is a subtraction, so two equal ones can differ by rounding noise. Equal
            // costs keep the order they came in, the earlier statement first.
            if (candidateScore > score &&
                (rankByActuals || !OperatorCostNote.CostsMatch(candidateScore, score)))
            {
                break;
            }
            insertAt++;
        }
        if (insertAt >= maximum)
            return;
        ranked.Insert(insertAt, candidate);
        if (ranked.Count > maximum)
            ranked.RemoveAt(maximum);
    }

    private static PlanWarningItem ToWarningItem(WarningResult warning, string statement) => new()
    {
        Severity = Truncate(warning.Severity, 32),
        Type = Truncate(warning.Type, 256),
        Message = Truncate(warning.Message, DefaultMaxResponseTextLength),
        NodeId = warning.NodeId,
        Operator = warning.Operator is null ? null : Truncate(warning.Operator, 512),
        Statement = statement,
        Rule = warning.Rule,
        IsSuppressed = warning.IsSuppressed,
        SuppressionReason = warning.SuppressionReason is null
            ? null
            : Truncate(warning.SuppressionReason, DefaultMaxResponseTextLength)
    };

    private static BoundedColumnList BoundColumns(IEnumerable<string> columns)
    {
        var values = new List<string>(64);
        var truncated = false;
        foreach (var column in columns)
        {
            if (values.Count == 64)
            {
                truncated = true;
                break;
            }
            if (column.Length > 512)
                truncated = true;
            values.Add(Truncate(column, 512));
        }
        return new BoundedColumnList(values, truncated);
    }

    private readonly record struct BoundedColumnList(
        IReadOnlyList<string> Values,
        bool Truncated);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "... (truncated)";

    private PlanSession GetRequiredSession(string sessionId) =>
        _catalog.GetSession(sessionId)
        ?? throw new KeyNotFoundException($"Plan session {sessionId} was not found.");

    private static string CreateBaseSessionId(string label)
    {
        var baseId = Regex.Replace(label.Trim(), "[^A-Za-z0-9._-]+", "-").Trim('-');
        if (baseId.Length == 0)
            return "plan";
        if (baseId.Length > 48)
            baseId = baseId[..48].TrimEnd('.', '_', '-');
        if (baseId.Length == 0)
            return "plan";
        return baseId.Equals("open", StringComparison.OrdinalIgnoreCase) ||
               baseId.Equals("list", StringComparison.OrdinalIgnoreCase)
            ? $"plan-{baseId}"
            : baseId;
    }

    private static PlanSessionSummary ToSummary(PlanSession session) => new()
    {
        SessionId = session.SessionId,
        Label = session.Label,
        Source = session.Source,
        Server = session.ConnectionInfo,
        Database = session.ListedDatabase,
        StatementCount = session.StatementCount,
        WarningCount = session.WarningCount,
        CriticalWarningCount = session.CriticalWarningCount,
        MissingIndexCount = session.MissingIndexCount,
        HasActualStats = session.HasActualStats
    };
}
