using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Xml.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class ShowPlanParser
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // Plan XML is untrusted input (opened/pasted/downloaded). Cap recursion depth so a
    // maliciously deep tree throws a catchable exception instead of an uncatchable
    // StackOverflowException that takes the whole process down.
    // Internal so tests can pin behavior just past each limit without hardcoding the values.
    internal const int MaxParseDepth = 1000;
    internal const int MaxParseCharacters = PlanXml.MaxCharacters;

    /* The XML limits bound the text, not the objects built from it: the same element can be read
       more than once, and a small file can name a lot of nodes. The walk counts the statements
       and operators it builds and stops at these, so the work and the memory end where the count
       does, not after the objects exist. Both sit far above any real plan (the largest measured
       has a few thousand operators) and above the MCP limits of 10,000 statements and 100,000
       operators. A statement's synthetic root node is counted with the statement. */
    internal const int MaxParsedStatements = 20_000;
    internal const int MaxParsedOperators = 100_000;

    /* Statement text is shared, not counted by the two limits above: a cursor builds one statement
       for each of its Operation elements, and each one is given the cursor's whole statement text,
       which later code copies or scans once per statement. So the lengths of the statement texts
       that statements are given are added up, and the sum has its own limit: twice the characters
       a plan can have, which no plan that reads each text once comes near. */
    internal const long MaxParsedStatementTextCharacters = 2L * PlanXml.MaxCharacters;

    /* The walk for one plan runs start to finish on one thread (RunOnParseThread, or the caller's
       thread in the browser), so a per-thread count needs no argument on every parse method.
       ParseDocument resets both before it starts. */
    [ThreadStatic] private static int _statementsParsed;
    [ThreadStatic] private static int _operatorsParsed;
    [ThreadStatic] private static long _statementTextParsed;

    private static void CountStatement()
    {
        if (++_statementsParsed > MaxParsedStatements)
            throw new InvalidOperationException(
                $"Plan has more than {MaxParsedStatements.ToString("N0", CultureInfo.InvariantCulture)} statements, which is more than can be parsed.");
    }

    private static void CountStatementText(string? statementText)
    {
        _statementTextParsed += statementText?.Length ?? 0;
        if (_statementTextParsed > MaxParsedStatementTextCharacters)
            throw new InvalidOperationException(
                $"Plan has more than {MaxParsedStatementTextCharacters.ToString("N0", CultureInfo.InvariantCulture)} characters of statement text across its statements, which is more than can be parsed.");
    }

    private static void CountOperator()
    {
        if (++_operatorsParsed > MaxParsedOperators)
            throw new InvalidOperationException(
                $"Plan has more than {MaxParsedOperators.ToString("N0", CultureInfo.InvariantCulture)} operators, which is more than can be parsed.");
    }

    /* #589: the tree walk recurses once per nested operator, and its frames are large. On a 1 MB
       caller thread (the UI thread, the CLI's main thread) the process died with an uncatchable
       StackOverflowException at about 450-480 levels, so the MaxParseDepth guard above could never
       fire. The walk now runs on its own thread, with a stack that holds MaxParseDepth levels many
       times over, and the guard is what stops a deep plan. Same fix as PerformanceMonitor#4551. */
    private const int ParseThreadStackBytes = 32 * 1024 * 1024;

    public static ParsedPlan Parse(string xml)
    {
        var plan = new ParsedPlan { RawXml = xml };
        XDocument document;
        try
        {
            /* The same limits as ParseAsync: this synchronous path (PlanViewerControl, the web
               viewer, the analysis pipeline) once went straight to XDocument.Parse with none. */
            document = PlanXml.Parse(xml);
        }
        catch (Exception exception)
        {
            plan.ParseError = exception.Message;
            return plan;
        }

        /* Blazor WebAssembly cannot start a thread, so the web viewer walks the tree on the
           calling thread, as before. */
        if (OperatingSystem.IsBrowser())
            return ParseDocument(document, plan, CancellationToken.None);

        try
        {
            return RunOnParseThread(() => ParseDocument(document, plan, CancellationToken.None));
        }
        catch (Exception exception)
        {
            plan.ParseError = exception.Message;
            return plan;
        }
    }

    internal static async Task<ParsedPlan> ParseAsync(
        string xml,
        CancellationToken cancellationToken,
        Action? beforeCostComputation = null)
    {
        var plan = new ParsedPlan { RawXml = xml };
        try
        {
            var document = await PlanXml.ParseAsync(xml, cancellationToken).ConfigureAwait(false);

            /* #589: after the await this runs on the calling thread or a thread-pool thread, and
               neither holds MaxParseDepth levels. The join blocks this thread for as long as the
               walk used to run on it, so the thread pool does no more work than before. */
            if (OperatingSystem.IsBrowser())
                return ParseDocument(document, plan, cancellationToken, beforeCostComputation);
            return RunOnParseThread(
                () => ParseDocument(document, plan, cancellationToken, beforeCostComputation));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            plan.ParseError = exception.Message;
            return plan;
        }
    }

    /// <summary>
    /// Runs <paramref name="walk"/> on a new thread with a <see cref="ParseThreadStackBytes"/> stack
    /// and waits for it. An exception the walk throws, such as an OperationCanceledException, is
    /// rethrown here unchanged. Nothing is left unhandled on the new thread, because an unhandled
    /// exception there would end the process. The caller's culture reaches the new thread with the
    /// execution context. The parser writes its own figures in the invariant culture, so the walk
    /// reads the caller's culture only for what it does not format itself.
    /// </summary>
    [UnsupportedOSPlatform("browser")]
    internal static ParsedPlan RunOnParseThread(Func<ParsedPlan> walk)
    {
        ParsedPlan? result = null;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = walk();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }, ParseThreadStackBytes)
        {
            IsBackground = true,
            Name = "Plan parser"
        };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result!;
    }

    internal static ParsedPlan ParseDocument(
        XDocument document,
        ParsedPlan plan,
        CancellationToken cancellationToken,
        Action? beforeCostComputation = null)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _statementsParsed = 0;
            _operatorsParsed = 0;
            _statementTextParsed = 0;
            var root = document.Root;
            if (root is null)
                return plan;

            // Recorded before the walk, so a plan the walk refuses or throws on is still known to be a plan.
            plan.IsShowPlanXml = root.Name == Ns + "ShowPlanXML";

            plan.BuildVersion = root.Attribute("Version")?.Value;
            plan.Build = root.Attribute("Build")?.Value;
            plan.ClusteredMode = root.Attribute("ClusteredMode")?.Value is "true" or "1";

            // Standard path: ShowPlanXML → BatchSequence → Batch → Statements
            foreach (var batchEl in root.Descendants(Ns + "Batch"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = new PlanBatch();
                foreach (var statementsEl in batchEl.Elements(Ns + "Statements"))
                {
                    foreach (var statementElement in statementsEl.Elements())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        batch.Statements.AddRange(ParseStatementAndChildren(
                            statementElement,
                            depth: 0,
                            cancellationToken));
                    }
                }
                if (batch.Statements.Count > 0)
                    plan.Batches.Add(batch);
                plan.BatchTexts.Add(StatementTexts(batchEl.Elements(Ns + "Statements"), cancellationToken));
            }

            // Fallback: some plan XML has StmtSimple directly under QueryPlan.
            if (plan.Batches.Count == 0)
            {
                var batch = new PlanBatch();
                foreach (var statementElement in OutermostStatements(root))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var pending = new Stack<PendingStatement>();
                    var statement = ParseStatement(statementElement, depth: 0, pending, cancellationToken);
                    if (statement is not null)
                        batch.Statements.Add(statement);
                    ParsePending(pending, cancellationToken);
                }
                if (batch.Statements.Count > 0)
                    plan.Batches.Add(batch);
                if (plan.BatchTexts.Count == 0)
                    plan.BatchTexts.Add(OutermostStatements(root).Select(ToText).ToList());
            }

            cancellationToken.ThrowIfCancellationRequested();
            beforeCostComputation?.Invoke();
            ComputeOperatorCosts(plan, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            plan.ParseError = exception.Message;
        }
        return plan;
    }

    /// <summary>
    /// Every StmtSimple under <paramref name="root"/> that has no StmtSimple above it, in document
    /// order. The walk does not go into a statement it yields: ParseStatement reads the
    /// StoredProc and UDF bodies below it, so the statements nested there are already parsed once,
    /// as part of their ancestor. Taking every StmtSimple at any depth parsed a statement k levels
    /// down k + 1 times and kept every copy, and it listed a procedure body's statements twice.
    /// Steps along the node links, so the cost is one visit per node, however deep the XML is.
    /// </summary>
    private static IEnumerable<XElement> OutermostStatements(XElement root)
    {
        var stmtSimple = Ns + "StmtSimple";
        XNode? node = root.FirstNode;
        while (node != null)
        {
            if (node is XElement element)
            {
                if (element.Name == stmtSimple)
                {
                    yield return element;
                }
                else if (element.FirstNode != null)
                {
                    node = element.FirstNode;
                    continue;
                }
            }

            // On to the next node that is not inside this one: the next sibling, or the next sibling of the nearest ancestor that has one.
            while (node != null && node.NextNode == null)
            {
                var parent = node.Parent;
                node = parent == root ? null : parent;
            }
            node = node?.NextNode;
        }
    }

    /// <summary>
    /// The text of each statement of a batch in document order, those inside IF, ELSE and WHILE
    /// included. The bodies of the procedures and functions it calls are not the batch's text. A loop
    /// with its own stack, as <see cref="ParsePending"/> is.
    /// </summary>
    private static List<PlanStatementText> StatementTexts(
        IEnumerable<XElement> statementsElements, CancellationToken cancellationToken)
    {
        var texts = new List<PlanStatementText>();
        var pending = new Stack<XElement>(statementsElements.Reverse());
        while (pending.TryPop(out var element))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = element.Name.LocalName;
            if (name is not ("Statements" or "Then" or "Else"))
                texts.Add(ToText(element));
            if (name is not ("Statements" or "Then" or "Else" or "StmtCond"))
                continue;

            foreach (var child in element.Elements().Reverse())
            {
                if (name == "Statements" || child.Name.LocalName is "Statements" or "Then" or "Else")
                    pending.Push(child);
            }
        }
        return texts;
    }

    /// <summary>True when the plan carries figures of a run, as an actual plan does.</summary>
    private static bool HasRunTimeFigures(XElement queryPlan) =>
        queryPlan.Element(Ns + "QueryTimeStats") != null || queryPlan.Descendants(Ns + "RunTimeInformation").Any();

    internal static PlanStatementText ToText(XElement statement)
    {
        // Its own plans: not those of its branches or of a module it calls.
        var plans = statement.Elements()
            .SelectMany(e => e.Name == Ns + "QueryPlan" ? [e]
                : e.Name == Ns + "Condition" || e.Name == Ns + "CursorPlan" ? e.Descendants(Ns + "QueryPlan")
                : Enumerable.Empty<XElement>())
            .ToList();
        var parameters = plans.Elements(Ns + "ParameterList").Elements(Ns + "ColumnReference")
            .Select(p => new PlanParameter
            {
                Name = p.Attribute("Column")?.Value ?? "",
                DataType = p.Attribute("ParameterDataType")?.Value ?? "",
                CompiledValue = p.Attribute("ParameterCompiledValue")?.Value,
                RuntimeValue = p.Attribute("ParameterRuntimeValue")?.Value
            })
            .Where(p => p.Name.Length > 0 && p.DataType.Length > 0)
            .ToList();
        var holdsBranches = statement.Name.LocalName == "StmtCond";
        var text = statement.Attribute("StatementText")?.Value ?? "";
        /* Only a database with Query Store writes the type. Without it, the names tell. */
        var type = statement.Attribute("StatementParameterizationType")?.Value is { } written
            ? (int)ParseDouble(written)
            : parameters.Count > 0 && parameters.TrueForAll(p => HasServerMadeName(p.Name) && text.Contains(p.Name, StringComparison.Ordinal))
                ? 2 : 0;
        return new PlanStatementText(
            text,
            Number("StatementCompId"),
            holdsBranches || statement.Attribute("StatementType")?.Value.StartsWith("COND", StringComparison.Ordinal) == true,
            holdsBranches,
            type,
            plans.Exists(HasRunTimeFigures),
            parameters,
            Number("StatementId"),
            statement.Attribute("ParentObjectId")?.Value,
            statement.Attribute("StatementType")?.Value ?? "");

        int Number(string attribute) =>
            int.TryParse(statement.Attribute(attribute)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;
    }

    /// <summary>Whether a name is one that the server gives a literal it made a parameter of: @0, @1 and so on.</summary>
    internal static bool HasServerMadeName(string name) =>
        name.Length > 1 && name[0] == '@' && name.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    /* One statement still to read: its element, how deep it is, and the list it goes into. */
    private readonly record struct PendingStatement(XElement Element, int Depth, List<PlanStatement> Into);

    /// <summary>
    /// Handles StmtSimple, StmtCond (IF/ELSE), StmtCursor and StmtReceive, and every statement nested in them.
    /// Returns a flat list of all parseable statements found.
    /// </summary>
    private static List<PlanStatement> ParseStatementAndChildren(
        XElement stmtEl,
        int depth = 0,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PlanStatement>();
        var pending = new Stack<PendingStatement>();
        pending.Push(new PendingStatement(stmtEl, depth, results));
        ParsePending(pending, cancellationToken);
        return results;
    }

    /* A loop with its own stack, not recursion. Blazor WebAssembly's interpreter has a 1 MB stack
       that no build setting raises, and with each level of IF blocks or procedure bodies on it the
       web viewer's page died at about 320 nested statements. Whatever is pushed last is read
       first, so what one statement holds is pushed last statement first. */
    private static void ParsePending(Stack<PendingStatement> pending, CancellationToken cancellationToken)
    {
        while (pending.TryPop(out var next))
            ParseOneStatement(next, pending, cancellationToken);
    }

    private static void PushStatements(
        Stack<PendingStatement> pending, XElement? statementsEl, int depth, List<PlanStatement> into)
    {
        if (statementsEl is null)
            return;
        foreach (var child in statementsEl.Elements().Reverse())
            pending.Push(new PendingStatement(child, depth, into));
    }

    private static void ParseOneStatement(
        PendingStatement next, Stack<PendingStatement> pending, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (stmtEl, depth, results) = next;
        if (depth > MaxParseDepth)
            throw new InvalidOperationException("Plan statement nesting exceeds the supported depth limit.");
        var localName = stmtEl.Name.LocalName;

        if (localName == "StmtCond")
        {
            /* Pushed ELSE first, THEN second and the condition's own sub-plans last (by
               ParseStatement), so that they are read in the opposite order. */
            PushStatements(pending, stmtEl.Element(Ns + "Else")?.Element(Ns + "Statements"), depth + 1, results);
            PushStatements(pending, stmtEl.Element(Ns + "Then")?.Element(Ns + "Statements"), depth + 1, results);

            /* IF/ELSE blocks. #580: Condition never holds a Stmt* element. Per the XSD
               (StmtCondType/Condition) it holds the condition's OWN QueryPlan (0 or 1) plus optional
               UDF sub-plans, while that plan's statement-level facts (StatementType "COND WITH QUERY",
               the hashes, StatementSetOptions) sit on the StmtCond itself. Recursing into Condition's
               children handed the bare QueryPlan to ParseStatement as if it were a statement: an empty
               "STATEMENT" placeholder, with the operator tree, hashes, missing indexes and warnings
               dropped. So the StmtCond is parsed as the statement, and Condition is where its plan and
               sub-plans are read from. A plain IF with neither stays out of the list, as before. */
            var condEl = stmtEl.Element(Ns + "Condition");
            if (condEl != null
                && (condEl.Element(Ns + "QueryPlan") != null || condEl.Element(Ns + "UDF") != null))
            {
                var condStmt = ParseStatement(stmtEl, depth, pending, cancellationToken, planContainerEl: condEl);
                if (condStmt != null)
                    results.Add(condStmt);
            }
        }
        else if (localName == "StmtCursor")
        {
            // Cursor plans — parse each Operation's QueryPlan
            var cursorPlanEl = stmtEl.Element(Ns + "CursorPlan");
            if (cursorPlanEl != null)
            {
                var cursorName = cursorPlanEl.Attribute("CursorName")?.Value;
                var cursorActualType = cursorPlanEl.Attribute("CursorActualType")?.Value;
                var cursorRequestedType = cursorPlanEl.Attribute("CursorRequestedType")?.Value;
                var cursorConcurrency = cursorPlanEl.Attribute("CursorConcurrency")?.Value;
                var cursorForwardOnly = cursorPlanEl.Attribute("ForwardOnly")?.Value is "true" or "1";

                foreach (var opEl in cursorPlanEl.Elements(Ns + "Operation"))
                {
                    var opType = opEl.Attribute("OperationType")?.Value ?? "CursorOp";
                    var qpEl = opEl.Element(Ns + "QueryPlan");
                    if (qpEl == null) continue;

                    // Build a synthetic StmtSimple-like wrapper for ParseStatement
                    var relOpEl = qpEl.Element(Ns + "RelOp");
                    if (relOpEl == null) continue;

                    var stmt = ParseQueryPlanAsStatement(stmtEl, qpEl, relOpEl, cancellationToken);
                    if (stmt != null)
                    {
                        // Override statement text with cursor context
                        if (string.IsNullOrEmpty(stmt.StatementText))
                            stmt.StatementText = $"Cursor: {cursorName} ({opType})";
                        stmt.CursorName = cursorName;
                        stmt.CursorActualType = cursorActualType;
                        stmt.CursorRequestedType = cursorRequestedType;
                        stmt.CursorConcurrency = cursorConcurrency;
                        stmt.CursorForwardOnly = cursorForwardOnly;

                        /* #491: the same StoredProc/UDF descent every other statement shape gets.
                           #456 taught ParseStatement to read sub-plan bodies, but a cursor's
                           operation statements are built HERE, through ParseQueryPlanAsStatement,
                           and never pass through ParseStatement - so a function called by the
                           cursor's query carried its whole body in the XML (the Operation element
                           holds the UDF sub-plan right next to this QueryPlan) and the parser
                           dropped every statement of it. Attaching the bodies to the operation's
                           statement is all it takes: PlanStatements.EnumerateAll already walks
                           UdfPlans/StoredProcPlan on every statement it yields, and since #486
                           every consumer reads that traversal. Depth passes through unchanged
                           (#484) - resetting it at this boundary would reopen the MaxParseDepth
                           bypass across cursor/procedure nesting. */
                        ParseSubPlans(stmt, opEl, depth, pending);
                        results.Add(stmt);
                    }
                }
            }
        }
        else if (localName == "StmtReceive")
        {
            /* Service Broker RECEIVE in the schema's StmtReceive form: no QueryPlan of its own, one
               under each ReceivePlan/Operation. Each becomes a statement, as a cursor's operations do,
               with the sub-plans that sit next to its QueryPlan (#491). */
            var any = false;
            foreach (var opEl in stmtEl.Elements(Ns + "ReceivePlan").Elements(Ns + "Operation"))
            {
                var qpEl = opEl.Element(Ns + "QueryPlan");
                var relOpEl = qpEl?.Element(Ns + "RelOp");
                if (qpEl == null || relOpEl == null) continue;

                var stmt = ParseQueryPlanAsStatement(stmtEl, qpEl, relOpEl, cancellationToken);
                if (stmt == null) continue;

                if (string.IsNullOrEmpty(stmt.StatementText))
                    stmt.StatementText = $"Receive ({opEl.Attribute("OperationType")?.Value ?? "ReceivePlan"})";
                ParseSubPlans(stmt, opEl, depth, pending);
                results.Add(stmt);
                any = true;
            }

            // With no operation to read, the statement itself still shows.
            if (!any)
            {
                var stmt = ParseStatement(stmtEl, depth, pending, cancellationToken);
                if (stmt != null)
                    results.Add(stmt);
            }
        }
        else
        {
            // StmtSimple or any other statement type
            var stmt = ParseStatement(stmtEl, depth, pending, cancellationToken);
            if (stmt != null)
                results.Add(stmt);
        }
    }

    /* The depth parameter exists for the StoredProc/UDF bodies below: they go on the pending
       stack one level deeper than this statement. #456 left it out, so the depth went back to
       zero at every procedure boundary and the MaxParseDepth guard in ParseOneStatement could
       never fire across StoredProc/UDF nesting.
       planContainerEl is where the QueryPlan and the UDF/StoredProc sub-plans are read from when
       that is not the statement element itself: a StmtCond keeps them under Condition (#580). */
    private static PlanStatement? ParseStatement(
        XElement stmtEl,
        int depth,
        Stack<PendingStatement> pending,
        CancellationToken cancellationToken,
        XElement? planContainerEl = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CountStatement();
        var statementText = stmtEl.Attribute("StatementText")?.Value ?? "";
        CountStatementText(statementText);
        var stmt = new PlanStatement
        {
            StatementText = statementText,
            StatementType = stmtEl.Attribute("StatementType")?.Value ?? "",
            StatementSubTreeCost = ParseDouble(stmtEl.Attribute("StatementSubTreeCost")?.Value),
            StatementEstRows = ParseDouble(stmtEl.Attribute("StatementEstRows")?.Value)
        };

        // StmtUseDb: capture the Database attribute
        if (stmtEl.Name.LocalName == "StmtUseDb")
            stmt.StmtUseDatabaseName = stmtEl.Attribute("Database")?.Value;

        var containerEl = planContainerEl ?? stmtEl;
        var queryPlanEl = containerEl.Element(Ns + "QueryPlan");

        // XSD gap: Dispatcher/PSP (on StmtSimple, not inside QueryPlan)
        var dispatcherEl = stmtEl.Element(Ns + "Dispatcher");
        if (dispatcherEl != null)
        {
            stmt.Dispatcher = new DispatcherInfo();
            foreach (var pspEl in dispatcherEl.Elements(Ns + "ParameterSensitivePredicate"))
            {
                var psp = new ParameterSensitivePredicateInfo
                {
                    LowBoundary = ParseDouble(pspEl.Attribute("LowBoundary")?.Value),
                    HighBoundary = ParseDouble(pspEl.Attribute("HighBoundary")?.Value)
                };
                var predEl = pspEl.Element(Ns + "Predicate")?.Descendants(Ns + "ScalarOperator").FirstOrDefault();
                psp.PredicateText = predEl?.Attribute("ScalarString")?.Value;
                foreach (var statEl in pspEl.Elements(Ns + "StatisticsInfo"))
                {
                    psp.Statistics.Add(new OptimizerStatsUsageItem
                    {
                        StatisticsName = UnbracketName(statEl.Attribute("Statistics")?.Value),
                        TableName = UnbracketName(statEl.Attribute("Table")?.Value),
                        DatabaseName = UnbracketOptional(statEl.Attribute("Database")?.Value),
                        SchemaName = UnbracketOptional(statEl.Attribute("Schema")?.Value),
                        ModificationCount = ParseLong(statEl.Attribute("ModificationCount")?.Value),
                        SamplingPercent = ParseDouble(statEl.Attribute("SamplingPercent")?.Value),
                        LastUpdate = statEl.Attribute("LastUpdate")?.Value
                    });
                }
                stmt.Dispatcher.ParameterSensitivePredicates.Add(psp);
            }
            foreach (var oppEl in dispatcherEl.Elements(Ns + "OptionalParameterPredicate"))
            {
                var opp = new OptionalParameterPredicateInfo();
                var oppPredEl = oppEl.Element(Ns + "Predicate")?.Descendants(Ns + "ScalarOperator").FirstOrDefault();
                opp.PredicateText = oppPredEl?.Attribute("ScalarString")?.Value;
                stmt.Dispatcher.OptionalParameterPredicates.Add(opp);
            }
        }

        /* #455: sub-plans are read BEFORE the no-QueryPlan early return below, because an
           EXEC <procedure> statement has no QueryPlan of its own - every plan lives in the body -
           so it took that early return and never reached this code, seventy lines further down. The
           parser looked like it descended into procedures and in the one case that matters never
           did. The same was true of a UDF call whose statement carries no plan of its own. */
        ParseSubPlans(stmt, containerEl, depth, pending);

        if (queryPlanEl == null)
        {
            /* #580: the statement attributes (QueryHash, QueryPlanHash, StatementId and the rest)
               sit on the statement element and never depended on a QueryPlan child, but they were
               read only after this return, so a MULTIPLE PLAN statement lost the hashes it carries. */
            ParseStmtAttributes(stmt, stmtEl);

            // Statements with no QueryPlan (e.g., DECLARE/ASSIGN) still get a synthetic
            // root node so they appear in the statement tab list.
            var stmtType = stmt.StatementType.Length > 0
                ? stmt.StatementType.ToUpperInvariant()
                : "STATEMENT";
            stmt.RootNode = new PlanNode
            {
                NodeId = -1,
                PhysicalOp = stmtType,
                LogicalOp = stmtType,
                IconName = stmtType switch
                {
                    "ASSIGN" => "assign",
                    "DECLARE" => "declare",
                    _ => "language_construct_catch_all"
                }
            };
            return stmt;
        }

        stmt.HasQueryPlan = true;
        ParseStmtAttributes(stmt, stmtEl);
        ParseQueryPlanElements(stmt, stmtEl, queryPlanEl);

        // Root RelOp — wrap in a synthetic statement-type node (SELECT, INSERT, etc.)
        var relOpEl = queryPlanEl.Element(Ns + "RelOp");
        if (relOpEl != null)
        {
            var opNode = ParseRelOp(relOpEl, cancellationToken: cancellationToken);
            var stmtType = stmt.StatementType.Length > 0
                ? stmt.StatementType.ToUpperInvariant()
                : "QUERY";

            var stmtNode = new PlanNode
            {
                NodeId = -1,
                PhysicalOp = stmtType,
                LogicalOp = stmtType,
                EstimatedTotalSubtreeCost = stmt.StatementSubTreeCost,
                EstimateRows = stmt.StatementEstRows,
                IconName = stmtType switch
                {
                    "SELECT" => "result",
                    "INSERT" => "insert",
                    "UPDATE" => "update",
                    "DELETE" => "delete",
                    _ => "language_construct_catch_all"
                }
            };
            opNode.Parent = stmtNode;
            stmtNode.Children.Add(opNode);
            stmt.RootNode = stmtNode;
        }


        return stmt;
    }

    /// <summary>
    /// Puts the StoredProc/UDF sub-plans hanging off <paramref name="containerEl"/> onto
    /// <paramref name="stmt"/>, and their statements on <paramref name="pending"/> to be read.
    /// One reader shared by ParseStatement — where StmtSimple carries the
    /// UDF/StoredProc elements directly — and the StmtCursor (#491) and StmtReceive branches, where
    /// they sit beside the QueryPlan under an Operation instead, so the shapes
    /// cannot drift apart the way the analyzer and the mapper once did (#455).
    /// The body statements are one level deeper than the caller's (#484): resetting the depth at a
    /// sub-plan boundary is exactly the MaxParseDepth bypass #484 closed.
    /// </summary>
    private static void ParseSubPlans(
        PlanStatement stmt,
        XElement containerEl,
        int depth,
        Stack<PendingStatement> pending)
    {
        // XSD gap: UDF sub-plans
        foreach (var udfEl in containerEl.Elements(Ns + "UDF"))
        {
            var udfInfo = new FunctionPlanInfo
            {
                ProcName = udfEl.Attribute("ProcName")?.Value ?? "",
                IsNativelyCompiled = udfEl.Attribute("IsNativelyCompiled")?.Value is "true" or "1"
            };
            stmt.UdfPlans.Add(udfInfo);
        }

        // XSD gap: StoredProc sub-plan
        var storedProcEl = containerEl.Element(Ns + "StoredProc");
        if (storedProcEl != null)
        {
            var spInfo = new FunctionPlanInfo
            {
                ProcName = storedProcEl.Attribute("ProcName")?.Value ?? "",
                IsNativelyCompiled = storedProcEl.Attribute("IsNativelyCompiled")?.Value is "true" or "1"
            };
            stmt.StoredProcPlan = spInfo;
            PushStatements(pending, storedProcEl.Element(Ns + "Statements"), depth + 1, spInfo.Statements);
        }

        // Pushed after the procedure's body, so that the function bodies are read before it
        var udfEls = containerEl.Elements(Ns + "UDF").ToList();
        for (var i = udfEls.Count - 1; i >= 0; i--)
            PushStatements(pending, udfEls[i].Element(Ns + "Statements"), depth + 1, stmt.UdfPlans[i].Statements);
    }

    /// <summary>
    /// Parse a QueryPlan element that comes from a cursor or RECEIVE Operation (no parent StmtSimple).
    /// </summary>
    private static PlanStatement? ParseQueryPlanAsStatement(
        XElement stmtEl,
        XElement queryPlanEl,
        XElement relOpEl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CountStatement();
        var statementText = stmtEl.Attribute("StatementText")?.Value ?? "";
        CountStatementText(statementText);
        var stmt = new PlanStatement
        {
            StatementText = statementText,
            StatementType = stmtEl.Attribute("StatementType")?.Value ?? "SELECT",
            StatementSubTreeCost = ParseDouble(stmtEl.Attribute("StatementSubTreeCost")?.Value),
            StatementEstRows = ParseDouble(stmtEl.Attribute("StatementEstRows")?.Value)
        };

        stmt.HasQueryPlan = true;
        ParseStmtAttributes(stmt, stmtEl);
        ParseQueryPlanElements(stmt, stmtEl, queryPlanEl);

        var opNode = ParseRelOp(relOpEl, cancellationToken: cancellationToken);
        var stmtType = stmt.StatementType.Length > 0
            ? stmt.StatementType.ToUpperInvariant()
            : "QUERY";

        // Use subtree cost from RelOp if statement cost is 0
        if (stmt.StatementSubTreeCost <= 0)
            stmt.StatementSubTreeCost = opNode.EstimatedTotalSubtreeCost;

        // Rows can be estimated at 0, so only a missing attribute takes the operator's estimate
        if (stmtEl.Attribute("StatementEstRows") == null)
            stmt.StatementEstRows = opNode.EstimateRows;

        var stmtNode = new PlanNode
        {
            NodeId = -1,
            PhysicalOp = stmtType,
            LogicalOp = stmtType,
            EstimatedTotalSubtreeCost = stmt.StatementSubTreeCost,
            EstimateRows = stmt.StatementEstRows,
            IconName = stmtType switch
            {
                "SELECT" => "result",
                "INSERT" => "insert",
                "UPDATE" => "update",
                "DELETE" => "delete",
                _ => "language_construct_catch_all"
            }
        };
        opNode.Parent = stmtNode;
        stmtNode.Children.Add(opNode);
        stmt.RootNode = stmtNode;

        return stmt;
    }

    /// <summary>
    /// Parse attributes from StmtSimple element.
    /// </summary>
    private static void ParseStmtAttributes(PlanStatement stmt, XElement stmtEl)
    {
        stmt.StatementOptmLevel = stmtEl.Attribute("StatementOptmLevel")?.Value;
        stmt.StatementOptmEarlyAbortReason = stmtEl.Attribute("StatementOptmEarlyAbortReason")?.Value;
        stmt.StatementParameterizationType = stmtEl.Attribute("StatementParameterizationType") is { } parameterization ? (int)ParseDouble(parameterization.Value) : null;
        stmt.StatementSqlHandle = stmtEl.Attribute("StatementSqlHandle")?.Value;
        stmt.DatabaseContextSettingsId = ParseLong(stmtEl.Attribute("DatabaseContextSettingsId")?.Value);
        stmt.ParentObjectId = stmtEl.Attribute("ParentObjectId") is { } parent ? (int)ParseDouble(parent.Value) : null;
        stmt.SecurityPolicyApplied = stmtEl.Attribute("SecurityPolicyApplied")?.Value is "true" or "1";
        stmt.BatchModeOnRowStoreUsed = stmtEl.Attribute("BatchModeOnRowStoreUsed")?.Value is "true" or "1";
        stmt.QueryHash = stmtEl.Attribute("QueryHash")?.Value;
        stmt.QueryPlanHash = stmtEl.Attribute("QueryPlanHash")?.Value;

        // Bug fix 1.3: CE version is on StmtSimple per XSD
        stmt.CardinalityEstimationModelVersion = (int)ParseDouble(stmtEl.Attribute("CardinalityEstimationModelVersion")?.Value);

        // Wave 3.6: Query Store hint attributes
        stmt.QueryStoreStatementHintId = (int)ParseDouble(stmtEl.Attribute("QueryStoreStatementHintId")?.Value);
        stmt.QueryStoreStatementHintText = stmtEl.Attribute("QueryStoreStatementHintText")?.Value;
        stmt.QueryStoreStatementHintSource = stmtEl.Attribute("QueryStoreStatementHintSource")?.Value;

        // XSD gap: Statement-level identifiers and handles
        stmt.StatementId = (int)ParseDouble(stmtEl.Attribute("StatementId")?.Value);
        stmt.StatementCompId = (int)ParseDouble(stmtEl.Attribute("StatementCompId")?.Value);
        stmt.PlanGuideDB = stmtEl.Attribute("PlanGuideDB")?.Value;
        stmt.PlanGuideName = stmtEl.Attribute("PlanGuideName")?.Value;
        stmt.TemplatePlanGuideDB = stmtEl.Attribute("TemplatePlanGuideDB")?.Value;
        stmt.TemplatePlanGuideName = stmtEl.Attribute("TemplatePlanGuideName")?.Value;
        stmt.ParameterizedPlanHandle = stmtEl.Attribute("ParameterizedPlanHandle")?.Value;
        stmt.BatchSqlHandle = stmtEl.Attribute("BatchSqlHandle")?.Value;
        stmt.ContainsLedgerTables = stmtEl.Attribute("ContainsLedgerTables")?.Value is "true" or "1";
        stmt.QueryCompilationReplay = (int)ParseDouble(stmtEl.Attribute("QueryCompilationReplay")?.Value);
    }

    /// <summary>
    /// Parse child elements of QueryPlan (memory grant, stats, parameters, etc.)
    /// </summary>
    private static void ParseQueryPlanElements(PlanStatement stmt, XElement stmtEl, XElement queryPlanEl)
    {
        // StatementSetOptions (child element of StmtSimple)
        var setOptsEl = stmtEl.Element(Ns + "StatementSetOptions");
        if (setOptsEl != null)
        {
            stmt.SetOptions = new SetOptionsInfo
            {
                AnsiNulls = setOptsEl.Attribute("ANSI_NULLS")?.Value is "true" or "1",
                AnsiPadding = setOptsEl.Attribute("ANSI_PADDING")?.Value is "true" or "1",
                AnsiWarnings = setOptsEl.Attribute("ANSI_WARNINGS")?.Value is "true" or "1",
                ArithAbort = setOptsEl.Attribute("ARITHABORT")?.Value is "true" or "1",
                ConcatNullYieldsNull = setOptsEl.Attribute("CONCAT_NULL_YIELDS_NULL")?.Value is "true" or "1",
                NumericRoundAbort = setOptsEl.Attribute("NUMERIC_ROUNDABORT")?.Value is "true" or "1",
                QuotedIdentifier = setOptsEl.Attribute("QUOTED_IDENTIFIER")?.Value is "true" or "1"
            };
        }

        // Memory grant info
        var memEl = queryPlanEl.Element(Ns + "MemoryGrantInfo");
        if (memEl != null)
        {
            // SQL Server 2022 writes GrantedMemory="0" MaxUsedMemory="0" into plans that never ran, so a
            // stated run time figure counts only when the statement ran.
            var ran = ParseLong(memEl.Attribute("MaxUsedMemory")?.Value) > 0 || HasRunTimeFigures(queryPlanEl);
            bool Recorded(string name) => ran && long.TryParse(memEl.Attribute(name)?.Value,
                System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _);

            stmt.MemoryGrant = new MemoryGrantInfo
            {
                SerialRequiredMemoryKB = ParseLong(memEl.Attribute("SerialRequiredMemory")?.Value),
                SerialDesiredMemoryKB = ParseLong(memEl.Attribute("SerialDesiredMemory")?.Value),
                RequiredMemoryKB = ParseLong(memEl.Attribute("RequiredMemory")?.Value),
                DesiredMemoryKB = ParseLong(memEl.Attribute("DesiredMemory")?.Value),
                RequestedMemoryKB = ParseLong(memEl.Attribute("RequestedMemory")?.Value),
                HasRequestedMemory = Recorded("RequestedMemory"),
                GrantedMemoryKB = ParseLong(memEl.Attribute("GrantedMemory")?.Value),
                HasGrantedMemory = Recorded("GrantedMemory"),
                MaxUsedMemoryKB = ParseLong(memEl.Attribute("MaxUsedMemory")?.Value),
                HasMaxUsedMemory = Recorded("MaxUsedMemory"),
                // GrantWaitTime is in milliseconds. Measured on SQL Server 2022 (16.0.4255): an actual plan
                // with a 26 second grant wait wrote GrantWaitTime="26003" beside Warnings/Wait
                // WaitTime="26" (that one is seconds), with a 3.7 second statement elapsed time. The
                // showplan schema's note on this attribute reads as seconds; do not follow it.
                GrantWaitTimeMs = ParseLong(memEl.Attribute("GrantWaitTime")?.Value),
                HasGrantWaitTime = Recorded("GrantWaitTime"),
                LastRequestedMemoryKB = ParseLong(memEl.Attribute("LastRequestedMemory")?.Value),
                IsMemoryGrantFeedbackAdjusted = memEl.Attribute("IsMemoryGrantFeedbackAdjusted")?.Value
            };
        }

        // Statement-level metadata from QueryPlan attributes
        stmt.CachedPlanSizeKB = ParseLong(queryPlanEl.Attribute("CachedPlanSize")?.Value);
        stmt.DegreeOfParallelism = (int)ParseDouble(queryPlanEl.Attribute("DegreeOfParallelism")?.Value);
        stmt.NonParallelPlanReason = queryPlanEl.Attribute("NonParallelPlanReason")?.Value;
        stmt.RetrievedFromCache = stmtEl.Attribute("RetrievedFromCache")?.Value is { } fromCache
            ? fromCache is "true" or "1"
            : null;
        stmt.CompileTimeMs = ParseLong(queryPlanEl.Attribute("CompileTime")?.Value);
        stmt.CompileMemoryKB = ParseLong(queryPlanEl.Attribute("CompileMemory")?.Value);
        stmt.CompileCPUMs = ParseLong(queryPlanEl.Attribute("CompileCPU")?.Value);

        // Fallback: some plans have CE version on QueryPlan instead of StmtSimple
        if (stmt.CardinalityEstimationModelVersion == 0)
            stmt.CardinalityEstimationModelVersion = (int)ParseDouble(queryPlanEl.Attribute("CardinalityEstimationModelVersion")?.Value);

        // Wave 2.5: MaxQueryMemory
        stmt.MaxQueryMemoryKB = ParseLong(queryPlanEl.Attribute("MaxQueryMemory")?.Value);

        // Wave 3.1: EffectiveDOP + DOP feedback
        stmt.EffectiveDOP = (int)ParseDouble(queryPlanEl.Attribute("EffectiveDegreeOfParallelism")?.Value);
        stmt.DOPFeedbackAdjusted = queryPlanEl.Attribute("IsDOPFeedbackAdjusted")?.Value;

        stmt.UsePlan = queryPlanEl.Attribute("UsePlan")?.Value is "true" or "1";

        // Wave 3.5: ParameterizedText
        stmt.ParameterizedText = queryPlanEl.Element(Ns + "ParameterizedText")?.Value;

        // XSD gap: QueryPlan-level attributes
        stmt.ContainsInterleavedExecutionCandidates = queryPlanEl.Attribute("ContainsInterleavedExecutionCandidates")?.Value is "true" or "1";
        stmt.ContainsInlineScalarTsqlUdfs = queryPlanEl.Attribute("ContainsInlineScalarTsqlUdfs")?.Value is "true" or "1";
        stmt.QueryVariantID = (int)ParseDouble(queryPlanEl.Attribute("QueryVariantID")?.Value);
        stmt.DispatcherPlanHandle = queryPlanEl.Attribute("DispatcherPlanHandle")?.Value;
        stmt.ExclusiveProfileTimeActive = queryPlanEl.Attribute("ExclusiveProfileTimeActive")?.Value is "true" or "1";

        // QueryPlan-level MemoryGrant attribute (unsignedLong)
        stmt.QueryPlanMemoryGrantKB = ParseLong(queryPlanEl.Attribute("MemoryGrant")?.Value);

        // XSD gap: OptimizationReplay
        var optReplayEl = queryPlanEl.Element(Ns + "OptimizationReplay");
        if (optReplayEl != null)
            stmt.OptimizationReplayScript = optReplayEl.Attribute("Script")?.Value;

        // Missing indexes
        stmt.MissingIndexes = ParseMissingIndexes(queryPlanEl);

        // Wave 2.8: QueryPlan-level warnings
        var planWarningsEl = queryPlanEl.Element(Ns + "Warnings");
        if (planWarningsEl != null)
            stmt.PlanWarnings = ParseWarningsFromElement(planWarningsEl);

        // OptimizerHardwareDependentProperties
        var hwEl = queryPlanEl.Element(Ns + "OptimizerHardwareDependentProperties");
        if (hwEl != null)
        {
            stmt.HardwareProperties = new OptimizerHardwareInfo
            {
                EstimatedAvailableMemoryGrant = ParseLong(hwEl.Attribute("EstimatedAvailableMemoryGrant")?.Value),
                EstimatedPagesCached = ParseLong(hwEl.Attribute("EstimatedPagesCached")?.Value),
                EstimatedAvailableDOP = (int)ParseDouble(hwEl.Attribute("EstimatedAvailableDegreeOfParallelism")?.Value),
                MaxCompileMemory = ParseLong(hwEl.Attribute("MaxCompileMemory")?.Value)
            };
        }

        // OptimizerStatsUsage
        var statsUsageEl = queryPlanEl.Element(Ns + "OptimizerStatsUsage");
        stmt.HasStatsUsage = statsUsageEl != null;
        if (statsUsageEl != null)
        {
            foreach (var statEl in statsUsageEl.Elements(Ns + "StatisticsInfo"))
            {
                stmt.StatsUsage.Add(new OptimizerStatsUsageItem
                {
                    StatisticsName = UnbracketName(statEl.Attribute("Statistics")?.Value),
                    // A temp table's statistic names the table the padded internal way an operator's Object does.
                    TableName = CleanTempTableName(UnbracketName(statEl.Attribute("Table")?.Value)),
                    DatabaseName = UnbracketOptional(statEl.Attribute("Database")?.Value),
                    SchemaName = UnbracketOptional(statEl.Attribute("Schema")?.Value),
                    ModificationCount = ParseLong(statEl.Attribute("ModificationCount")?.Value),
                    SamplingPercent = ParseDouble(statEl.Attribute("SamplingPercent")?.Value),
                    LastUpdate = statEl.Attribute("LastUpdate")?.Value
                });
            }
        }

        // ThreadStat (actual plans)
        var threadStatEl = queryPlanEl.Element(Ns + "ThreadStat");
        if (threadStatEl != null)
        {
            stmt.ThreadStats = new ThreadStatInfo
            {
                Branches = (int)ParseDouble(threadStatEl.Attribute("Branches")?.Value),
                UsedThreads = (int)ParseDouble(threadStatEl.Attribute("UsedThreads")?.Value)
            };
            foreach (var trEl in threadStatEl.Elements(Ns + "ThreadReservation"))
            {
                stmt.ThreadStats.Reservations.Add(new ThreadReservation
                {
                    NodeId = (int)ParseDouble(trEl.Attribute("NodeId")?.Value),
                    ReservedThreads = (int)ParseDouble(trEl.Attribute("ReservedThreads")?.Value)
                });
            }
        }

        // ParameterList
        var paramListEl = queryPlanEl.Element(Ns + "ParameterList");
        if (paramListEl != null)
        {
            foreach (var paramEl in paramListEl.Elements(Ns + "ColumnReference"))
            {
                stmt.Parameters.Add(new PlanParameter
                {
                    Name = paramEl.Attribute("Column")?.Value ?? "",
                    DataType = paramEl.Attribute("ParameterDataType")?.Value ?? "",
                    CompiledValue = paramEl.Attribute("ParameterCompiledValue")?.Value,
                    RuntimeValue = paramEl.Attribute("ParameterRuntimeValue")?.Value
                });
            }
        }

        // WaitStats (actual plans)
        var waitStatsEl = queryPlanEl.Element(Ns + "WaitStats");
        if (waitStatsEl != null)
        {
            foreach (var waitEl in waitStatsEl.Elements(Ns + "Wait"))
            {
                stmt.WaitStats.Add(new WaitStatInfo
                {
                    WaitType = waitEl.Attribute("WaitType")?.Value ?? "",
                    WaitTimeMs = ParseLong(waitEl.Attribute("WaitTimeMs")?.Value),
                    WaitCount = ParseLong(waitEl.Attribute("WaitCount")?.Value)
                });
            }
        }

        // QueryTimeStats (actual plans)
        var queryTimeEl = queryPlanEl.Element(Ns + "QueryTimeStats");
        if (queryTimeEl != null)
        {
            stmt.QueryTimeStats = new QueryTimeInfo
            {
                CpuTimeMs = ParseLong(queryTimeEl.Attribute("CpuTime")?.Value),
                ElapsedTimeMs = ParseLong(queryTimeEl.Attribute("ElapsedTime")?.Value)
            };
            stmt.QueryUdfCpuTimeMs = ParseLong(queryTimeEl.Attribute("UdfCpuTime")?.Value);
            stmt.QueryUdfElapsedTimeMs = ParseLong(queryTimeEl.Attribute("UdfElapsedTime")?.Value);
        }

        // Wave 3.12: TraceFlags
        foreach (var traceFlagsEl in queryPlanEl.Elements(Ns + "TraceFlags"))
        {
            var isCompile = traceFlagsEl.Attribute("IsCompileTime")?.Value is "true" or "1";
            foreach (var tf in traceFlagsEl.Elements(Ns + "TraceFlag"))
            {
                stmt.TraceFlags.Add(new TraceFlagInfo
                {
                    Value = (int)ParseDouble(tf.Attribute("Value")?.Value),
                    Scope = tf.Attribute("Scope")?.Value ?? "",
                    IsCompileTime = isCompile
                });
            }
        }

        // Wave 3.13: IndexedViewInfo
        var ivInfoEl = queryPlanEl.Element(Ns + "IndexedViewInfo");
        if (ivInfoEl != null)
        {
            foreach (var objEl in ivInfoEl.Elements(Ns + "Object"))
            {
                var db = UnbracketOptional(objEl.Attribute("Database")?.Value);
                var schema = UnbracketOptional(objEl.Attribute("Schema")?.Value);
                var table = UnbracketOptional(objEl.Attribute("Table")?.Value);
                var index = UnbracketOptional(objEl.Attribute("Index")?.Value);
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(db)) parts.Add(db);
                if (!string.IsNullOrEmpty(schema)) parts.Add(schema);
                if (!string.IsNullOrEmpty(table)) parts.Add(table);
                if (!string.IsNullOrEmpty(index)) parts.Add(index);
                var name = string.Join(".", parts);
                if (!string.IsNullOrEmpty(name))
                    stmt.IndexedViews.Add(name);
            }
        }

        // XSD gap: CardinalityFeedback
        var ceFeedbackEl = queryPlanEl.Element(Ns + "CardinalityFeedback");
        if (ceFeedbackEl != null)
        {
            foreach (var entry in ceFeedbackEl.Elements(Ns + "Entry"))
            {
                stmt.CardinalityFeedback.Add(new CardinalityFeedbackEntry
                {
                    Key = ParseLong(entry.Attribute("Key")?.Value),
                    Value = ParseLong(entry.Attribute("Value")?.Value)
                });
            }
        }
    }


}
