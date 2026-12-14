using System.Linq;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What counts as an actual plan, and what the comparison does when one side is not.
///
/// <para>The fixture <c>forced_parameterization_plan.sqlplan</c> has RunTimeInformation on its
/// operators and no QueryTimeStats, which is what a plan from before SQL Server 2016 and a
/// last-actual plan look like. Keying the "actual plan" flag on QueryTimeStats alone called it an
/// estimated plan, and the comparison then treated its real reads as a zero against the estimated
/// side.</para>
/// </summary>
public class ActualPlanDetectionTests
{
    private const string ActualWithoutQueryTime = "forced_parameterization_plan.sqlplan";
    private const string Estimated = "exec_stored_procedure_plan.sqlplan";

    [Fact]
    public void OperatorRuntimeInformationAloneMakesAnActualPlan()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(ActualWithoutQueryTime);
        var statements = PlanStatements.EnumerateAll(plan).ToList();

        Assert.All(statements, statement => Assert.Null(statement.QueryTimeStats));
        Assert.True(PlanStatements.HasActualStats(statements));
        Assert.True(ResultMapper.Map(plan, ActualWithoutQueryTime).Summary.HasActualStats);
    }

    [Fact]
    public void AnEstimatedPlanIsNotAnActualPlan()
    {
        var plan = PlanTestHelper.LoadAndAnalyze(Estimated);

        Assert.False(PlanStatements.HasActualStats(PlanStatements.EnumerateAll(plan)));
        Assert.False(ResultMapper.Map(plan, Estimated).Summary.HasActualStats);
    }

    [Fact]
    public void AnOperatorThatRanAndReadZeroRowsStillMakesAnActualPlan()
    {
        // Presence, not a value above zero.
        var plan = PlanTestHelper.LoadAndAnalyze(Estimated);
        var root = PlanStatements.EnumerateAll(plan).First(s => s.RootNode != null).RootNode!;
        root.HasActualStats = true;
        root.ActualRows = 0;
        root.ActualExecutions = 0;

        Assert.True(PlanStatements.HasActualStats(PlanStatements.EnumerateAll(plan)));
    }

    [Fact]
    public void ComparingAnEstimatedPlanWithAnActualOneWithoutQueryTimeSaysSoAndClaimsNoReadsChange()
    {
        var estimated = ResultMapper.Map(PlanTestHelper.LoadAndAnalyze(Estimated), Estimated);
        var actual = ResultMapper.Map(PlanTestHelper.LoadAndAnalyze(ActualWithoutQueryTime), ActualWithoutQueryTime);

        var result = ComparisonFormatter.Build(estimated, actual, "estimated", "actual");

        Assert.Equal(
            "Note: Plan A is an estimated plan. Runtime metrics only available for the actual plan.",
            result.EstimatedPlanNote);

        var reads = result.Statements
            .Where(statement => statement.Presence == StatementPresence.Both)
            .SelectMany(statement => statement.Metrics)
            .Single(metric => metric.Label == "Logical reads");

        Assert.Equal("N/A", reads.DisplayA);
        Assert.Null(reads.DeltaLabel);
        Assert.Equal(ComparisonDirection.Neutral, reads.Direction);
    }
}
