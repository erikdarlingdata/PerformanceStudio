namespace PlanViewer.Core.Models;

/// <summary>
/// Specifies how Query Store grid results are grouped.
/// </summary>
public enum QueryStoreGroupBy
{
    /// <summary>No grouping: one row per query, its top plan by the chosen order. A query id or plan id filter lifts that and shows every plan of the queries or plans it names.</summary>
    None,
    /// <summary>Group by query_hash → plan_hash → query_id/plan_id.</summary>
    QueryHash,
    /// <summary>Group by module → query_hash → query_id/plan_id.</summary>
    Module,
}

/// <summary>
/// A row returned by the grouped query. Contains raw totals for app-side aggregation.
/// Used as the leaf or intermediate row in the hierarchy; parent-level aggregation
/// (SUM totals, recomputed averages) is done on the application side.
/// </summary>
public class QueryStoreGroupedPlanRow
{
    // Grouping keys
    public string ModuleName { get; set; } = "";
    public string QueryHash { get; set; } = "";
    public string QueryPlanHash { get; set; } = "";
    public long QueryId { get; set; }
    public long PlanId { get; set; }
    public string QueryText { get; set; } = "";
    public string PlanXml { get; set; } = "";

    // Raw totals (aggregated across intervals for this plan_id / plan_hash level)
    public long CountExecutions { get; set; }
    public long TotalCpuTimeUs { get; set; }
    public long TotalDurationUs { get; set; }
    public long TotalLogicalIoReads { get; set; }
    public long TotalLogicalIoWrites { get; set; }
    public long TotalPhysicalIoReads { get; set; }
    public long TotalMemoryGrantPages { get; set; }
    public DateTime LastExecutedUtc { get; set; }

    /// <summary>
    /// Indicates whether this row is the "top" (true) or "bottom" (false) representative
    /// for a query_hash/plan_hash pair. Only meaningful for leaf-level (QueryId/PlanId) rows.
    /// </summary>
    public bool IsTopRepresentative { get; set; }
    public string ExecutionTypeDesc { get; set; } = "";

    /// <summary>
    /// On an intermediate row, how many children its group has on the server. Only the top 5 are sent.
    /// </summary>
    public long GroupChildCount { get; set; }

    /// <summary>
    /// On an intermediate row, how many plans are behind it. Only the top and the bottom one are sent
    /// as leaf rows.
    /// </summary>
    public long PlanCount { get; set; }

    /// <summary>
    /// On a query hash's group row, how many modules its totals cover. Null when the server did not say.
    /// </summary>
    public int? ModuleCount { get; set; }

    /// <summary>On a query hash's group row, whether its totals also cover queries in no module.</summary>
    public bool CoversAdHoc { get; set; }
}

/// <summary>
/// One plan behind a shown group, with the keys of the group row and of the child row that count it
/// in their totals.
/// </summary>
public record QueryStoreGroupedPlanKey(
    string ModuleName, string QueryHash, string QueryPlanHash, long PlanId);

/// <summary>
/// Complete result of a grouped fetch. Contains group-level totals, intermediate-level rows
/// (per plan_hash or query_hash) and leaf-level rows (per query_id/plan_id).
/// </summary>
public class QueryStoreGroupedResult
{
    /// <summary>
    /// Every plan behind the totals of the shown groups, their children included. A group's wait
    /// profile is taken over these, as its totals are.
    /// </summary>
    public List<QueryStoreGroupedPlanKey> PlanKeys { get; set; } = new();

    /// <summary>
    /// Group rows: one per query_hash or module, with the totals of every plan of the group that
    /// passed the filters. <see cref="IntermediateRows"/> holds the top 5 children only, so a
    /// group's totals cannot be summed from them.
    /// </summary>
    public List<QueryStoreGroupedPlanRow> GroupRows { get; set; } = new();

    /// <summary>
    /// Intermediate rows: one per (query_hash, plan_hash) or (module, query_hash).
    /// These carry the aggregated metrics for that group.
    /// </summary>
    public List<QueryStoreGroupedPlanRow> IntermediateRows { get; set; } = new();

    /// <summary>
    /// Leaf rows: top and bottom query_id/plan_id representatives per group.
    /// </summary>
    public List<QueryStoreGroupedPlanRow> LeafRows { get; set; } = new();
}
