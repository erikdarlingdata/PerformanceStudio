using System;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The unit of the showplan's memory grant wait figures. MemoryGrantInfo's GrantWaitTime is in
/// MILLISECONDS; the statement's Warnings/Wait WaitTime (WaitType "Memory Grant") is in SECONDS.
/// The capture below is an actual plan from SQL Server 2022 (16.0.4255) for a query that waited about
/// 26 seconds for its grant (a small Resource Governor pool and several copies of one sort running
/// together), cut to the statement, its grant, its two wait records and its time stats. It carries
/// no object names but system views. A 26 second wait beside a 3.7 second statement elapsed time cannot
/// be a 26,003 second wait, and the schema's note on the attribute reads as seconds: this test is
/// the guard against reading the attribute from that note.
/// </summary>
public class MemoryGrantWaitUnitTests
{
    private const string CapturedPlan = """
<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4255.1">
  <BatchSequence>
    <Batch>
      <Statements>
        <StmtSimple StatementText="SELECT COUNT_BIG(*)&#13;&#10;FROM&#13;&#10;(&#13;&#10;    SELECT TOP (3000000)&#13;&#10;        t.x,&#13;&#10;        t.y,&#13;&#10;        t.z&#13;&#10;    FROM&#13;&#10;    (&#13;&#10;        SELECT TOP (3000000)&#13;&#10;            x = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),&#13;&#10;            y = CHECKSUM(NEWID()),&#13;&#10;            z = REPLICATE('a', 100)&#13;&#10;        FROM sys.all_columns AS a&#13;&#10;        CROSS JOIN sys.all_columns AS b&#13;&#10;    ) AS t&#13;&#10;    ORDER BY t.y&#13;&#10;) AS u&#13;&#10;OPTION (MAXDOP 1)" StatementId="1" StatementCompId="3" StatementType="SELECT" StatementSqlHandle="0x09000856DE26DEE46488C9B9B18C92EFBD060000000000000000000000000000000000000000000000000000" DatabaseContextSettingsId="1" ParentObjectId="0" StatementParameterizationType="0" RetrievedFromCache="true" StatementSubTreeCost="265.235" StatementEstRows="1" SecurityPolicyApplied="false" StatementOptmLevel="FULL" QueryHash="0x95B9EEC0D30519FB" QueryPlanHash="0x7BC80281FEF4010C" CardinalityEstimationModelVersion="160">
          <StatementSetOptions QUOTED_IDENTIFIER="true" ARITHABORT="false" CONCAT_NULL_YIELDS_NULL="true" ANSI_NULLS="true" ANSI_PADDING="true" ANSI_WARNINGS="true" NUMERIC_ROUNDABORT="false" />
          <QueryPlan DegreeOfParallelism="0" MemoryGrant="512" NonParallelPlanReason="MaxDOPSetToOne" CachedPlanSize="200" CompileTime="33" CompileCPU="26" CompileMemory="4600">
            <Warnings>
              <Wait WaitType="Memory Grant" WaitTime="26" />
            </Warnings>
            <MemoryGrantInfo SerialRequiredMemory="512" SerialDesiredMemory="190912" RequiredMemory="512" DesiredMemory="190912" RequestedMemory="64600" GrantWaitTime="26003" MaxQueryMemory="64480" GrantedMemory="512" MaxUsedMemory="512" LastRequestedMemory="64600" IsMemoryGrantFeedbackAdjusted="No: Accurate Grant" />
            <WaitStats>
              <Wait WaitType="IO_COMPLETION" WaitTimeMs="328" WaitCount="2074" />
              <Wait WaitType="SOS_SCHEDULER_YIELD" WaitTimeMs="3" WaitCount="439" />
              <Wait WaitType="MEMORY_ALLOCATION_EXT" WaitTimeMs="2" WaitCount="701" />
            </WaitStats>
            <QueryTimeStats ElapsedTime="3687" CpuTime="3387" />
            <RelOp NodeId="0" PhysicalOp="Stream Aggregate" LogicalOp="Aggregate" EstimateRows="1" EstimateIO="0" EstimateCPU="1.6332" AvgRowSize="15" EstimatedTotalSubtreeCost="265.235" Parallel="0" EstimateRebinds="0" EstimateRewinds="0" EstimatedExecutionMode="Row">
              <OutputList />
              <RunTimeInformation>
                <RunTimeCountersPerThread Thread="0" ActualRows="1" Batches="0" ActualElapsedms="3687" ActualCPUms="3387" ActualEndOfScans="1" ActualExecutions="1" ActualExecutionMode="Row" />
              </RunTimeInformation>
              <StreamAggregate />
            </RelOp>
          </QueryPlan>
        </StmtSimple>
      </Statements>
    </Batch>
  </BatchSequence>
</ShowPlanXML>
""";

    [Fact]
    public void GrantWaitTime_IsReadAsMilliseconds()
    {
        var plan = ShowPlanParser.Parse(CapturedPlan);
        var stmt = PlanTestHelper.FirstStatement(plan);

        Assert.Equal(26_003, stmt.MemoryGrant!.GrantWaitTimeMs);
    }

    [Fact]
    public void WaitWarning_ReadsWaitTimeAsSeconds()
    {
        var plan = ShowPlanParser.Parse(CapturedPlan);
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Wait"));

        Assert.Equal("Memory Grant: 26s", warning.Message);
    }

    [Fact]
    public void GrantWaitAndWaitWarning_AgreeToWithinASecond()
    {
        var plan = ShowPlanParser.Parse(CapturedPlan);
        var stmt = PlanTestHelper.FirstStatement(plan);
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Wait"));

        var warningSeconds = double.Parse(
            warning.Message.Split(' ')[^1].TrimEnd('s'), System.Globalization.CultureInfo.InvariantCulture);

        Assert.InRange(Math.Abs(stmt.MemoryGrant!.GrantWaitTimeMs / 1000.0 - warningSeconds), 0, 1);
    }

    [Fact]
    public void GrantWaitWarning_ReadsTheWaitInMilliseconds()
    {
        var plan = ShowPlanParser.Parse(CapturedPlan);
        PlanAnalyzer.Analyze(plan);
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Memory Grant Wait"));

        Assert.Contains("26,003ms", warning.Message);
        Assert.Equal(PlanWarningSeverity.Critical, warning.Severity);
    }

    /// <summary>
    /// The statement's ElapsedTime (3,687 ms) excludes the 26,003 ms grant wait: the user waited
    /// 29,690 ms, and the wait was 87.6% of it. Over elapsed alone this scored a pinned 100.
    /// </summary>
    [Fact]
    public void GrantWaitWarning_ScoresTheWaitAgainstElapsedPlusWait()
    {
        var plan = ShowPlanParser.Parse(CapturedPlan);
        PlanAnalyzer.Analyze(plan);
        BenefitScorer.Score(plan);
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Memory Grant Wait"));

        Assert.Equal(87.6, warning.MaxBenefitPercent);
    }
}
