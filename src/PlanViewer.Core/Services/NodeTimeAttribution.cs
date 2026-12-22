using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// A plan operator's "own" (self) CPU and elapsed time, for the desktop and web plan viewers.
/// </summary>
/// <remarks>
/// The walk is the analysis pipeline's (<see cref="PlanAnalyzer"/>.GetOperatorOwnElapsedMs and
/// GetOperatorOwnCpuMs). The canvas once had its own, which did not look below an exchange past the
/// exchange's direct children, and charged the parent with that work (#811).
/// </remarks>
public static class NodeTimeAttribution
{
    /// <summary>Own CPU time, summed across threads.</summary>
    public static long GetOwnCpuMs(PlanNode node) => PlanAnalyzer.GetOperatorOwnCpuMs(node);

    /// <summary>Own elapsed time.</summary>
    public static long GetOwnElapsedMs(PlanNode node) => PlanAnalyzer.GetOperatorOwnElapsedMs(node);

    /// <summary>
    /// True for parallelism exchange operators (Gather/Distribute/Repartition Streams),
    /// whose coordinator-thread timings don't reflect the operator's own work.
    /// </summary>
    public static bool IsExchangeOperator(PlanNode node) =>
        node.PhysicalOp == "Parallelism"
        || node.LogicalOp is "Gather Streams" or "Distribute Streams" or "Repartition Streams";
}
