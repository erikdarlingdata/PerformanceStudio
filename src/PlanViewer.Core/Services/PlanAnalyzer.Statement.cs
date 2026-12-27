using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class PlanAnalyzer
{
    private static void AnalyzeStatement(
        PlanStatement stmt, AnalyzerConfig cfg, bool suggestionsNameDatabase, ServerMetadata? serverMetadata = null)
    {
        Rule03_SerialPlan(stmt, cfg, serverMetadata);
        Rule09_MemoryGrant(stmt, cfg, serverMetadata);
        Rule18_CompileMemoryExceeded(stmt, cfg, serverMetadata);
        Rule19_HighCompileCpu(stmt, cfg, serverMetadata);
        Rule04Stmt_UdfExecution(stmt, cfg, serverMetadata);
        Rule20_LocalVariablesNoRecompile(stmt, cfg, serverMetadata);
        Rule27_OptimizeForUnknown(stmt, cfg, serverMetadata);
        Rule36_DynamicCursor(stmt, cfg, serverMetadata);
        Rule37_CursorWithoutLocal(stmt, cfg, serverMetadata);
        Rule38_StandardEditionDop(stmt, cfg, serverMetadata);
        Rule30_MissingIndexQuality(stmt, cfg, suggestionsNameDatabase);
        Rule22Stmt_TableVariable(stmt, cfg, serverMetadata);
        Rule39_TruncatedStatementText(stmt, cfg, serverMetadata);
    }

    /// <summary>
    /// Rule 39: the plan's copy of the query text hit SQL Server's showplan cap (#502).
    ///
    /// <para>Worth saying out loud rather than leaving the user to work it out. Everything
    /// downstream of the plan reads this text — the advice on this screen, Copy Query Text, Open in
    /// Query Editor — so all of them show a query that stops mid-statement, and re-running or
    /// formatting that text fails with a syntax error that points nowhere near the real cause. The
    /// full query is not in the plan at all; only the session that ran it still has it.</para>
    /// </summary>
    private static void Rule39_TruncatedStatementText(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        if (cfg.IsRuleDisabled(39) || !stmt.IsTextTruncated)
            return;

        /* The wording describes the plan's own record, nothing more: whether a given surface shows
           the shortened copy depends on whether the session still holds the original query, which
           this rule cannot see. Where the full text was recovered (#502), ResultMapper swaps this
           message for one that says so. */
        stmt.PlanWarnings.Add(new PlanWarning
        {
            RuleNumber = 39,
            WarningType = "Truncated Query Text",
            Message =
                "SQL Server truncated this query's text at 4,000 characters when it wrote the plan, "
                + "so the plan's copy of the query stops early and is not valid T-SQL on its own. "
                + "Anything built from the plan alone shows the shortened version, and re-running or "
                + "formatting that text fails with a syntax error that points nowhere near the real "
                + "cause. Go back to the original query text to re-run or format it.",
            Severity = PlanWarningSeverity.Info
        });
    }

    private static void Rule03_SerialPlan(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 3: Serial plan with reason
        // Skip: cost < 1 (CTFP is an integer so cost < 1 can never go parallel),
        // TRIVIAL optimization (can't go parallel anyway),
        // and 0ms actual elapsed time (not worth flagging).
        if (!cfg.IsRuleDisabled(3) && !string.IsNullOrEmpty(stmt.NonParallelPlanReason)
            && stmt.StatementSubTreeCost >= 1.0
            && stmt.StatementOptmLevel != "TRIVIAL"
            && !(stmt.QueryTimeStats != null && stmt.QueryTimeStats.ElapsedTimeMs == 0))
        {
            var reason = stmt.NonParallelPlanReason switch
            {
                // User/config forced serial
                "MaxDOPSetToOne" => "MAXDOP is set to 1",
                "QueryHintNoParallelSet" => "OPTION (MAXDOP 1) hint forces serial execution",
                "ParallelismDisabledByTraceFlag" => "Parallelism disabled by trace flag",

                // Passive — optimizer chose serial, nothing wrong
                "EstimatedDOPIsOne" => "Estimated DOP is 1 (the plan's estimated cost was below the cost threshold for parallelism)",

                // Edition/environment limitations
                "NoParallelPlansInDesktopOrExpressEdition" => "Express/Desktop edition does not support parallelism",
                "NoParallelCreateIndexInNonEnterpriseEdition" => "Parallel index creation requires Enterprise edition",
                "NoParallelPlansDuringUpgrade" => "Parallel plans disabled during upgrade",
                "NoParallelForPDWCompilation" => "Parallel plans not supported for PDW compilation",
                "NoParallelForCloudDBReplication" => "Parallel plans not supported during cloud DB replication",

                // Query constructs that block parallelism (actionable)
                "CouldNotGenerateValidParallelPlan" => "Optimizer could not generate a valid parallel plan. Common causes: scalar UDFs, inserts into table variables, certain system functions, or OPTION (MAXDOP 1) hints",
                "TSQLUserDefinedFunctionsNotParallelizable" => "T-SQL scalar UDF prevents parallelism. Rewrite as an inline table-valued function, or on SQL Server 2019+ check if the UDF is eligible for automatic inlining",
                "CLRUserDefinedFunctionRequiresDataAccess" => "CLR UDF with data access prevents parallelism",
                "NonParallelizableIntrinsicFunction" => "Non-parallelizable intrinsic function in the query",
                "TableVariableTransactionsDoNotSupportParallelNestedTransaction" => "Table variable transaction prevents parallelism. Consider using a #temp table instead",
                "UpdatingWritebackVariable" => "Updating a writeback variable prevents parallelism",
                "DMLQueryReturnsOutputToClient" => "DML with OUTPUT clause returning results to client prevents parallelism",
                "MixedSerialAndParallelOnlineIndexBuildNotSupported" => "Mixed serial/parallel online index build not supported",
                "NoRangesResumableCreate" => "Resumable index create cannot use parallelism for this operation",

                // Cursor limitations
                "NoParallelCursorFetchByBookmark" => "Cursor fetch by bookmark cannot use parallelism",
                "NoParallelDynamicCursor" => "Dynamic cursors cannot use parallelism",
                "NoParallelFastForwardCursor" => "Fast-forward cursors cannot use parallelism",

                // Memory-optimized / natively compiled
                "NoParallelForMemoryOptimizedTables" => "Memory-optimized tables do not support parallel plans",
                "NoParallelForDmlOnMemoryOptimizedTable" => "DML on memory-optimized tables cannot use parallelism",
                "NoParallelForNativelyCompiledModule" => "Natively compiled modules do not support parallelism",

                // Remote queries
                "NoParallelWithRemoteQuery" => "Remote queries cannot use parallelism",
                "NoRemoteParallelismForMatrix" => "Remote parallelism not available for this query shape",

                _ => stmt.NonParallelPlanReason
            };

            // Actionable: user forced serial, or something in the query blocks parallelism
            // that could potentially be rewritten. Info: passive (cost too low) or
            // environmental (edition, upgrade, cursor type, memory-optimized).
            var isActionable = stmt.NonParallelPlanReason is
                "MaxDOPSetToOne" or "QueryHintNoParallelSet" or "ParallelismDisabledByTraceFlag"
                or "CouldNotGenerateValidParallelPlan"
                or "TSQLUserDefinedFunctionsNotParallelizable"
                or "CLRUserDefinedFunctionRequiresDataAccess"
                or "NonParallelizableIntrinsicFunction"
                or "TableVariableTransactionsDoNotSupportParallelNestedTransaction"
                or "UpdatingWritebackVariable"
                or "DMLQueryReturnsOutputToClient"
                or "NoParallelCursorFetchByBookmark"
                or "NoParallelDynamicCursor"
                or "NoParallelFastForwardCursor"
                or "NoParallelWithRemoteQuery"
                or "NoRemoteParallelismForMatrix";

            // MaxDOPSetToOne needs special handling: check whether the user explicitly
            // set MAXDOP 1 in the query text, or if it's a server/db/RG setting.
            // SQL Server truncates StatementText at ~4,000 characters in plan XML.
            if (stmt.NonParallelPlanReason == "MaxDOPSetToOne")
            {
                var text = MaskCommentsAndLiterals(stmt.StatementText); // #579
                var hasMaxdop1InText = Regex.IsMatch(text, @"MAXDOP\s+1\b", RegexOptions.IgnoreCase);
                var isTruncated = stmt.IsTextTruncated;

                if (hasMaxdop1InText)
                {
                    // User explicitly set MAXDOP 1 in the query — warn
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 3,
                        WarningType = "Serial Plan",
                        Message = "Query running serially: MAXDOP is set to 1 using a query hint.",
                        Severity = PlanWarningSeverity.Warning
                    });
                }
                else if (isTruncated)
                {
                    // Query text was truncated — can't tell if MAXDOP 1 is in the query
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 3,
                        WarningType = "Serial Plan",
                        Message = $"Query running serially: {reason}. MAXDOP 1 may be set at the server, database, resource governor, or query level (query text was truncated).",
                        Severity = PlanWarningSeverity.Info
                    });
                }
                // else: not truncated, no MAXDOP 1 in text — server/db/RG setting, suppress entirely
            }
            else
            {
                stmt.PlanWarnings.Add(new PlanWarning
                {
                    RuleNumber = 3,
                    WarningType = "Serial Plan",
                    Message = $"Query running serially: {reason}.",
                    Severity = isActionable ? PlanWarningSeverity.Warning : PlanWarningSeverity.Info
                });
            }
        }

    }

    private static void Rule09_MemoryGrant(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 9: Memory grant issues (statement-level)
        if (!cfg.IsRuleDisabled(9) && stmt.MemoryGrant != null)
        {
            var grant = stmt.MemoryGrant;

            // Excessive grant — granted far more than actually used. A grant that used nothing is the
            // worst case, so MaxUsedMemory="0" counts, but only when the plan reported it: a plan with
            // no MaxUsedMemory attribute (estimated, or no runtime grant info) says nothing about use.
            if (grant.GrantedMemoryKB >= 1048576 && grant.HasMaxUsedMemory)
            {
                var usedNothing = grant.MaxUsedMemoryKB <= 0;
                var wasteRatio = usedNothing ? 0 : (double)grant.GrantedMemoryKB / grant.MaxUsedMemoryKB;
                if (usedNothing || wasteRatio >= 10)
                {
                    var grantMB = grant.GrantedMemoryKB / 1024.0;
                    var message = usedNothing
                        ? string.Create(CultureInfo.InvariantCulture, $"Granted {grantMB:N0} MB but the query used none of it. The unused memory is reserved and unavailable to other queries.")
                        : string.Create(CultureInfo.InvariantCulture, $"Granted {grantMB:N0} MB but only used {grant.MaxUsedMemoryKB / 1024.0:N0} MB ({wasteRatio:F0}x overestimate). The unused memory is reserved and unavailable to other queries.");

                    // Note adaptive joins that chose Nested Loops at runtime — the grant
                    // was sized for a hash join that never happened.
                    if (stmt.RootNode != null && HasAdaptiveJoinChoseNestedLoop(stmt.RootNode))
                        message += " An adaptive join in this plan executed as a Nested Loop at runtime: the memory grant was sized for the hash join alternative that wasn't used.";

                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 9,
                        WarningType = "Excessive Memory Grant",
                        Message = message,
                        Severity = PlanWarningSeverity.Warning
                    });
                }
            }

            // Grant wait — query had to wait for memory
            if (grant.GrantWaitTimeMs > 0)
            {
                stmt.PlanWarnings.Add(new PlanWarning
                {
                    RuleNumber = 9,
                    WarningType = "Memory Grant Wait",
                    Message = string.Create(CultureInfo.InvariantCulture, $"Query waited {grant.GrantWaitTimeMs:N0}ms for a memory grant before it could start running. Other queries were using all available workspace memory."),
                    Severity = grant.GrantWaitTimeMs >= 5000 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
                });
            }

            // Large memory grant with top consumers
            if (grant.GrantedMemoryKB >= 1048576 && stmt.RootNode != null)
            {
                var consumers = new List<string>();
                FindMemoryConsumers(stmt.RootNode, consumers);

                var grantMB = grant.GrantedMemoryKB / 1024.0;
                var guidance = "";
                if (consumers.Count > 0)
                {
                    // Show only the top 3 consumers — listing 20+ is noise
                    var shown = consumers.Take(3);
                    var remaining = consumers.Count - 3;
                    guidance = $" Largest consumers: {string.Join(", ", shown)}";
                    if (remaining > 0)
                        guidance += $", and {remaining} more";
                    guidance += ".";
                }

                stmt.PlanWarnings.Add(new PlanWarning
                {
                    RuleNumber = 9,
                    WarningType = "Large Memory Grant",
                    Message = string.Create(CultureInfo.InvariantCulture, $"Query granted {grantMB:F0} MB of memory.{guidance}"),
                    Severity = grantMB >= 4096 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
                });
            }
        }

    }

    private static void Rule18_CompileMemoryExceeded(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 18: Compile memory exceeded (early abort)
        if (!cfg.IsRuleDisabled(18) && stmt.StatementOptmEarlyAbortReason == "MemoryLimitExceeded")
        {
            stmt.PlanWarnings.Add(new PlanWarning
            {
                RuleNumber = 18,
                WarningType = "Compile Memory Exceeded",
                Message = "Optimization was aborted early because the compile memory limit was exceeded. The plan is likely suboptimal. Simplify the query by breaking it into smaller steps using #temp tables.",
                Severity = PlanWarningSeverity.Critical
            });
        }

    }

    private static void Rule19_HighCompileCpu(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 19: High compile CPU
        if (!cfg.IsRuleDisabled(19) && stmt.CompileCPUMs >= 1000)
        {
            /* RetrievedFromCache is true for every plan SQL Server put in the cache, the first run's
               included, so an actual plan with it does not say whether this run compiled. Nor does one
               without the attribute. Only a run that compiled gets a figure, from the elapsed time. */
            var cpu = string.Create(CultureInfo.InvariantCulture, $"{stmt.CompileCPUMs:N0}ms of CPU");
            var finding = stmt.QueryTimeStats == null
                ? $"Query took {cpu} just to compile a plan (before any data was read)."
                : stmt.RetrievedFromCache switch
                {
                    true => $"This plan took {cpu} just to compile. It is in the plan cache, so this run may have reused it without paying for that.",
                    false => string.Create(CultureInfo.InvariantCulture, $"Query took {stmt.CompileTimeMs:N0}ms and {cpu} just to compile a plan (before any data was read)."),
                    null => $"This plan took {cpu} just to compile. It does not say whether this run compiled it.",
                };
            stmt.PlanWarnings.Add(new PlanWarning
            {
                RuleNumber = 19,
                WarningType = "High Compile CPU",
                Message = finding + " Simplify the query by breaking it into smaller steps using #temp tables.",
                Severity = stmt.CompileCPUMs >= 5000 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
            });
        }

    }

    private static void Rule04Stmt_UdfExecution(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 4 (statement-level): UDF execution timing from QueryTimeStats
        // Some plans report UDF timing only at the statement level, not per-node.
        if (!cfg.IsRuleDisabled(4) && (stmt.QueryUdfCpuTimeMs > 0 || stmt.QueryUdfElapsedTimeMs > 0))
        {
            stmt.PlanWarnings.Add(new PlanWarning
            {
                RuleNumber = 4,
                WarningType = "UDF Execution",
                Message = string.Create(CultureInfo.InvariantCulture, $"Scalar UDF cost in this statement: {stmt.QueryUdfElapsedTimeMs:N0}ms elapsed, {stmt.QueryUdfCpuTimeMs:N0}ms CPU. Scalar UDFs run once per row and prevent parallelism. Options: rewrite as an inline table-valued function, assign the result to a variable if only one row is needed, dump results to a #temp table and apply the UDF to the final result set, or on SQL Server 2019+ check if the UDF is eligible for automatic scalar UDF inlining."),
                Severity = stmt.QueryUdfElapsedTimeMs >= 1000 ? PlanWarningSeverity.Critical : PlanWarningSeverity.Warning
            });
        }

    }

    private static void Rule20_LocalVariablesNoRecompile(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 20: Local variables without RECOMPILE
        // A name with no CompiledValue is a local variable, or a parameter compiled with sniffing
        // off. The optimizer uses density-based ("unknown") estimates for both.
        // Skip statements with cost < 1 (can't go parallel, estimate quality rarely matters).
        // OPTIMIZE FOR UNKNOWN also leaves a parameter without a compiled value, and rule 27
        // reports the hint, so rule 20 leaves those statements to it. OPTIMIZE FOR (@p UNKNOWN)
        // does the same for the variables it names (#811).
        if (!cfg.IsRuleDisabled(20) && stmt.Parameters.Count > 0 && stmt.StatementSubTreeCost >= 1.0
            && WithQueryStoreHint(stmt, stmt.StatementText) is var hints
            && !HasStatementWideOptimizeForUnknown(hints))
        {
            var hinted = ParameterSubstitution.OptimizeForUnknownNames(hints);
            var unsnifffedParams = stmt.Parameters
                .Where(p => string.IsNullOrEmpty(p.CompiledValue) && !hinted.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (unsnifffedParams.Count > 0)
            {
                if (!HasRecompile(hints))
                    ReportUnsniffed(stmt, unsnifffedParams);
            }
        }

        // Rule 21 (CTE referenced multiple times) removed per Joe's #215 feedback:
        // for actual plans, SQL Server runtime stats show exactly where time was
        // spent, so a statement-text-pattern warning about CTE reuse is guessing.

    }

    /// <summary>
    /// Rule 20's findings. The parameter list holds local variables and parameters alike, so a name is
    /// called a local variable only where the plan shows that it is one.
    /// </summary>
    private static void ReportUnsniffed(PlanStatement stmt, List<PlanParameter> unsniffed)
    {
        var kindOf = VariableKinds(stmt);
        var byKind = unsniffed.ToLookup(p => kindOf(p.Name), p => p.Name);

        if (byKind.Contains(VariableKind.LocalVariable))
        {
            // A statement of a module, or one that can be: the sentence for it is true in a batch too.
            var permanentFix = stmt.ParentObjectId == 0 && ParameterSubstitution.FindModuleHeader(stmt.StatementText) == null
                ? "For a permanent fix, use dynamic SQL or a stored procedure to pass the values as parameters instead of local variables."
                : "For a permanent fix, pass the values as parameters to dynamic SQL with sp_executesql, or to a separate stored procedure that runs this statement.";
            stmt.PlanWarnings.Add(new PlanWarning
            {
                RuleNumber = 20,
                WarningType = "Local Variables",
                Message = $"Local variables detected: {string.Join(", ", byKind[VariableKind.LocalVariable])}. SQL Server cannot sniff local variable values at compile time, so it uses average density estimates instead of your actual values. Test with OPTION (RECOMPILE) to see if the plan improves. {permanentFix}",
                Severity = PlanWarningSeverity.Warning
            });
        }

        AddUnsniffed(VariableKind.Parameter);
        AddUnsniffed(VariableKind.NotKnown);

        void AddUnsniffed(VariableKind kind)
        {
            if (!byKind.Contains(kind))
                return;

            var names = string.Join(", ", byKind[kind]);
            var sniffingOff = ParameterSniffingTurnedOffBy(stmt);
            var whereToLook = string.IsNullOrEmpty(stmt.PlanGuideName)
                ? "check the PARAMETER_SNIFFING setting of the database."
                : $"check the hints of the plan guide {stmt.PlanGuideName} and the PARAMETER_SNIFFING setting of the database.";
            var message = (kind, sniffingOff) switch
            {
                (VariableKind.Parameter, not null) =>
                    $"Parameters compiled without their values: {names}. {sniffingOff} turns parameter sniffing off, so the estimates come from average density. Test without it: the optimizer can then use the parameter values.",
                (VariableKind.Parameter, null) =>
                    $"Parameters compiled without their values: {names}. The estimates come from average density. The plan does not show why. To find what keeps the optimizer from using the values, {whereToLook}",
                (_, not null) =>
                    $"Compiled without their values: {names}. {sniffingOff} turns parameter sniffing off, so the estimates come from average density. Test without it: the optimizer can then use the value of a parameter. The plan does not show whether one of these is a local variable, which is never sniffed. For a local variable, test with OPTION (RECOMPILE).",
                _ =>
                    $"Compiled without their values: {names}. The estimates come from average density. The plan does not show whether these are local variables, which are never sniffed, or parameters. Test with OPTION (RECOMPILE) to see if the plan improves. For parameters, {whereToLook}",
            };
            stmt.PlanWarnings.Add(new PlanWarning
            {
                RuleNumber = 20,
                WarningType = "Unsniffed Parameters",
                Message = message,
                Severity = PlanWarningSeverity.Warning
            });
        }
    }

    /// <summary>What a plan shows a name of a statement to be.</summary>
    internal enum VariableKind { NotKnown, LocalVariable, Parameter }

    /// <summary>
    /// What each name that a statement uses with no compiled value is. Rule 20 and the plan viewer's
    /// Parameters card both ask here.
    /// </summary>
    internal static Func<string, VariableKind> VariableKinds(PlanStatement stmt)
    {
        // Simple and forced parameterization leave a statement that uses a variable alone.
        if (stmt.HasServerMadeParameters)
            return _ => VariableKind.Parameter;

        /* A compiled value shows that sniffing was on, unless OPTIMIZE FOR gave it. A plan guide can add
           that hint, and the plan does not hold the guide's text. Text that was cut can have lost it. */
        var sniffingWasOn = stmt.Parameters.Any(p => !string.IsNullOrEmpty(p.CompiledValue))
            && string.IsNullOrEmpty(stmt.PlanGuideName)
            && !stmt.IsTextTruncated
            && !HintTexts(stmt).Any(t => Regex.IsMatch(MaskCommentsAndLiterals(t), @"OPTIMIZE\s+FOR", RegexOptions.IgnoreCase));

        // A module's header, or the list in front of a cached sp_executesql statement, names the parameters.
        var text = stmt.StatementText;
        List<string>? declared = null;
        var isCut = false;
        if (ParameterSubstitution.DeclarationListEnd(text) is var listEnd && listEnd != 0)
        {
            isCut = listEnd < 0;
            declared = ParameterSubstitution.FindVariableNames(isCut ? text : text[..listEnd]).ToList();
        }
        else if (ParameterSubstitution.FindModuleHeader(text) is { } header)
        {
            isCut = header.End < 0;
            declared = header.Names;
        }

        // A batch that is not a module and was not parameterized has no parameters.
        var isPlainBatch = declared == null && stmt.ParentObjectId == 0 && stmt.StatementParameterizationType == 0;
        var others = sniffingWasOn || isPlainBatch || (declared != null && !isCut)
            ? VariableKind.LocalVariable
            : VariableKind.NotKnown;

        return name => declared?.Contains(name, StringComparer.OrdinalIgnoreCase) == true ? VariableKind.Parameter : others;
    }

    /// <summary>The texts that can hold a statement's hints: its own and the one Query Store adds.</summary>
    private static IEnumerable<string> HintTexts(PlanStatement stmt) =>
        new[] { stmt.StatementText, stmt.QueryStoreStatementHintText }.Where(t => !string.IsNullOrEmpty(t)).Select(t => t!);

    /// <summary>
    /// <paramref name="text"/> with the statement's Query Store hint, for a reader of hints. The hint goes in
    /// front: a text that was cut can end inside a literal or a comment.
    /// </summary>
    internal static string WithQueryStoreHint(PlanStatement stmt, string text) =>
        string.IsNullOrEmpty(stmt.QueryStoreStatementHintText) ? text : $"{stmt.QueryStoreStatementHintText}\n{text}";

    /// <summary>Whether the text's code (#579) says RECOMPILE.</summary>
    internal static bool HasRecompile(string text) =>
        MaskCommentsAndLiterals(text).Contains("RECOMPILE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What the plan shows to have turned parameter sniffing off for the statement, as the subject of a
    /// sentence, or null. The PARAMETER_SNIFFING database option leaves no mark in a plan.
    /// </summary>
    internal static string? ParameterSniffingTurnedOffBy(PlanStatement stmt)
    {
        foreach (var text in HintTexts(stmt))
        {
            // The mask blanks literals and keeps every position, so the hint names are read from the text.
            var code = MaskCommentsAndLiterals(text);
            foreach (Match hint in Regex.Matches(code, @"USE\s+HINT\s*\(([^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking))
            {
                var names = hint.Groups[1];
                if (text.AsSpan(names.Index, names.Length).Contains("'DISABLE_PARAMETER_SNIFFING'", StringComparison.OrdinalIgnoreCase))
                    return "The DISABLE_PARAMETER_SNIFFING hint";
            }

            if (Regex.IsMatch(code, @"QUERYTRACEON\s+4136\b", RegexOptions.IgnoreCase))
                return "Trace flag 4136";
        }

        return stmt.TraceFlags.Any(f => f.Value == 4136 && f.IsCompileTime) ? "Trace flag 4136" : null;
    }

    /// <summary>
    /// Rule 27's test: the OPTIMIZE FOR UNKNOWN hint in the statement's code or its Query Store hint, for every variable or
    /// for one named in a list, as in OPTIMIZE FOR (@p UNKNOWN) (#811).
    /// </summary>
    private static bool HasOptimizeForUnknown(PlanStatement stmt) =>
        WithQueryStoreHint(stmt, stmt.StatementText) is var hints
        && (HasStatementWideOptimizeForUnknown(hints) || ParameterSubstitution.OptimizeForUnknownNames(hints).Count > 0);

    /* The masked text (#579) keeps the phrase inside a comment or a string literal from counting. */
    internal static bool HasStatementWideOptimizeForUnknown(string? text) =>
        !string.IsNullOrEmpty(text) &&
        Regex.IsMatch(MaskCommentsAndLiterals(text), @"OPTIMIZE\s+FOR\s+UNKNOWN", RegexOptions.IgnoreCase);

    /// <summary>Whether an OPTIMIZE FOR hint in the statement's text gives a variable UNKNOWN: every one, or
    /// those its list names.</summary>
    internal static Func<string, bool> GivenUnknownByHint(string? text)
    {
        if (HasStatementWideOptimizeForUnknown(text))
            return _ => true;

        var names = ParameterSubstitution.OptimizeForUnknownNames(text);
        return name => names.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static void Rule27_OptimizeForUnknown(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 27: OPTIMIZE FOR UNKNOWN in statement text
        if (!cfg.IsRuleDisabled(27) && HasOptimizeForUnknown(stmt))
        {
            stmt.PlanWarnings.Add(new PlanWarning
            {
                RuleNumber = 27,
                WarningType = "Optimize For Unknown",
                Message = "OPTIMIZE FOR UNKNOWN uses average density estimates instead of sniffed parameter values. This can help when parameter sniffing causes plan instability, but may produce suboptimal plans for skewed data distributions.",
                Severity = PlanWarningSeverity.Warning
            });
        }

    }

    private static void Rule36_DynamicCursor(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 36: Dynamic cursor (#215 E1). Dynamic cursors can prevent index usage
        // because they must tolerate underlying data changes between fetches, forcing
        // scans and extra work per fetch. Switching to FAST_FORWARD, STATIC, or KEYSET
        // often delivers a dramatic improvement.
        if (!cfg.IsRuleDisabled(36)
            && string.Equals(stmt.CursorActualType, "Dynamic", StringComparison.OrdinalIgnoreCase))
        {
            var cursorLabel = string.IsNullOrEmpty(stmt.CursorName) ? "Cursor" : $"Cursor \"{stmt.CursorName}\"";
            stmt.PlanWarnings.Add(new PlanWarning
            {
                RuleNumber = 36,
                WarningType = "Dynamic Cursor",
                Message = $"{cursorLabel} is a dynamic cursor. Dynamic cursors tolerate underlying data changes between fetches, which prevents many index uses and forces extra work per fetch. If you don't need that semantic, switching to FAST_FORWARD (or STATIC / KEYSET, depending on requirements) typically gives a large performance improvement.",
                Severity = PlanWarningSeverity.Warning
            });
        }

    }

    private static void Rule37_CursorWithoutLocal(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 37: CURSOR declaration without LOCAL (#215 E3). Default cursor scope
        // is GLOBAL in SQL Server, which puts cursors in a shared namespace and can
        // bloat the plan cache (Erik's writeup:
        // https://erikdarling.com/cursor-declarations-that-use-openjson-can-bloat-your-plan-cache/).
        if (!cfg.IsRuleDisabled(37) && !string.IsNullOrEmpty(stmt.StatementText))
        {
            // DECLARE <name> [INSENSITIVE|SCROLL] CURSOR [qualifier(s)] FOR ...
            // In the T-SQL extended syntax, LOCAL/GLOBAL appear AFTER the CURSOR
            // keyword (only INSENSITIVE/SCROLL are legal before it), so the LOCAL
            // qualifier must be looked for between CURSOR and the FOR that introduces
            // the SELECT. Capturing tokens *before* CURSOR never sees LOCAL and would
            // fire on every cursor, including ones already declared LOCAL.
            // NonBacktracking: with no FOR after them, a long run of DECLARE ... CURSOR took time
            // in proportion to the square of the statement's length (see PlanAnalyzer.cs).
            var cursorDeclMatch = Regex.Match(
                MaskCommentsAndLiterals(stmt.StatementText), // #579
                @"\bDECLARE\s+\w+\s+(?:INSENSITIVE\s+|SCROLL\s+)*CURSOR\b(.*?)\bFOR\b",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);
            if (cursorDeclMatch.Success)
            {
                var qualifiers = cursorDeclMatch.Groups[1].Value;
                if (!Regex.IsMatch(qualifiers, @"\bLOCAL\b", RegexOptions.IgnoreCase))
                {
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 37,
                        WarningType = "Cursor Missing LOCAL",
                        Message = "CURSOR declaration is missing the LOCAL keyword. Default cursor scope is GLOBAL, which puts the cursor in a shared namespace and can bloat the plan cache (see https://erikdarling.com/cursor-declarations-that-use-openjson-can-bloat-your-plan-cache/). Adding LOCAL is cheap and usually right.",
                        Severity = PlanWarningSeverity.Warning
                    });
                }
            }
        }

    }

    private static void Rule38_StandardEditionDop(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 38: Standard Edition DOP 2 limitation with batch mode
        // SQL Server Standard Edition limits DOP to 2 when batch mode operators are present.
        if (!cfg.IsRuleDisabled(38) && stmt.DegreeOfParallelism == 2 && stmt.RootNode != null
            && HasBatchModeNode(stmt.RootNode))
        {
            // Suppress when the user explicitly set MAXDOP 2 as a query hint — the DOP
            // cap is intentional, not the Standard Edition batch-mode limitation.
            var hasMaxdop2Hint = !string.IsNullOrEmpty(stmt.StatementText)
                && Regex.IsMatch(MaskCommentsAndLiterals(stmt.StatementText), @"MAXDOP\s+2\b", RegexOptions.IgnoreCase); // #579

            if (!hasMaxdop2Hint)
            {
                var editionKnown = !string.IsNullOrEmpty(serverMetadata?.Edition);
                var isStandard = editionKnown
                    && serverMetadata!.Edition!.Contains("Standard", StringComparison.OrdinalIgnoreCase);
                /* A MAXDOP of 0 leaves only the CPU count to say whether the cap bites, and so does a
                   MAXDOP that was not read. With 1 or 2 CPUs it cannot bite, whatever the MAXDOP. */
                var cannotTell = isStandard
                    && (serverMetadata!.SettingsUnavailable
                        ? serverMetadata.CpuCount is <= 0 or > 2
                        : serverMetadata.MaxDop == 0 && serverMetadata.CpuCount <= 0);

                if (isStandard && !serverMetadata!.SettingsUnavailable && !cannotTell)
                {
                    // Server context confirms Standard Edition — check MAXDOP. A MAXDOP of 0 means no
                    // limit, so it caps parallelism at the CPU count: the limitation bites when there
                    // are more than 2 CPUs.
                    var maxDopIsUnlimited = serverMetadata!.MaxDop == 0;
                    var effectiveMaxDop = maxDopIsUnlimited ? serverMetadata.CpuCount : serverMetadata.MaxDop;
                    if (effectiveMaxDop > 2)
                    {
                        var maxDopText = maxDopIsUnlimited
                            ? string.Create(CultureInfo.InvariantCulture, $"MAXDOP is 0 (no limit) on this server with {serverMetadata.CpuCount} CPUs")
                            : string.Create(CultureInfo.InvariantCulture, $"MAXDOP is set to {serverMetadata.MaxDop}");
                        stmt.PlanWarnings.Add(new PlanWarning
                        {
                            RuleNumber = 38,
                            WarningType = "Standard Edition DOP Limitation",
                            Message = $"DOP is limited to 2 because SQL Server Standard Edition caps parallelism at 2 when batch mode operators are present, even though {maxDopText}. Developer or Enterprise Edition would allow higher DOP in the same conditions.",
                            Severity = PlanWarningSeverity.Warning
                        });
                    }
                }
                else if (!editionKnown || cannotTell)
                {
                    // No server context, edition unknown (e.g. collection failure), or a CPU count or
                    // MAXDOP that was needed and not read — suspect the limitation
                    var unread = serverMetadata?.SettingsUnavailable == true ? "MAXDOP setting" : "CPU count";
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 38,
                        WarningType = "Standard Edition DOP Limitation",
                        Message = cannotTell
                            ? $"DOP is limited to 2 and the plan uses batch mode operators. This server runs SQL Server Standard Edition, which caps parallelism at 2 when batch mode is in use. That may be the cause, but the server's {unread} could not be read. If it is, Developer or Enterprise Edition would allow higher DOP."
                            : "DOP is limited to 2 and the plan uses batch mode operators. This may be caused by the SQL Server Standard Edition limitation, which caps parallelism at 2 when batch mode is in use. If this server runs Standard Edition, Developer or Enterprise Edition would allow higher DOP.",
                        Severity = PlanWarningSeverity.Info
                    });
                }
            }
        }

        // Rules 25 (Ineffective Parallelism) and 31 (Parallel Wait Bottleneck) were removed.
        // The CPU:Elapsed ratio is now shown in the runtime summary, and wait stats speak
        // for themselves — no need for meta-warnings guessing at causes.

    }

    /// <summary>
    /// Whether the plan's missing index suggestions are for tables in more than one database. Then a
    /// table name alone can stand for two tables. A temp table is not counted: its name says where it is.
    /// </summary>
    private static bool SuggestionsNameSeveralDatabases(ParsedPlan plan) =>
        PlanStatements.EnumerateAll(plan)
            .SelectMany(stmt => stmt.MissingIndexes)
            .Where(mi => !string.IsNullOrEmpty(mi.Database) && !mi.Table.StartsWith('#'))
            .Select(mi => mi.Database)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Skip(1)
            .Any();

    private static void Rule30_MissingIndexQuality(PlanStatement stmt, AnalyzerConfig cfg, bool nameDatabase)
    {
        // Rule 30: Missing index quality evaluation
        if (!cfg.IsRuleDisabled(30))
        {
            // Detect duplicate suggestions for the same table
            /* #578: the database is part of the key. dbo.T in database A and dbo.T in database B
               are two tables, and their indexes cannot be consolidated into one. */
            var tableSuggestionCount = stmt.MissingIndexes
                .GroupBy(mi => $"{mi.Database}.{mi.Schema}.{mi.Table}", StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            foreach (var mi in stmt.MissingIndexes)
            {
                var keyCount = mi.EqualityColumns.Count + mi.InequalityColumns.Count;
                var includeCount = mi.IncludeColumns.Count;
                var tableKey = $"{mi.Database}.{mi.Schema}.{mi.Table}";
                var table = nameDatabase ? mi.FullTableName : mi.Table;

                // Low-impact suggestion (< 25% improvement)
                if (mi.Impact < 25)
                {
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 30,
                        WarningType = "Low Impact Index",
                        Message = string.Create(CultureInfo.InvariantCulture, $"Missing index suggestion for {table} has only {mi.Impact:F0}% estimated impact. Low-impact indexes add maintenance overhead (insert/update/delete cost) that may not justify the modest query improvement."),
                        Severity = PlanWarningSeverity.Info
                    });
                }

                // Wide INCLUDE columns (> 5)
                if (includeCount > 5)
                {
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 30,
                        WarningType = "Wide Index Suggestion",
                        Message = $"Missing index suggestion for {table} has {includeCount} INCLUDE columns. This is a \"kitchen sink\" index: SQL Server suggests covering every column the query touches, but the resulting index would be very wide and expensive to maintain. Evaluate which columns are actually needed, or consider a narrower index with fewer includes.",
                        Severity = PlanWarningSeverity.Warning
                    });
                }
                // Wide key columns (> 4)
                else if (keyCount > 4)
                {
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 30,
                        WarningType = "Wide Index Suggestion",
                        Message = $"Missing index suggestion for {table} has {keyCount} key columns ({mi.EqualityColumns.Count} equality + {mi.InequalityColumns.Count} inequality). Wide key columns increase index size and maintenance cost. Evaluate whether all key columns are needed for seek predicates.",
                        Severity = PlanWarningSeverity.Warning
                    });
                }

                // Multiple suggestions for same table
                if (tableSuggestionCount.TryGetValue(tableKey, out var count))
                {
                    stmt.PlanWarnings.Add(new PlanWarning
                    {
                        RuleNumber = 30,
                        WarningType = "Duplicate Index Suggestions",
                        Message = $"{count} missing index suggestions target {table}. Multiple suggestions for the same table often overlap: consolidate into fewer, broader indexes rather than creating all of them.",
                        Severity = PlanWarningSeverity.Warning
                    });
                    // Only warn once per table
                    tableSuggestionCount.Remove(tableKey);
                }
            }
        }

    }

    private static void Rule22Stmt_TableVariable(PlanStatement stmt, AnalyzerConfig cfg, ServerMetadata? serverMetadata)
    {
        // Rule 22 (statement-level): Table variable warnings
        // Walk the tree to find table variable references, then emit statement-level warnings
        if (!cfg.IsRuleDisabled(22) && stmt.RootNode != null)
        {
            var hasTableVar = false;
            var isModification = stmt.StatementType is "INSERT" or "UPDATE" or "DELETE" or "MERGE";
            var modifiesTableVar = false;
            var referencingNodeIds = new List<int>();
            var modifyingNodeIds = new List<int>();
            CheckForTableVariables(stmt.RootNode, isModification, ref hasTableVar, ref modifiesTableVar,
                referencingNodeIds, modifyingNodeIds);

            if (hasTableVar && !modifiesTableVar)
            {
                stmt.PlanWarnings.Add(new PlanWarning
                {
                    RuleNumber = 22,
                    WarningType = "Table Variable",
                    Message = "Table variable detected. Table variables lack column-level statistics, which causes bad row estimates, join choices, and memory grant decisions. Replace with a #temp table.",
                    Severity = PlanWarningSeverity.Warning,
                    OriginNodeIds = referencingNodeIds
                });
            }

            if (modifiesTableVar)
            {
                stmt.PlanWarnings.Add(new PlanWarning
                {
                    RuleNumber = 22,
                    WarningType = "Table Variable",
                    Message = "This query modifies a table variable, which forces the entire plan to run single-threaded. SQL Server cannot use parallelism for modifications to table variables. Replace with a #temp table to allow parallel execution.",
                    Severity = PlanWarningSeverity.Critical,
                    OriginNodeIds = modifyingNodeIds
                });
            }
        }
    }
}
