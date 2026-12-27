using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class ShowPlanParser
{
    private static PlanNode ParseRelOp(
        XElement relOpEl,
        int depth = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaxParseDepth)
            throw new InvalidOperationException("Plan operator nesting exceeds the supported depth limit.");
        CountOperator();

        var node = ParseRelOpWithoutChildren(relOpEl);

        // Recurse into child RelOps
        foreach (var childRelOp in FindChildRelOps(relOpEl))
        {
            var childNode = ParseRelOp(childRelOp, depth + 1, cancellationToken);
            childNode.Parent = node;
            node.Children.Add(childNode);
        }

        return node;
    }

    /* One operator, all but its children. Apart from ParseRelOp, and never inlined into it, so that
       the method that calls itself keeps a small stack frame. In Blazor WebAssembly the interpreter's
       stack is 1 MB whatever the build asks for, and with these locals in the recursion the web
       viewer's page died at about 290 nested operators. */
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PlanNode ParseRelOpWithoutChildren(XElement relOpEl)
    {
        var node = new PlanNode
        {
            NodeId = (int)ParseDouble(relOpEl.Attribute("NodeId")?.Value),
            PhysicalOp = relOpEl.Attribute("PhysicalOp")?.Value ?? "",
            LogicalOp = relOpEl.Attribute("LogicalOp")?.Value ?? "",
            EstimatedTotalSubtreeCost = ParseDouble(relOpEl.Attribute("EstimatedTotalSubtreeCost")?.Value),
            EstimateRows = ParseDouble(relOpEl.Attribute("EstimateRows")?.Value),
            EstimateIO = ParseDouble(relOpEl.Attribute("EstimateIO")?.Value),
            EstimateCPU = ParseDouble(relOpEl.Attribute("EstimateCPU")?.Value),
            EstimateRebinds = ParseDouble(relOpEl.Attribute("EstimateRebinds")?.Value),
            EstimateRewinds = ParseDouble(relOpEl.Attribute("EstimateRewinds")?.Value),
            EstimateExecutions = ParseDouble(relOpEl.Attribute("EstimateExecutions")?.Value),
            EstimatedRowSize = (int)ParseDouble(relOpEl.Attribute("AvgRowSize")?.Value),
            Parallel = relOpEl.Attribute("Parallel")?.Value is "true" or "1",
            Partitioned = relOpEl.Attribute("Partitioned")?.Value is "true" or "1",
            ExecutionMode = relOpEl.Attribute("EstimatedExecutionMode")?.Value,
            IsAdaptive = relOpEl.Attribute("IsAdaptive")?.Value is "true" or "1",
            AdaptiveThresholdRows = ParseDouble(relOpEl.Attribute("AdaptiveThresholdRows")?.Value),
            EstimatedJoinType = relOpEl.Attribute("EstimatedJoinType")?.Value,
            // Wave 3.14: Estimated DOP per operator
            EstimatedDOP = (int)ParseDouble(relOpEl.Attribute("EstimatedAvailableDegreeOfParallelism")?.Value),
            // XSD gap: RelOp-level metadata
            GroupExecuted = relOpEl.Attribute("GroupExecuted")?.Value is "true" or "1",
            RemoteDataAccess = relOpEl.Attribute("RemoteDataAccess")?.Value is "true" or "1",
            OptimizedHalloweenProtectionUsed = relOpEl.Attribute("OptimizedHalloweenProtectionUsed")?.Value is "true" or "1",
            StatsCollectionId = ParseLong(relOpEl.Attribute("StatsCollectionId")?.Value)
        };

        // Spool operators: prepend Eager/Lazy from LogicalOp to PhysicalOp
        // XML has PhysicalOp="Index Spool" but LogicalOp="Eager Spool" — show "Eager Index Spool"
        if (node.PhysicalOp.EndsWith("Spool", StringComparison.OrdinalIgnoreCase)
            && node.LogicalOp.StartsWith("Eager", StringComparison.OrdinalIgnoreCase))
        {
            node.PhysicalOp = "Eager " + node.PhysicalOp;
        }
        else if (node.PhysicalOp.EndsWith("Spool", StringComparison.OrdinalIgnoreCase)
            && node.LogicalOp.StartsWith("Lazy", StringComparison.OrdinalIgnoreCase))
        {
            node.PhysicalOp = "Lazy " + node.PhysicalOp;
        }


        // Icon mapping is deferred until after StorageType is parsed below,
        // so columnstore scans (which surface as Clustered/Index Scan with
        // Storage="ColumnStore") can be routed to the columnstore icon.

        // Handle operator-specific element
        var physicalOpEl = GetOperatorElement(relOpEl);
        if (physicalOpEl != null)
            ParseOperatorProperties(node, relOpEl, physicalOpEl);

        // Output columns
        var outputList = relOpEl.Element(Ns + "OutputList");
        if (outputList != null)
        {
            var cols = outputList.Elements(Ns + "ColumnReference")
                .Select(c => FormatColumnRef(c))
                .Where(s => !string.IsNullOrEmpty(s));
            var colList = string.Join(", ", cols);
            if (!string.IsNullOrEmpty(colList))
                node.OutputColumns = colList;
        }

        // Warnings
        node.Warnings = ParseWarnings(relOpEl);

        // SpillOccurred detail flag (node-level boolean)
        var warningsCheckEl = relOpEl.Element(Ns + "Warnings");
        if (warningsCheckEl?.Element(Ns + "SpillOccurred") != null)
            node.SpillOccurredDetail = true;

        // Wave 3.2: MemoryFractions (on RelOp)
        var memFracEl = relOpEl.Element(Ns + "MemoryFractions");
        if (memFracEl != null)
        {
            node.MemoryFractionInput = ParseDouble(memFracEl.Attribute("Input")?.Value);
            node.MemoryFractionOutput = ParseDouble(memFracEl.Attribute("Output")?.Value);
        }

        // Wave 3.3: RunTimePartitionSummary (on RelOp)
        var rtPartEl = relOpEl.Element(Ns + "RunTimePartitionSummary");
        if (rtPartEl != null)
        {
            var partAccEl = rtPartEl.Element(Ns + "PartitionsAccessed");
            if (partAccEl != null)
            {
                node.PartitionsAccessed = (int)ParseDouble(partAccEl.Attribute("PartitionCount")?.Value);
                var ranges = partAccEl.Elements(Ns + "PartitionRange")
                    .Select(r => $"{r.Attribute("Start")?.Value}-{r.Attribute("End")?.Value}");
                node.PartitionRanges = string.Join(", ", ranges);
                if (string.IsNullOrEmpty(node.PartitionRanges))
                    node.PartitionRanges = null;
            }
        }

        // Wave 2.4: Per-operator memory grants (MemoryGrant on RelOp)
        var memGrantEl = relOpEl.Element(Ns + "MemoryGrant");
        if (memGrantEl != null)
        {
            node.MemoryGrantKB = ParseLong(memGrantEl.Attribute("GrantedMemory")?.Value);
            node.DesiredMemoryKB = ParseLong(memGrantEl.Attribute("DesiredMemory")?.Value);
            node.MaxUsedMemoryKB = ParseLong(memGrantEl.Attribute("MaxUsedMemory")?.Value);
        }

        ParseRuntimeInformation(node, relOpEl);

        // Map to icon — done here so columnstore scans (Clustered/Index Scan
        // with Storage="ColumnStore") and Parallelism subtypes (which depend on
        // LogicalOp) can be routed to their specific icons.
        node.IconName = PlanIconMapper.GetIconName(node.PhysicalOp, node.StorageType, node.LogicalOp);

        return node;
    }

    private static void ParseOperatorProperties(PlanNode node, XElement relOpEl, XElement physicalOpEl)
    {
        // Top N Sort — XML element is <TopSort> but PhysicalOp is "Sort"
        if (physicalOpEl.Name.LocalName == "TopSort")
            node.LogicalOp = "Top N Sort";

        // Object reference (table/index name) — scoped to stop at child RelOps
        var objEl = ScopedDescendants(physicalOpEl, Ns + "Object").FirstOrDefault();
        if (objEl != null)
        {
            var db = UnbracketOptional(objEl.Attribute("Database")?.Value);
            var schema = UnbracketOptional(objEl.Attribute("Schema")?.Value);
            var table = CleanTempTableName(UnbracketName(objEl.Attribute("Table")?.Value));
            var index = UnbracketOptional(objEl.Attribute("Index")?.Value);

            node.DatabaseName = db;
            node.SchemaName = schema;
            node.IndexName = index;

            var shortParts = new List<string>();
            if (!string.IsNullOrEmpty(schema)) shortParts.Add(schema);
            if (!string.IsNullOrEmpty(table)) shortParts.Add(table);
            node.ObjectName = shortParts.Count > 0 ? string.Join(".", shortParts) : null;

            var fullParts = new List<string>();
            if (!string.IsNullOrEmpty(db)) fullParts.Add(db);
            if (!string.IsNullOrEmpty(schema)) fullParts.Add(schema);
            if (!string.IsNullOrEmpty(table)) fullParts.Add(table);
            var fullName = string.Join(".", fullParts);
            if (!string.IsNullOrEmpty(index))
                fullName += $".{index}";
            node.FullObjectName = !string.IsNullOrEmpty(fullName) ? fullName : null;

            node.StorageType = objEl.Attribute("Storage")?.Value;
            node.ServerName = UnbracketOptional(objEl.Attribute("Server")?.Value);
            node.ObjectAlias = UnbracketOptional(objEl.Attribute("Alias")?.Value);
            node.IndexKind = objEl.Attribute("IndexKind")?.Value;
            node.FilteredIndex = objEl.Attribute("Filtered")?.Value is "true" or "1";
            node.TableReferenceId = (int)ParseDouble(objEl.Attribute("TableReferenceId")?.Value);
        }

        // Nonclustered indexes maintained by modification operators. A single-row INSERT ... VALUES
        // is a ScalarInsert, which lists them the same way Update does.
        var opName = physicalOpEl.Name.LocalName;
        if (opName is "Update" or "SimpleUpdate" or "CreateIndex" or "ScalarInsert")
        {
            var ncObjects = ScopedDescendants(physicalOpEl, Ns + "Object")
                .Where(o => string.Equals(o.Attribute("IndexKind")?.Value, "NonClustered", StringComparison.OrdinalIgnoreCase))
                .ToList();
            node.NonClusteredIndexCount = ncObjects.Count;
            foreach (var ncObj in ncObjects)
            {
                var ixName = UnbracketOptional(ncObj.Attribute("Index")?.Value);
                if (!string.IsNullOrEmpty(ixName))
                    node.NonClusteredIndexNames.Add(ixName);
            }
        }

        // Hash keys for hash match operators
        var hashKeysProbeEl = physicalOpEl.Element(Ns + "HashKeysProbe");
        if (hashKeysProbeEl != null)
        {
            var cols = hashKeysProbeEl.Elements(Ns + "ColumnReference")
                .Select(c => FormatColumnRef(c))
                .Where(s => !string.IsNullOrEmpty(s));
            node.HashKeysProbe = string.Join(", ", cols);
        }
        var hashKeysBuildEl = physicalOpEl.Element(Ns + "HashKeysBuild");
        if (hashKeysBuildEl != null)
        {
            var cols = hashKeysBuildEl.Elements(Ns + "ColumnReference")
                .Select(c => FormatColumnRef(c))
                .Where(s => !string.IsNullOrEmpty(s));
            node.HashKeysBuild = string.Join(", ", cols);
        }

        // Ordered attribute
        node.Ordered = physicalOpEl.Attribute("Ordered")?.Value == "true" || physicalOpEl.Attribute("Ordered")?.Value == "1";

        // Seek predicates — scoped to stop at child RelOps
        var seekPreds = ScopedDescendants(physicalOpEl, Ns + "SeekPredicateNew")
            .Concat(ScopedDescendants(physicalOpEl, Ns + "SeekPredicate"));
        // Each element is one range: the seek returns the rows of any of them. The comparisons inside one,
        // also across its SeekKeys, hold together.
        var seekRange = 0;
        foreach (var sp in seekPreds)
        {
            var seekParts = new List<SeekComparison>();
            // SQL Server 2005 writes SeekPredicate, which holds the ranges itself. Later versions
            // write SeekPredicateNew, which holds them in SeekKeys elements.
            var keySets = sp.Name == Ns + "SeekPredicate"
                ? new[] { sp }
                : sp.Elements(Ns + "SeekKeys");
            foreach (var seekKeys in keySets)
            {
                // Prefix, StartRange and EndRange with a ScanType, or IsNotNull with just a column
                foreach (var range in seekKeys.Elements())
                {
                    if (range.Name == Ns + "IsNotNull")
                    {
                        seekParts.AddRange(range.Elements(Ns + "ColumnReference")
                            .Select(c => new SeekComparison(seekRange + 1, FormatColumnRef(c), "IS NOT NULL", null)));
                        continue;
                    }

                    var scanType = range.Attribute("ScanType")?.Value;
                    var cols = range.Element(Ns + "RangeColumns")?
                        .Elements(Ns + "ColumnReference")
                        .Select(FormatColumnRef)
                        .ToList();
                    var exprs = range.Element(Ns + "RangeExpressions")?
                        .Elements(Ns + "ScalarOperator")
                        .Select(so => so.Attribute("ScalarString")?.Value ?? "?")
                        .ToList();

                    if (cols != null && exprs != null)
                    {
                        var op = scanType switch
                        {
                            "EQ" => "=",
                            "GT" => ">",
                            "GE" => ">=",
                            "LT" => "<",
                            "LE" => "<=",
                            _ => scanType ?? "="
                        };
                        for (int ci = 0; ci < cols.Count && ci < exprs.Count; ci++)
                            seekParts.Add(new SeekComparison(seekRange + 1, cols[ci], op, exprs[ci]));
                    }
                }
            }
            if (seekParts.Count > 0)
                seekRange++;
            node.SeekComparisons.AddRange(seekParts);
        }
        if (seekRange > 0)
            node.SeekPredicates = string.Join("\n", node.SeekComparisons.GroupBy(c => c.Range)
                .Select(range => (seekRange > 1 ? $"Range {range.Key}: " : "") + string.Join(", ", range)));

        // GuessedSelectivity — check if optimizer guessed selectivity on predicates
        if (ScopedDescendants(physicalOpEl, Ns + "GuessedSelectivity").Any())
            node.GuessedSelectivity = true;

        // Residual predicate
        var predEl = physicalOpEl.Elements(Ns + "Predicate").FirstOrDefault();
        if (predEl != null)
        {
            var scalarOp = predEl.Descendants(Ns + "ScalarOperator").FirstOrDefault();
            node.Predicate = scalarOp?.Attribute("ScalarString")?.Value;
        }

        // Partitioning type (for parallelism operators)
        node.PartitioningType = physicalOpEl.Attribute("PartitioningType")?.Value;

        // Build/Probe residuals (Hash Match)
        var buildResEl = physicalOpEl.Element(Ns + "BuildResidual");
        if (buildResEl != null)
        {
            var so = buildResEl.Descendants(Ns + "ScalarOperator").FirstOrDefault();
            node.BuildResidual = so?.Attribute("ScalarString")?.Value;
        }
        var probeResEl = physicalOpEl.Element(Ns + "ProbeResidual");
        if (probeResEl != null)
        {
            var so = probeResEl.Descendants(Ns + "ScalarOperator").FirstOrDefault();
            node.ProbeResidual = so?.Attribute("ScalarString")?.Value;
        }

        // Wave 2.1/2.2: Merge Residual + PassThru (Merge Join + Nested Loops)
        var residualEl = physicalOpEl.Element(Ns + "Residual");
        if (residualEl != null)
        {
            var so = residualEl.Descendants(Ns + "ScalarOperator").FirstOrDefault();
            node.MergeResidual = so?.Attribute("ScalarString")?.Value;
        }
        var passThruEl = physicalOpEl.Element(Ns + "PassThru");
        if (passThruEl != null)
        {
            var so = passThruEl.Descendants(Ns + "ScalarOperator").FirstOrDefault();
            node.PassThru = so?.Attribute("ScalarString")?.Value;
        }

        // OrderBy columns (Sort operator)
        var orderByEl = physicalOpEl.Element(Ns + "OrderBy");
        if (orderByEl != null)
        {
            var obParts = orderByEl.Elements(Ns + "OrderByColumn")
                .Select(obc =>
                {
                    var ascending = obc.Attribute("Ascending")?.Value is not ("false" or "False" or "0");
                    var colRef = obc.Element(Ns + "ColumnReference");
                    var name = colRef != null ? FormatColumnRef(colRef) : "";
                    return string.IsNullOrEmpty(name) ? "" : $"{name} {(ascending ? "ASC" : "DESC")}";
                })
                .Where(s => !string.IsNullOrEmpty(s));
            var obStr = string.Join(", ", obParts);
            if (!string.IsNullOrEmpty(obStr))
                node.OrderBy = obStr;
        }

        // OuterReferences (Nested Loops)
        var outerRefsEl = physicalOpEl.Element(Ns + "OuterReferences");
        if (outerRefsEl != null)
        {
            var refs = outerRefsEl.Elements(Ns + "ColumnReference")
                .Select(c => FormatColumnRef(c))
                .Where(s => !string.IsNullOrEmpty(s));
            var refsStr = string.Join(", ", refs);
            if (!string.IsNullOrEmpty(refsStr))
                node.OuterReferences = refsStr;
            node.BareOuterReferences.AddRange(outerRefsEl.Elements(Ns + "ColumnReference")
                .Where(c => UnbracketName(c.Attribute("Table")?.Value).Length == 0)
                .Select(c => UnbracketName(c.Attribute("Column")?.Value))
                .Where(s => s.Length > 0));
        }

        // Inner/Outer side join columns (Merge Join)
        node.InnerSideJoinColumns = ParseColumnList(physicalOpEl, "InnerSideJoinColumns");
        node.OuterSideJoinColumns = ParseColumnList(physicalOpEl, "OuterSideJoinColumns");

        // GroupBy columns (Hash/Stream Aggregate)
        node.GroupBy = ParseColumnList(physicalOpEl, "GroupBy");

        // Partition columns (Parallelism)
        node.PartitionColumns = ParseColumnList(physicalOpEl, "PartitionColumns");

        // Wave 2.6: Parallelism HashKeys
        node.HashKeys = ParseColumnList(physicalOpEl, "HashKeys");

        // Segment column
        var segColEl = physicalOpEl.Element(Ns + "SegmentColumn")?.Element(Ns + "ColumnReference");
        if (segColEl != null)
            node.SegmentColumn = FormatColumnRef(segColEl);

        // Defined values (Compute Scalar)
        var definedValsEl = physicalOpEl.Element(Ns + "DefinedValues");
        if (definedValsEl != null)
        {
            var dvParts = new List<string>();
            foreach (var dvEl in definedValsEl.Elements(Ns + "DefinedValue"))
            {
                var colRef = dvEl.Element(Ns + "ColumnReference");
                var scalarOp = dvEl.Element(Ns + "ScalarOperator");
                var colName = colRef != null ? FormatColumnRef(colRef) : "";
                var expr = scalarOp?.Attribute("ScalarString")?.Value ?? "";
                if (!string.IsNullOrEmpty(colName) && !string.IsNullOrEmpty(expr))
                    dvParts.Add($"{colName} = {expr}");
                else if (!string.IsNullOrEmpty(expr))
                    dvParts.Add(expr);
                else if (!string.IsNullOrEmpty(colName))
                    dvParts.Add(colName);
            }
            if (dvParts.Count > 0)
                node.DefinedValues = string.Join("; ", dvParts);
        }

        // IndexScan / TableScan properties
        node.ScanDirection = physicalOpEl.Attribute("ScanDirection")?.Value;
        node.ForcedIndex = physicalOpEl.Attribute("ForcedIndex")?.Value is "true" or "1";
        node.ForceScan = physicalOpEl.Attribute("ForceScan")?.Value is "true" or "1";
        node.ForceSeek = physicalOpEl.Attribute("ForceSeek")?.Value is "true" or "1";
        node.NoExpandHint = physicalOpEl.Attribute("NoExpandHint")?.Value is "true" or "1";
        node.Lookup = physicalOpEl.Attribute("Lookup")?.Value is "true" or "1";
        node.DynamicSeek = physicalOpEl.Attribute("DynamicSeek")?.Value is "true" or "1";

        // Override PhysicalOp, LogicalOp, and icon when Lookup=true.
        // SQL Server's XML emits PhysicalOp="Clustered Index Seek" with <IndexScan Lookup="1">
        // rather than "Key Lookup (Clustered)" — correct the label here so all display
        // paths (node card, tooltip, properties panel) show the right operator name.
        if (node.Lookup)
        {
            var isHeap = node.IndexKind?.Equals("Heap", StringComparison.OrdinalIgnoreCase) == true
                         || node.PhysicalOp.StartsWith("RID Lookup", StringComparison.OrdinalIgnoreCase);
            node.PhysicalOp = isHeap ? "RID Lookup (Heap)" : "Key Lookup (Clustered)";
            node.LogicalOp = isHeap ? "RID Lookup" : "Key Lookup";
            node.IconName = isHeap ? "rid_lookup" : "bookmark_lookup";
        }

        // Table cardinality and rows to be read (on <RelOp> per XSD). EstimatedRowsRead stays 0 when
        // the plan does not carry it: EstimateRowsWithoutRowGoal is a different quantity (the output
        // estimate before the row goal), and the viewer shows each only when the plan has it.
        node.TableCardinality = ParseDouble(relOpEl.Attribute("TableCardinality")?.Value);
        node.HasTableCardinality = relOpEl.Attribute("TableCardinality") != null;
        node.EstimatedRowsRead = ParseDouble(relOpEl.Attribute("EstimatedRowsRead")?.Value);
        node.EstimateRowsWithoutRowGoal = ParseDouble(relOpEl.Attribute("EstimateRowsWithoutRowGoal")?.Value);

        // TOP operator properties
        var topExprEl = physicalOpEl.Element(Ns + "TopExpression")?.Descendants(Ns + "ScalarOperator").FirstOrDefault();
        if (topExprEl != null)
            node.TopExpression = topExprEl.Attribute("ScalarString")?.Value;
        node.IsPercent = physicalOpEl.Attribute("IsPercent")?.Value is "true" or "1";
        node.WithTies = physicalOpEl.Attribute("WithTies")?.Value is "true" or "1";

        // Wave 2.7: Top OffsetExpression, RowCount, Rows
        var offsetEl = physicalOpEl.Element(Ns + "OffsetExpression")?.Descendants(Ns + "ScalarOperator").FirstOrDefault();
        if (offsetEl != null)
            node.OffsetExpression = offsetEl.Attribute("ScalarString")?.Value;
        node.RowCount = physicalOpEl.Attribute("RowCount")?.Value is "true" or "1";
        node.TopRows = (int)ParseDouble(physicalOpEl.Attribute("Rows")?.Value);

        // Sort properties
        node.SortDistinct = physicalOpEl.Attribute("Distinct")?.Value is "true" or "1";

        // Filter properties
        node.StartupExpression = physicalOpEl.Attribute("StartupExpression")?.Value is "true" or "1";

        // Nested Loops properties
        node.NLOptimized = physicalOpEl.Attribute("Optimized")?.Value is "true" or "1";
        node.WithOrderedPrefetch = physicalOpEl.Attribute("WithOrderedPrefetch")?.Value is "true" or "1";
        node.WithUnorderedPrefetch = physicalOpEl.Attribute("WithUnorderedPrefetch")?.Value is "true" or "1";

        // Hash Match properties
        node.ManyToMany = physicalOpEl.Attribute("ManyToMany")?.Value is "true" or "1";
        node.BitmapCreator = physicalOpEl.Attribute("BitmapCreator")?.Value is "true" or "1";

        // Parallelism properties
        node.Remoting = physicalOpEl.Attribute("Remoting")?.Value is "true" or "1";
        node.LocalParallelism = physicalOpEl.Attribute("LocalParallelism")?.Value is "true" or "1";

        // Wave 3.8: Spool Stack + PrimaryNodeId
        node.SpoolStack = physicalOpEl.Attribute("Stack")?.Value is "true" or "1";
        node.PrimaryNodeId = (int)ParseDouble(physicalOpEl.Attribute("PrimaryNodeId")?.Value);

        // Eager Index Spool — suggest CREATE INDEX from SeekPredicateNew + OutputList
        if (node.LogicalOp == "Eager Spool")
            node.SuggestedIndex = SuggestSpoolIndex(relOpEl, physicalOpEl);

        // Wave 3.9: Update DMLRequestSort + ActionColumn
        node.DMLRequestSort = physicalOpEl.Attribute("DMLRequestSort")?.Value is "true" or "1";
        var actionColEl = physicalOpEl.Element(Ns + "ActionColumn")?.Element(Ns + "ColumnReference");
        if (actionColEl != null)
            node.ActionColumn = FormatColumnRef(actionColEl);

        // SET predicate (UPDATE operator)
        var setPredicateEl = physicalOpEl.Element(Ns + "SetPredicate");
        if (setPredicateEl != null)
        {
            var so = setPredicateEl.Descendants(Ns + "ScalarOperator").FirstOrDefault();
            node.SetPredicate = so?.Attribute("ScalarString")?.Value;
        }

        // XSD gap: ForceSeekColumnCount (IndexScan)
        node.ForceSeekColumnCount = (int)ParseDouble(physicalOpEl.Attribute("ForceSeekColumnCount")?.Value);

        // XSD gap: PartitionId (IndexScan, TableScan, Sort, NestedLoops, AdaptiveJoin)
        var partitionIdEl = physicalOpEl.Element(Ns + "PartitionId");
        if (partitionIdEl != null)
        {
            var pidCols = partitionIdEl.Elements(Ns + "ColumnReference")
                .Select(c => FormatColumnRef(c))
                .Where(s => !string.IsNullOrEmpty(s));
            var pidStr = string.Join(", ", pidCols);
            if (!string.IsNullOrEmpty(pidStr))
                node.PartitionId = pidStr;
        }

        // XSD gap: StarJoinInfo (Hash, Merge, NL, AdaptiveJoin)
        var starJoinEl = physicalOpEl.Element(Ns + "StarJoinInfo");
        if (starJoinEl != null)
        {
            node.IsStarJoin = starJoinEl.Attribute("Root")?.Value is "true" or "1";
            node.StarJoinOperationType = starJoinEl.Attribute("OperationType")?.Value;
        }

        // XSD gap: ProbeColumn (NL, Parallelism, Update)
        var probeColEl = physicalOpEl.Element(Ns + "ProbeColumn")?.Element(Ns + "ColumnReference");
        if (probeColEl != null)
            node.ProbeColumn = FormatColumnRef(probeColEl);

        // XSD gap: InRow (Parallelism)
        node.InRow = physicalOpEl.Attribute("InRow")?.Value is "true" or "1";

        // XSD gap: ComputeSequence (ComputeScalar)
        node.ComputeSequence = physicalOpEl.Attribute("ComputeSequence")?.Value is "true" or "1";

        // XSD gap: RollupInfo (StreamAggregate)
        var rollupEl = physicalOpEl.Element(Ns + "RollupInfo");
        if (rollupEl != null)
        {
            node.RollupHighestLevel = (int)ParseDouble(rollupEl.Attribute("HighestLevel")?.Value);
            foreach (var rlEl in rollupEl.Elements(Ns + "RollupLevel"))
                node.RollupLevels.Add((int)ParseDouble(rlEl.Attribute("Level")?.Value));
        }

        // XSD gap: TVF ParameterList
        var tvfParamListEl = physicalOpEl.Element(Ns + "ParameterList");
        if (tvfParamListEl != null)
        {
            var tvfCols = tvfParamListEl.Elements(Ns + "ColumnReference")
                .Select(c => FormatColumnRef(c))
                .Where(s => !string.IsNullOrEmpty(s));
            var tvfStr = string.Join(", ", tvfCols);
            if (!string.IsNullOrEmpty(tvfStr))
                node.TvfParameters = tvfStr;
            // Also check for ScalarOperator children (TVF can have scalar params)
            if (string.IsNullOrEmpty(node.TvfParameters))
            {
                var tvfScalars = tvfParamListEl.Elements(Ns + "ScalarOperator")
                    .Select(s => s.Attribute("ScalarString")?.Value)
                    .Where(s => !string.IsNullOrEmpty(s));
                var tvfScalarStr = string.Join(", ", tvfScalars);
                if (!string.IsNullOrEmpty(tvfScalarStr))
                    node.TvfParameters = tvfScalarStr;
            }
        }

        // XSD gap: OriginalActionColumn (Update)
        var origActionColEl = physicalOpEl.Element(Ns + "OriginalActionColumn")?.Element(Ns + "ColumnReference");
        if (origActionColEl != null)
            node.OriginalActionColumn = FormatColumnRef(origActionColEl);

        // XSD gap: Scalar UDF structured detection
        foreach (var udfEl in ScopedDescendants(physicalOpEl, Ns + "UserDefinedFunction"))
        {
            var udfRef = new ScalarUdfReference
            {
                FunctionName = UnbracketMultiPart(udfEl.Attribute("FunctionName")?.Value ?? ""),
                IsClrFunction = udfEl.Attribute("IsClrFunction")?.Value is "true" or "1"
            };
            var clrEl = udfEl.Element(Ns + "CLRFunction");
            if (clrEl != null)
            {
                udfRef.ClrAssembly = clrEl.Attribute("Assembly")?.Value;
                udfRef.ClrClass = clrEl.Attribute("Class")?.Value;
                udfRef.ClrMethod = clrEl.Attribute("Method")?.Value;
            }
            if (!string.IsNullOrEmpty(udfRef.FunctionName))
                node.ScalarUdfs.Add(udfRef);
        }

        // XSD gap: TieColumns (Top operator)
        node.TieColumns = ParseColumnList(physicalOpEl, "TieColumns");

        // XSD gap: UDXName (Extension operator)
        node.UdxName = physicalOpEl.Attribute("UDXName")?.Value;

        // XSD gap: Operator-level IndexedViewInfo
        var opIvInfoEl = physicalOpEl.Element(Ns + "IndexedViewInfo");
        if (opIvInfoEl != null)
        {
            foreach (var ivObjEl in opIvInfoEl.Elements(Ns + "Object"))
            {
                var ivDb = UnbracketOptional(ivObjEl.Attribute("Database")?.Value);
                var ivSchema = UnbracketOptional(ivObjEl.Attribute("Schema")?.Value);
                var ivTable = UnbracketOptional(ivObjEl.Attribute("Table")?.Value);
                var ivIndex = UnbracketOptional(ivObjEl.Attribute("Index")?.Value);
                var ivParts = new List<string>();
                if (!string.IsNullOrEmpty(ivDb)) ivParts.Add(ivDb);
                if (!string.IsNullOrEmpty(ivSchema)) ivParts.Add(ivSchema);
                if (!string.IsNullOrEmpty(ivTable)) ivParts.Add(ivTable);
                if (!string.IsNullOrEmpty(ivIndex)) ivParts.Add(ivIndex);
                var ivName = string.Join(".", ivParts);
                if (!string.IsNullOrEmpty(ivName))
                    node.OperatorIndexedViews.Add(ivName);
            }
        }

        // XSD gap: NamedParameterList (IndexScan)
        var namedParamListEl = physicalOpEl.Element(Ns + "NamedParameterList");
        if (namedParamListEl != null)
        {
            foreach (var npEl in namedParamListEl.Elements(Ns + "NamedParameter"))
            {
                var np = new NamedParameterInfo
                {
                    Name = npEl.Attribute("Name")?.Value ?? ""
                };
                var npScalar = npEl.Element(Ns + "ScalarOperator");
                if (npScalar != null)
                    np.ScalarString = npScalar.Attribute("ScalarString")?.Value;
                if (!string.IsNullOrEmpty(np.Name))
                    node.NamedParameters.Add(np);
            }
        }

        // XSD gap: Remote operator metadata
        node.RemoteDestination = physicalOpEl.Attribute("RemoteDestination")?.Value;
        node.RemoteSource = physicalOpEl.Attribute("RemoteSource")?.Value;
        node.RemoteObject = physicalOpEl.Attribute("RemoteObject")?.Value;
        node.RemoteQuery = physicalOpEl.Attribute("RemoteQuery")?.Value;

        // ForeignKeyReferenceCheck attributes
        node.ForeignKeyReferencesCount = (int)ParseDouble(physicalOpEl.Attribute("ForeignKeyReferencesCount")?.Value);
        node.NoMatchingIndexCount = (int)ParseDouble(physicalOpEl.Attribute("NoMatchingIndexCount")?.Value);
        node.PartialMatchingIndexCount = (int)ParseDouble(physicalOpEl.Attribute("PartialMatchingIndexCount")?.Value);

        // ConstantScan Values — parse Values/Row/ScalarOperator children
        var valuesEl = physicalOpEl.Element(Ns + "Values");
        if (valuesEl != null)
        {
            var rowParts = new List<string>();
            foreach (var rowEl in valuesEl.Elements(Ns + "Row"))
            {
                var scalars = rowEl.Elements(Ns + "ScalarOperator")
                    .Select(s => s.Attribute("ScalarString")?.Value ?? "")
                    .Where(s => !string.IsNullOrEmpty(s));
                var rowStr = string.Join(", ", scalars);
                if (!string.IsNullOrEmpty(rowStr))
                    rowParts.Add($"({rowStr})");
            }
            if (rowParts.Count > 0)
                node.ConstantScanValues = string.Join(", ", rowParts);
        }

        // UDX UsedUDXColumns — column references for CLR aggregate operators
        var udxColsEl = physicalOpEl.Element(Ns + "UsedUDXColumns");
        if (udxColsEl != null)
        {
            var udxCols = udxColsEl.Elements(Ns + "ColumnReference")
                .Select(c => FormatColumnRef(c))
                .Where(s => !string.IsNullOrEmpty(s));
            var udxColStr = string.Join(", ", udxCols);
            if (!string.IsNullOrEmpty(udxColStr))
                node.UdxUsedColumns = udxColStr;
        }
    }

    private static void ParseRuntimeInformation(PlanNode node, XElement relOpEl)
    {
        var runtimeEl = relOpEl.Element(Ns + "RunTimeInformation");
        if (runtimeEl != null)
        {
            node.HasActualStats = true;
            long totalRows = 0, totalExecutions = 0, totalRowsRead = 0;
            long totalRebinds = 0, totalRewinds = 0;
            // Elapsed takes the max across threads, but thread 0 is the coordinator
            // in a parallel plan: no rows, and an elapsed equal to the whole parallel
            // branch's wall clock. Taking the max over it makes every operator in the
            // branch look like it took the branch's entire duration. A serial plan has
            // one thread numbered 0, which is a worker, so fall back to it.
            long maxElapsed = 0, maxWorkerElapsed = 0, totalCpu = 0;
            var sawWorkerThread = false;
            long totalLogicalReads = 0, totalPhysicalReads = 0;
            long totalScans = 0, totalReadAheads = 0;
            long totalLobLogicalReads = 0, totalLobPhysicalReads = 0, totalLobReadAheads = 0;
            long totalSegmentReads = 0, totalSegmentSkips = 0;
            long totalUdfCpu = 0, maxUdfElapsed = 0;
            long totalInputMemoryGrant = 0, totalOutputMemoryGrant = 0, totalUsedMemoryGrant = 0;
            string? actualExecMode = null;
            string? actualJoinType = null;
            // Whether any thread carries ActualRowsRead: older builds write none, and a sum of 0 cannot
            // say whether the scan read nothing or the plan never recorded it.
            var hasRowsRead = false;
            // The same for the read counters: the last known actual plan of a query has none of them.
            var recordedReads = ReadCounters.None;
            long ParseReads(XElement thread, string name, ReadCounters counter)
            {
                var attribute = thread.Attribute(name);
                if (attribute != null)
                    recordedReads |= counter;
                return ParseLong(attribute?.Value);
            }

            foreach (var thread in runtimeEl.Elements(Ns + "RunTimeCountersPerThread"))
            {
                totalRows += ParseLong(thread.Attribute("ActualRows")?.Value);
                totalExecutions += ParseLong(thread.Attribute("ActualExecutions")?.Value);
                var rowsReadAttr = thread.Attribute("ActualRowsRead");
                hasRowsRead |= rowsReadAttr != null;
                totalRowsRead += ParseLong(rowsReadAttr?.Value);
                totalRebinds += ParseLong(thread.Attribute("ActualRebinds")?.Value);
                totalRewinds += ParseLong(thread.Attribute("ActualRewinds")?.Value);
                totalCpu += ParseLong(thread.Attribute("ActualCPUms")?.Value);
                totalLogicalReads += ParseReads(thread, "ActualLogicalReads", ReadCounters.Logical);
                totalPhysicalReads += ParseReads(thread, "ActualPhysicalReads", ReadCounters.Physical);
                totalScans += ParseLong(thread.Attribute("ActualScans")?.Value);
                totalReadAheads += ParseReads(thread, "ActualReadAheads", ReadCounters.ReadAhead);
                totalLobLogicalReads += ParseReads(thread, "ActualLobLogicalReads", ReadCounters.LobLogical);
                totalLobPhysicalReads += ParseReads(thread, "ActualLobPhysicalReads", ReadCounters.LobPhysical);
                totalLobReadAheads += ParseReads(thread, "ActualLobReadAheads", ReadCounters.LobReadAhead);

                // Wave 3.10: Columnstore segment reads/skips
                totalSegmentReads += ParseLong(thread.Attribute("SegmentReads")?.Value);
                totalSegmentSkips += ParseLong(thread.Attribute("SegmentSkips")?.Value);

                // Wave 3.11: UDF timing
                totalUdfCpu += ParseLong(thread.Attribute("UdfCpuTime")?.Value);
                var udfElapsed = ParseLong(thread.Attribute("UdfElapsedTime")?.Value);
                if (udfElapsed > maxUdfElapsed) maxUdfElapsed = udfElapsed;

                // Per-operator memory grant: each thread reports its own share, so the operator figure is the sum
                var inputMem = ParseLong(thread.Attribute("InputMemoryGrant")?.Value);
                var outputMem = ParseLong(thread.Attribute("OutputMemoryGrant")?.Value);
                var usedMem = ParseLong(thread.Attribute("UsedMemoryGrant")?.Value);
                totalInputMemoryGrant += inputMem;
                totalOutputMemoryGrant += outputMem;
                totalUsedMemoryGrant += usedMem;

                actualExecMode ??= thread.Attribute("ActualExecutionMode")?.Value;

                // An adaptive join reports the join it ran on each thread. A thread that did no work
                // may not have it, or may not agree, so only a thread that ran is asked.
                if (ParseLong(thread.Attribute("ActualExecutions")?.Value) > 0)
                    actualJoinType ??= thread.Attribute("ActualJoinType")?.Value;

                var elapsed = ParseLong(thread.Attribute("ActualElapsedms")?.Value);
                if (elapsed > maxElapsed) maxElapsed = elapsed;

                var threadId = (int)ParseDouble(thread.Attribute("Thread")?.Value);
                if (threadId > 0)
                {
                    sawWorkerThread = true;
                    if (elapsed > maxWorkerElapsed) maxWorkerElapsed = elapsed;
                }
            }

            node.ActualRows = totalRows;
            node.ActualExecutions = totalExecutions;
            node.ActualRowsRead = totalRowsRead;
            node.HasActualRowsRead = hasRowsRead;
            node.RecordedReads = recordedReads;
            node.ActualRebinds = totalRebinds;
            node.ActualRewinds = totalRewinds;
            node.ActualElapsedMs = sawWorkerThread ? maxWorkerElapsed : maxElapsed;
            node.ActualCPUMs = totalCpu;
            node.ActualLogicalReads = totalLogicalReads;
            node.ActualPhysicalReads = totalPhysicalReads;
            node.ActualScans = totalScans;
            node.ActualReadAheads = totalReadAheads;
            node.ActualLobLogicalReads = totalLobLogicalReads;
            node.ActualLobPhysicalReads = totalLobPhysicalReads;
            node.ActualLobReadAheads = totalLobReadAheads;
            node.ActualExecutionMode = actualExecMode;
            node.ActualJoinType = actualJoinType;
            node.ActualSegmentReads = totalSegmentReads;
            node.ActualSegmentSkips = totalSegmentSkips;
            node.UdfCpuTimeMs = totalUdfCpu;
            node.UdfElapsedTimeMs = maxUdfElapsed;
            node.InputMemoryGrantKB = totalInputMemoryGrant;
            node.OutputMemoryGrantKB = totalOutputMemoryGrant;
            node.UsedMemoryGrantKB = totalUsedMemoryGrant;

            // Store per-thread data for parallel skew analysis
            foreach (var thread in runtimeEl.Elements(Ns + "RunTimeCountersPerThread"))
            {
                node.PerThreadStats.Add(new PerThreadRuntimeInfo
                {
                    ThreadId = (int)ParseDouble(thread.Attribute("Thread")?.Value),
                    ActualRows = ParseLong(thread.Attribute("ActualRows")?.Value),
                    ActualExecutions = ParseLong(thread.Attribute("ActualExecutions")?.Value),
                    ActualElapsedMs = ParseLong(thread.Attribute("ActualElapsedms")?.Value),
                    ActualCPUMs = ParseLong(thread.Attribute("ActualCPUms")?.Value),
                    ActualRowsRead = ParseLong(thread.Attribute("ActualRowsRead")?.Value),
                    ActualLogicalReads = ParseLong(thread.Attribute("ActualLogicalReads")?.Value),
                    ActualPhysicalReads = ParseLong(thread.Attribute("ActualPhysicalReads")?.Value),
                    ActualScans = ParseLong(thread.Attribute("ActualScans")?.Value),
                    ActualReadAheads = ParseLong(thread.Attribute("ActualReadAheads")?.Value),
                    FirstActiveTime = ParseLong(thread.Attribute("FirstActiveTime")?.Value),
                    LastActiveTime = ParseLong(thread.Attribute("LastActiveTime")?.Value),
                    OpenTime = ParseLong(thread.Attribute("OpenTime")?.Value),
                    FirstRowTime = ParseLong(thread.Attribute("FirstRowTime")?.Value),
                    LastRowTime = ParseLong(thread.Attribute("LastRowTime")?.Value),
                    CloseTime = ParseLong(thread.Attribute("CloseTime")?.Value),
                    InputMemoryGrant = ParseLong(thread.Attribute("InputMemoryGrant")?.Value),
                    OutputMemoryGrant = ParseLong(thread.Attribute("OutputMemoryGrant")?.Value),
                    UsedMemoryGrant = ParseLong(thread.Attribute("UsedMemoryGrant")?.Value),
                    Batches = ParseLong(thread.Attribute("Batches")?.Value),
                    ActualEndOfScans = ParseLong(thread.Attribute("ActualEndOfScans")?.Value),
                    ActualLocallyAggregatedRows = ParseLong(thread.Attribute("ActualLocallyAggregatedRows")?.Value),
                    IsInterleavedExecuted = thread.Attribute("IsInterleavedExecuted")?.Value is "true" or "1",
                    RowRequalifications = ParseLong(thread.Attribute("RowRequalifications")?.Value)
                });
            }
        }
    }

    /// <summary>
    /// The CREATE INDEX that would replace an Eager Index Spool, or null when there is none to write.
    /// Equality columns come before range columns and each column is listed once: a range seek names
    /// its column in both StartRange and EndRange, and SQL Server refuses a repeated key column.
    /// </summary>
    private static string? SuggestSpoolIndex(XElement relOpEl, XElement spoolEl)
    {
        var seek = spoolEl.Element(Ns + "SeekPredicateNew") ?? spoolEl.Element(Ns + "SeekPredicate");
        if (seek == null) return null;

        if (SpoolBaseTable(spoolEl) is not { } table) return null;

        // Expr1003 and another table's column are not columns of the table the index is on.
        bool IsTableColumn(XElement colRef)
        {
            var read = TableIdentity(colRef);
            return read.Table == table.Table && read.Alias == table.Alias
                && !string.IsNullOrEmpty(colRef.Attribute("Column")?.Value);
        }

        var seekColumns = ScopedDescendants(seek, Ns + "RangeColumns")
            .OrderBy(rc => rc.Parent?.Name == Ns + "Prefix" ? 0 : 1)
            .Elements(Ns + "ColumnReference")
            .ToList();
        if (seekColumns.Count == 0 || !seekColumns.All(IsTableColumn)) return null;

        var keyColumns = seekColumns.Select(c => c.Attribute("Column")!.Value).Distinct().ToList();
        var includeColumns = (relOpEl.Element(Ns + "OutputList")?.Elements(Ns + "ColumnReference")
                ?? Enumerable.Empty<XElement>())
            .Where(IsTableColumn)
            .Select(c => c.Attribute("Column")!.Value)
            .Except(keyColumns)
            .ToList();

        // An identifier holds 128 characters.
        var indexName = TextCut.Head(string.Join("_", keyColumns), 128);

        var target = IndexTarget(table.Database, table.Schema, table.Table);
        var sql = $"CREATE INDEX {BracketName(indexName)} ON {target} ({string.Join(", ", keyColumns.Select(BracketName))})";
        if (includeColumns.Count > 0)
            sql += $" INCLUDE ({string.Join(", ", includeColumns.Select(BracketName))})";
        return sql + ";";
    }

    /// <summary>
    /// The one table a spool's input reads, or null when the input is not one table that can take an
    /// index: a join, a table function, a remote query, another spool, a table variable or a system table.
    /// </summary>
    private static (string Database, string Schema, string Table, string Alias)? SpoolBaseTable(XElement spoolEl)
    {
        (string Database, string Schema, string Table, string Alias)? found = null;

        foreach (var relOp in spoolEl.Descendants(Ns + "RelOp"))
        {
            var op = GetOperatorElement(relOp);
            if (op?.Name == Ns + "TableScan" || op?.Name == Ns + "IndexScan")
            {
                var objEl = op.Element(Ns + "Object");
                if (objEl == null) return null;

                // A key lookup reads the same table reference as its seek, so it counts once.
                var read = TableIdentity(objEl);
                if (found != null && found != read) return null;
                found = read;
            }
            else if (op?.Name != Ns + "ConstantScan" && !relOp.Descendants(Ns + "RelOp").Any())
            {
                return null;
            }
        }

        // A table variable has no schema. A table in one can have a name that starts with @.
        if (found is not { } table || table.Table.Length == 0 || table.Schema == "sys"
            || (table.Schema.Length == 0 && table.Table.StartsWith('@')))
            return null;

        return table;
    }

    private static XElement? GetOperatorElement(XElement relOpEl)
    {
        foreach (var child in relOpEl.Elements())
        {
            var name = child.Name.LocalName;
            if (name != "OutputList" && name != "RunTimeInformation" && name != "Warnings"
                && name != "MemoryFractions" && name != "RunTimePartitionSummary"
                && name != "MemoryGrant" && name != "InternalInfo")
            {
                return child;
            }
        }
        return null;
    }

    private static IEnumerable<XElement> FindChildRelOps(XElement relOpEl)
    {
        var operatorEl = GetOperatorElement(relOpEl);
        if (operatorEl == null) yield break;

        foreach (var child in operatorEl.Elements(Ns + "RelOp"))
            yield return child;

        foreach (var child in operatorEl.Elements())
        {
            if (child.Name.LocalName == "RelOp") continue;
            foreach (var nestedRelOp in child.Elements(Ns + "RelOp"))
                yield return nestedRelOp;
        }
    }
}
