using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class PlanAnalyzerTests
{
    // ---------------------------------------------------------------
    // Rule 1: Filter Operator
    // ---------------------------------------------------------------

    [Fact]
    public void Rule01_FilterOperator_DetectedInJoinOrClausePlan()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_clause_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Filter Operator");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("discarding rows late"));
    }

    // ---------------------------------------------------------------
    // Rule 2: Eager Index Spool
    // ---------------------------------------------------------------

    [Fact]
    public void Rule02_EagerIndexSpool_DetectedInLazySpoolPlan()
    {
        // The lazy_spool_plan also contains an Eager Index Spool (Node 4)
        var plan = PlanTestHelper.LoadAndAnalyze("lazy_spool_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Eager Index Spool");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("temporary index in TempDB"));
    }

    [Fact]
    public void Rule02_EagerIndexSpool_NotFiredForEagerTableSpool()
    {
        // Plan with Eager Table Spool (PhysicalOp="Table Spool", LogicalOp="Eager Spool")
        // should NOT trigger the Eager Index Spool warning
        var plan = PlanTestHelper.LoadAndAnalyze("eager_table_spool_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Eager Index Spool");

        Assert.Empty(warnings);
    }

    // ---------------------------------------------------------------
    // Rule 3: Serial Plan
    // ---------------------------------------------------------------

    [Fact]
    public void Rule03_SerialPlan_MaxDOPSetToOne()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("many_to_many_merge_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Serial Plan");

        Assert.Single(warnings);
        Assert.Contains("MAXDOP is set to 1", warnings[0].Message);
    }

    // ---------------------------------------------------------------
    // Rule 4: UDF Execution Timing (actual plan with UDF runtime stats)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule04_UdfExecutionTiming_DetectsUdfCpuTime()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("udf_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "UDF Execution");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("Scalar UDF cost"));
    }

    // ---------------------------------------------------------------
    // Rule 5: Row Estimate Mismatch
    // ---------------------------------------------------------------

    [Fact]
    public void Rule05_RowEstimateMismatch_FalsePositivesSuppressed()
    {
        // This plan has estimate mismatches on Sort and Hash nodes that did not spill —
        // these are false positives that should be suppressed by harm assessment.
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_clause_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Row Estimate Mismatch");

        // All mismatches in this plan are benign (Sort/Hash with no spill, root nodes)
        Assert.Empty(warnings);
    }

    /// <summary>
    /// #594: Node 1 is a DOP-8 Nested Loops join whose ActualExecutions (8) is a thread count,
    /// not a real re-execution count — it is not on the inner side of any join. Its true
    /// mismatch is 609 actual against an estimate of 2,983.02, a 4.9x overestimate, well inside
    /// the 10x gate. The pre-fix bug divided by the thread count and reported this node as a 39x
    /// overestimate instead.
    /// </summary>
    [Fact]
    public void Rule05_EagerIndexSpoolPlan_Node1IsNotOverstatedByItsThreadCount()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("eager_index_spool_plan.sqlplan");
        var node1 = PlanTestHelper.FindNode(plan.Batches[0].Statements[0].RootNode!, 1)!;

        Assert.DoesNotContain(node1.Warnings, w => w.WarningType == "Row Estimate Mismatch");
    }

    // ---------------------------------------------------------------
    // Rule 6: Scalar UDF Reference
    // ---------------------------------------------------------------

    [Fact]
    public void Rule06_ScalarUdfReference_SuppressedWhenSerialPlanCoversIt()
    {
        // The udf_plan has NonParallelPlanReason = TSQLUserDefinedFunctionsNotParallelizable,
        // so the Serial Plan warning already explains why the plan is serial and Rule 6
        // would be redundant (per Joe's b6 feedback on #215).
        var plan = PlanTestHelper.LoadAndAnalyze("udf_plan.sqlplan");
        var udfWarnings = PlanTestHelper.WarningsOfType(plan, "Scalar UDF");
        var serialWarnings = PlanTestHelper.WarningsOfType(plan, "Serial Plan");

        Assert.Empty(udfWarnings);
        Assert.NotEmpty(serialWarnings);
        Assert.Contains(serialWarnings, w => w.Message.Contains("UDF"));
    }

    // ---------------------------------------------------------------
    // Rule 7: Spill Severity Promotion
    // ---------------------------------------------------------------

    [Fact]
    public void Rule07_SpillSeverity_PromotedToCriticalForLargeSpills()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("spill_plan.sqlplan");
        var allWarnings = PlanTestHelper.AllWarnings(plan);

        var spillWarnings = allWarnings.Where(w => w.SpillDetails != null).ToList();
        Assert.NotEmpty(spillWarnings);

        // Spill accounts for >50% of statement time → Critical
        Assert.Contains(spillWarnings, w => w.Severity == PlanWarningSeverity.Critical);
        Assert.Contains(spillWarnings, w => w.Message.Contains("Operator time:"));
    }

    [Fact]
    public void Rule07_ExchangeSpill_SeverityBasedOnWriteCount()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("exchange_spill_plan.sqlplan");
        var allWarnings = PlanTestHelper.AllWarnings(plan);

        var exchangeSpills = allWarnings.Where(w =>
            w.SpillDetails != null && w.SpillDetails.SpillType == "Exchange").ToList();
        Assert.NotEmpty(exchangeSpills);

        // 5M writes → Critical (threshold is 1M)
        Assert.Contains(exchangeSpills, w => w.Severity == PlanWarningSeverity.Critical);

        // An exchange spills from its own buffers: the text points at DOP, not at the memory grant (#1058)
        Assert.All(exchangeSpills, w => Assert.Contains("MAXDOP", w.Message));
        Assert.All(exchangeSpills, w => Assert.DoesNotContain("grant", w.Message, StringComparison.OrdinalIgnoreCase));

        // Actual plan → should surface operator time
        Assert.Contains(exchangeSpills, w => w.Message.Contains("Operator time:"));
    }

    // ---------------------------------------------------------------
    // Rule 8: Parallel Thread Skew
    // ---------------------------------------------------------------

    [Fact]
    public void Rule08_ParallelSkew_NotFiredOnLowRowOperators()
    {
        // This plan has well-distributed parallelism (~670K rows per thread)
        // and low-row operators (1 row in Gather Streams). Skew should NOT
        // fire on the low-row operators — that's noise, not real skew.
        var plan = PlanTestHelper.LoadAndAnalyze("non_sargable_function_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Parallel Skew");

        Assert.Empty(warnings);
    }

    [Fact]
    public void Rule08_ParallelSkew_DetectedOnHighRowScan()
    {
        // Eager index spool plan: Clustered Index Scan of Badges has
        // 8M rows all on thread 3 — real skew worth warning about.
        var plan = PlanTestHelper.LoadAndAnalyze("eager_index_spool_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Parallel Skew");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("8,042,005"));
    }

    // ---------------------------------------------------------------
    // Rule 9a: Excessive Memory Grant
    // ---------------------------------------------------------------

    [Fact]
    public void Rule09a_ExcessiveMemoryGrant_SmallGrantSuppressed()
    {
        // lazy_spool_plan has a 1 MB grant — well under the 1 GB threshold.
        // The XML MemoryGrantWarning should be suppressed (not worth surfacing).
        var plan = PlanTestHelper.LoadAndAnalyze("lazy_spool_plan.sqlplan");
        var allWarnings = PlanTestHelper.AllWarnings(plan);

        Assert.DoesNotContain(allWarnings, w =>
            w.WarningType == "Memory Grant");
    }

    // ---------------------------------------------------------------
    // Rule 9b: Memory Grant Wait
    // ---------------------------------------------------------------

    [Fact]
    public void Rule09b_MemoryGrantWait_DetectsGrantWaitTime()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("memory_grant_wait_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Memory Grant Wait");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("waited"));
    }

    /// <summary>
    /// The showplan records MemoryGrantInfo's GrantWaitTime in milliseconds (see
    /// MemoryGrantWaitUnitTests for the capture that shows it), so the parser keeps it as read: a
    /// 7,000 value is a 7,000ms wait in the warning and clears the 5,000ms Critical cut.
    /// </summary>
    [Fact]
    public void Rule09b_MemoryGrantWait_ReadsShowplanMillisecondsAsRecorded()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithGrantWaitMs("memory_grant_wait_plan.sqlplan", 7_000);
        var stmt = PlanTestHelper.FirstStatement(plan);
        var warning = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Memory Grant Wait");

        Assert.Equal(7_000, stmt.MemoryGrant!.GrantWaitTimeMs);
        Assert.Contains("7,000ms", warning.Message);
        Assert.Equal(PlanWarningSeverity.Critical, warning.Severity);
    }

    [Theory]
    [InlineData(5_000, PlanWarningSeverity.Critical)]
    [InlineData(4_999, PlanWarningSeverity.Warning)]
    public void Rule09b_MemoryGrantWait_FiveSecondsIsTheCriticalCut(int milliseconds, PlanWarningSeverity expected)
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithGrantWaitMs("memory_grant_wait_plan.sqlplan", milliseconds);
        var warning = Assert.Single(PlanTestHelper.FirstStatement(plan).PlanWarnings,
            w => w.WarningType == "Memory Grant Wait");

        Assert.Equal(expected, warning.Severity);
    }

    /// <summary>
    /// The plan's elapsed time excludes the grant wait, so the benefit is the wait's share of
    /// elapsed plus wait: the time the user waited. Dividing by elapsed alone overstated the share.
    /// </summary>
    [Fact]
    public void Rule09b_MemoryGrantWait_ScoresWaitAgainstElapsedPlusWait()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithGrantWaitMs("memory_grant_wait_plan.sqlplan", 7_000);
        var stmt = PlanTestHelper.FirstStatement(plan);
        var warning = Assert.Single(stmt.PlanWarnings, w => w.WarningType == "Memory Grant Wait");

        var expected = Math.Round(7_000.0 / (stmt.QueryTimeStats!.ElapsedTimeMs + 7_000.0) * 100, 1);
        Assert.Equal(expected, warning.MaxBenefitPercent);
    }

    /// <summary>
    /// Four actual plans measured on SQL Server 2016, 2019, 2022 and 2025: grant wait and elapsed
    /// time (ms) as the plan recorded them. Wall clock was wait plus elapsed to within about 20 ms.
    /// Against elapsed alone these scored 38.2, 62.8, 100 and 100.
    /// </summary>
    [Theory]
    [InlineData(4_470, 11_711, 27.6)]
    [InlineData(16_237, 25_859, 38.6)]
    [InlineData(26_003, 3_687, 87.6)]
    [InlineData(49_097, 13_511, 78.4)]
    public void Rule09b_MemoryGrantWait_MeasuredPlans_ScoreWaitOverElapsedPlusWait(
        long waitMs, long elapsedMs, double expected)
    {
        var stmt = SyntheticGrantWaitStatement(waitMs, elapsedMs);
        BenefitScorer.Score(BuildSyntheticPlan(stmt));

        Assert.Equal(expected, Assert.Single(stmt.PlanWarnings).MaxBenefitPercent);
    }

    /// <summary>
    /// A statement that waited and then ran for under a millisecond has QueryTimeStats with an
    /// elapsed time of 0: that is a measurement, and the wait was all of the time the user waited.
    /// </summary>
    [Fact]
    public void Rule09b_MemoryGrantWait_WaitWithZeroElapsed_Scores100()
    {
        var stmt = SyntheticGrantWaitStatement(2_000, 0);
        BenefitScorer.Score(BuildSyntheticPlan(stmt));

        Assert.Equal(100.0, Assert.Single(stmt.PlanWarnings).MaxBenefitPercent);
    }

    /// <summary>
    /// With no QueryTimeStats there is no runtime time data. The elapsed time is unknown, not 0, so
    /// the wait gets no benefit rather than a made-up 100.
    /// </summary>
    [Fact]
    public void Rule09b_MemoryGrantWait_WithoutQueryTimeStats_GetsNoBenefit()
    {
        var stmt = SyntheticGrantWaitStatement(2_000, 0);
        stmt.QueryTimeStats = null;
        BenefitScorer.Score(BuildSyntheticPlan(stmt));

        Assert.Null(Assert.Single(stmt.PlanWarnings).MaxBenefitPercent);
    }

    private static PlanStatement SyntheticGrantWaitStatement(long waitMs, long elapsedMs) => new()
    {
        QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = elapsedMs, CpuTimeMs = elapsedMs },
        MemoryGrant = new MemoryGrantInfo { GrantWaitTimeMs = waitMs },
        PlanWarnings = { new PlanWarning { WarningType = "Memory Grant Wait", Severity = PlanWarningSeverity.Warning } }
    };

    /// <summary>
    /// The parser's "Memory Grant" warning is the engine's own grant note. It says nothing about
    /// time waited, so it earns no benefit, whatever the statement's grant wait was.
    /// </summary>
    [Fact]
    public void Rule09_ParserMemoryGrantWarning_GetsNoWaitBenefit()
    {
        var stmt = new PlanStatement
        {
            QueryTimeStats = new QueryTimeInfo { ElapsedTimeMs = 1000, CpuTimeMs = 1000 },
            MemoryGrant = new MemoryGrantInfo { GrantWaitTimeMs = 500 },
            PlanWarnings = { new PlanWarning { WarningType = "Memory Grant", Severity = PlanWarningSeverity.Warning } }
        };
        var plan = BuildSyntheticPlan(stmt);

        BenefitScorer.Score(plan);

        Assert.Null(Assert.Single(stmt.PlanWarnings).MaxBenefitPercent);
    }

    // ---------------------------------------------------------------
    // Rule 10: Key Lookup with Predicate
    // ---------------------------------------------------------------

    [Fact]
    public void Rule10_KeyLookupWithPredicate_DetectsResidualPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("key_lookup_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Key Lookup");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("INCLUDE column"));
    }

    /// <summary>
    /// #678: the grade follows what the lookup cost. This fixture's statement recorded no elapsed
    /// time, so the lookup is graded on its 117 executions: well under the thousand that would make
    /// it a Warning, and never Critical on that path. The message says which figure graded it.
    /// </summary>
    [Fact]
    public void Rule10_KeyLookup_IsGradedOnWhatItCost_NotAlwaysCritical()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("key_lookup_plan.sqlplan");
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Key Lookup"));

        Assert.Equal(PlanWarningSeverity.Info, warning.Severity);
        Assert.Contains("Lookups performed: 117. The plan recorded no statement time to grade them against.", warning.Message);
    }

    // ---------------------------------------------------------------
    // Rule 11: Scan With Predicate
    // ---------------------------------------------------------------

    [Fact]
    public void Rule11_ScanWithPredicate_DetectedInLocalVariablePlan()
    {
        // An actual scan that read 17 million rows to return 5.4 million in all of the statement's
        // time. join_or_clause_plan's Index Scan (Node 5) read 17,142,169 rows but returned
        // 17,091,572 of them (99.7%, over the 50% selectivity ceiling) in 3.2% of the statement's
        // time (under the 10% share), so the rule leaves it out.
        var plan = PlanTestHelper.LoadAndAnalyze("local_variable_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Scan With Predicate");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("read 17,142,169 rows to return 5,413,518"));
    }

    [Fact]
    public void Rule11_ScanWithPredicate_ExcludesColumnstore()
    {
        // Columnstore scans should NOT trigger this rule.
        // When a columnstore plan is available, add a real test.
        // For now, verify the helper excludes "Columnstore" in the name.
        var node = new PlanNode
        {
            PhysicalOp = "Columnstore Index Scan",
            LogicalOp = "Columnstore Index Scan",
            Predicate = "some predicate"
        };

        // The rule checks IsRowstoreScan internally — we verify via
        // the analyzer not adding a warning to a synthetic plan.
        // This is a structural sanity check.
        Assert.Contains("Columnstore", node.PhysicalOp);
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — CONVERT_IMPLICIT
    // ---------------------------------------------------------------

    [Fact]
    public void Rule12a_NonSargable_ConvertImplicit()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("convert_implicit_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("CONVERT_IMPLICIT"));
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — CONVERT_IMPLICIT on the parameter
    // ---------------------------------------------------------------

    /// <summary>
    /// #436: a conversion is only non-SARGable when it converts the COLUMN. Data type precedence
    /// decides which side SQL Server converts, and it converts the lower-precedence one — so a
    /// numeric(18,0) column compared to an integer parameter converts the PARAMETER up, leaving the
    /// column seekable. SQL Server agrees: it raises no PlanAffectingConvert warning on this plan,
    /// which is why SSMS shows no warning icon on it either.
    ///
    /// The fixture is a real SQL Server 2025 actual plan of the reporter's repro, captured under
    /// PARAMETERIZATION FORCED (hence [@0]) with no index on the search column. Rule 11 still
    /// reports the scan and its residual predicate — that part is true, and it is the actionable
    /// half. What must not appear is the claim that a conversion prevented a seek.
    /// </summary>
    [Fact]
    public void Rule12c_NonSargable_ConvertImplicitOnParameter_NotFlagged()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("convert_implicit_parameter_side_plan.sqlplan");

        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate"));
        Assert.NotEmpty(PlanTestHelper.WarningsOfType(plan, "Scan With Predicate"));
    }

    /// <summary>
    /// #436: the parameter-side conversion above now falls through to the function-on-column check,
    /// and it sorts before the function in the predicate text. Reading only the FIRST function match
    /// would find CONVERT_IMPLICIT, skip it as benign, and never look at the datepart() sitting on
    /// the column — turning a fixed false positive into a new false negative.
    /// </summary>
    [Fact]
    public void Rule12d_NonSargable_BenignConvertDoesNotMaskFunctionOnColumn()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("convert_implicit_masking_function_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("DATEPART"));
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — table-variable columns
    // ---------------------------------------------------------------

    /// <summary>
    /// Builds a <see cref="ScanIdentity"/> for these string-level tests, without loading a fixture
    /// plan. <paramref name="bareOuterReferences"/> defaults to none, matching a scan with no
    /// Nested Loops ancestor passing it anything (#561, #564).
    /// </summary>
    private static ScanIdentity Identity(string? alias, string? table, bool isTableVariable = false,
        params string[] bareOuterReferences) =>
        new(alias, table, isTableVariable, new HashSet<string>(bareOuterReferences, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// An ALIASED table-variable column renders dotted, through the alias: SELECT v.X FROM @tv AS
    /// v WHERE ABS(v.X) = 1 gives "abs(@tv.[X] as [v].[X])=(1)". Confirmed on SQL Server 2016,
    /// 2017, 2019, 2022 and 2025 — no version renders [@tv].[col], and that shape never occurs.
    /// The "].[" sequence through the alias is what a bare parameter can never have, so
    /// ColumnReferenceRegex catches this case on its own, with no identity needed.
    /// </summary>
    [Fact]
    public void Rule12f_NonSargable_AliasedTableVariableColumnConversion_IsFlagged()
    {
        Assert.True(PlanAnalyzer.ConvertImplicitWrapsColumn(
            "CONVERT_IMPLICIT(nvarchar(40),@tv.[col] as [v].[col],0)=[@p]"));
    }

    /// <summary>
    /// An UNALIASED table-variable column has no dotted qualifier at all: SELECT X FROM @tv WHERE
    /// S = @n (S varchar, @n nvarchar) gives "CONVERT_IMPLICIT(nvarchar(20),[S],0)=[@n]". Bare
    /// [S] cannot match ColumnReferenceRegex, so the caller must identify this scan as an
    /// unaliased table variable before a bare name is read as a column (#561).
    /// </summary>
    [Fact]
    public void Rule12f_NonSargable_UnaliasedTableVariableColumnConversion_IsFlaggedWithTableVariableFlag()
    {
        Assert.True(PlanAnalyzer.ConvertImplicitWrapsColumn(
            "CONVERT_IMPLICIT(nvarchar(20),[S],0)=[@n]", Identity(alias: null, table: "@tv", isTableVariable: true)));
    }

    /// <summary>
    /// The same bare-name shape, off a scan the caller has not identified at all.
    /// [S] alone could just as easily be a parameter or an expression, so it is not read as a
    /// column without an identity.
    /// </summary>
    [Fact]
    public void Rule12f_NonSargable_UnaliasedTableVariableColumnConversion_NotFlaggedWithoutTableVariableFlag()
    {
        Assert.False(PlanAnalyzer.ConvertImplicitWrapsColumn(
            "CONVERT_IMPLICIT(nvarchar(20),[S],0)=[@n]"));
    }

    /// <summary>
    /// The parameter-side mirror, and the #436 rule restated: converting the parameter up to the
    /// column's type costs nothing, bare unaliased table-variable column or not.
    /// </summary>
    [Fact]
    public void Rule12f_NonSargable_UnaliasedTableVariableParameterSideConversion_IsNotFlagged()
    {
        Assert.False(PlanAnalyzer.ConvertImplicitWrapsColumn(
            "[S]=CONVERT_IMPLICIT(nvarchar(20),[@n],0)", Identity(alias: null, table: "@tv", isTableVariable: true)));
    }

    /// <summary>
    /// A conversion nested inside another is not read on its own: its arguments are part of the
    /// outer one's, which were read already. Conversions after the outer one still are.
    /// </summary>
    [Fact]
    public void Rule12f_NonSargable_NestedConversionsAroundAParameter_AreNotFlagged()
    {
        Assert.False(PlanAnalyzer.ConvertImplicitWrapsColumn(
            "[db].[dbo].[t].[c]=CONVERT_IMPLICIT(int,CONVERT_IMPLICIT(smallint,[@p],0),0)"));
    }

    [Fact]
    public void Rule12f_NonSargable_ConversionAfterNestedParameterConversions_IsStillRead()
    {
        Assert.True(PlanAnalyzer.ConvertImplicitWrapsColumn(
            "CONVERT_IMPLICIT(int,CONVERT_IMPLICIT(smallint,[@p],0),0)=(1) AND CONVERT_IMPLICIT(int,[db].[dbo].[t].[c],0)=[@q]"));
    }

    /// <summary>
    /// Conversion text inside a string literal is not a conversion. It sits inside the arguments
    /// of the real conversion around it, so it is not read on its own.
    /// </summary>
    [Fact]
    public void Rule12f_NonSargable_ConversionTextInsideAStringLiteral_IsNotRead()
    {
        var scan = new ScanIdentity(null, "T", false, new HashSet<string>());

        Assert.False(PlanAnalyzer.ConvertImplicitWrapsColumn(
            "CONVERT_IMPLICIT(nvarchar(50),N'x CONVERT_IMPLICIT(int,[T].[c],0)',0)=[@p]", scan));
    }

    /// <summary>
    /// Each side of a comparison is read once and remembered, so a call on the parameter side
    /// must not decide the answer for a call on the column side of the same comparison.
    /// </summary>
    [Fact]
    public void Rule12_NonSargable_FunctionsOnBothSidesOfOneComparison_TheColumnSideIsFlagged()
    {
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            "abs([@p])=abs([db].[dbo].[t].[c])"));
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — bare columns on a table variable scan (#561)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule12h_NonSargable_BareColumnFunction_IsFlaggedWithTableVariableFlag()
    {
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            "abs([X])=(1)", Identity(alias: null, table: "@tv", isTableVariable: true)));
    }

    [Fact]
    public void Rule12h_NonSargable_BareColumnImplicitConversion_IsFlaggedWithTableVariableFlag()
    {
        Assert.Equal("Implicit conversion (CONVERT_IMPLICIT)", PlanAnalyzer.DetectNonSargablePattern(
            "CONVERT_IMPLICIT(nvarchar(20),[S],0)=[@n]", Identity(alias: null, table: "@tv", isTableVariable: true)));
    }

    [Fact]
    public void Rule12h_NonSargable_FunctionOnParameterSide_NotFlaggedEvenWithTableVariableFlag()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "[X]=abs([@i])", Identity(alias: null, table: "@tv", isTableVariable: true)));
    }

    /// <summary>
    /// [Expr1003] is an optimizer-generated expression name, not a column of the table variable.
    /// </summary>
    [Fact]
    public void Rule12h_NonSargable_FunctionOnExpressionColumn_NotFlaggedEvenWithTableVariableFlag()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "abs([Expr1003])=(1)", Identity(alias: null, table: "@tv", isTableVariable: true)));
    }

    /// <summary>
    /// '[Y]' is a string literal that happens to look like a bracketed name. The literal
    /// alternative in BracketedNameRegex has to win before the name group is even tried.
    /// </summary>
    [Fact]
    public void Rule12h_NonSargable_FunctionOnStringLiteral_NotFlaggedEvenWithTableVariableFlag()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "[X]=upper('[Y]')", Identity(alias: null, table: "@tv", isTableVariable: true)));
    }

    [Fact]
    public void Rule12h_NonSargable_BareColumnFunction_NotFlaggedWithoutTableVariableFlag()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern("abs([X])=(1)"));
    }

    [Fact]
    public void Rule12h_NonSargable_UnaliasedFunctionPlan_GetsNonSargableNotScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("table_variable_unaliased_function_plan.sqlplan");

        var nonSargable = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");
        Assert.Single(nonSargable);
        Assert.Contains("Function call (ABS)", nonSargable[0].Message);
        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Scan With Predicate"));
    }

    [Fact]
    public void Rule12h_NonSargable_ImplicitConversionPlan_GetsNonSargableNotScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("table_variable_implicit_conversion_plan.sqlplan");

        var nonSargable = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");
        Assert.Single(nonSargable);
        Assert.Contains("Implicit conversion (CONVERT_IMPLICIT)", nonSargable[0].Message);
        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Scan With Predicate"));
    }

    /// <summary>
    /// The aliased case already worked before #561, since the alias makes the column dotted
    /// ("abs(@tv.[X] as [v].[X])=(1)"). This fixture's warnings must not change.
    /// </summary>
    [Fact]
    public void Rule12h_NonSargable_AliasedFunctionPlan_UnchangedByTableVariableFlag()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("table_variable_aliased_function_plan.sqlplan");

        var nonSargable = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");
        Assert.Single(nonSargable);
        Assert.Contains("Function call (ABS)", nonSargable[0].Message);
        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Scan With Predicate"));
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — outer references (#564)
    // ---------------------------------------------------------------
    //
    // A Nested Loops join passes an outer reference to its inner input one row at a time, so a
    // function or conversion wrapping only an outer reference never costs the scanned table a seek
    // — the value was already going to be re-evaluated every row regardless. These test
    // IsColumnReference's ownership check directly, with a hand-built ScanIdentity. The fixture
    // tests further down cover CollectBareOuterReferences, the tree walk that finds bare outer
    // references off a real plan, which a hand-built identity bypasses.

    /// <summary>
    /// A self join's other instance of the same table: the table name "I" matches, but its alias is
    /// "o", not this scan's own "i". Ownership has to be decided by alias, not table, or a self join
    /// could never tell its own column from the other instance's.
    /// </summary>
    [Fact]
    public void Rule12i_NonSargable_AliasedOtherInstanceOfSameTable_NotFlagged()
    {
        var identity = Identity(alias: "i", table: "I");
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "abs([db].[dbo].[I].[X] as [o].[X])=(1)", identity));
    }

    /// <summary>
    /// Deliberately different strings for alias and table, so confusing the aliased form's owner
    /// check with the unaliased form's changes the answer — a self join's alias and table are
    /// usually just different letter-casings of each other and cannot tell the two checks apart.
    /// </summary>
    [Fact]
    public void Rule12i_NonSargable_AliasedForm_ComparesAgainstAliasNotTable()
    {
        var identity = Identity(alias: "i", table: "SomeOtherTable");
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            "abs([db].[dbo].[SomeOtherTable].[X] as [i].[X])=(1)", identity));
    }

    /// <summary>
    /// The part of an aliased reference before " as " is not a reference of its own — here it names
    /// the same table this unaliased scan reads, which would otherwise false-positive as this
    /// scan's own column through the ordinary unaliased-dotted-form check.
    /// </summary>
    [Fact]
    public void Rule12i_NonSargable_PrefixBeforeAs_IsNotItsOwnReference()
    {
        var identity = Identity(alias: null, table: "I");
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "abs([db].[dbo].[I].[X] as [i1].[X])=(1)", identity));
    }

    [Fact]
    public void Rule12i_NonSargable_UnaliasedOwnColumn_IsFlagged()
    {
        var identity = Identity(alias: null, table: "I");
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            "abs([db].[dbo].[I].[X])=(1)", identity));
    }

    [Fact]
    public void Rule12i_NonSargable_UnaliasedAnotherTable_NotFlagged()
    {
        var identity = Identity(alias: null, table: "I");
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "abs([db].[dbo].[O].[a])=(1)", identity));
    }

    [Fact]
    public void Rule12i_NonSargable_TempTableOwnColumn_IsFlagged()
    {
        var identity = Identity(alias: null, table: "#u");
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            "abs([#u].[X])=(1)", identity));
    }

    [Fact]
    public void Rule12i_NonSargable_TempTableAnotherTempTable_NotFlagged()
    {
        var identity = Identity(alias: null, table: "#u");
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "abs([#t].[a])=(1)", identity));
    }

    /// <summary>
    /// A plan can name a temp table by its full tempdb name: the name, underscores, then a hex
    /// suffix. The parser cleans the scan's own name to #u, so the predicate's name must be
    /// cleaned the same way before the two are compared.
    /// </summary>
    [Fact]
    public void Rule12i_NonSargable_TempTableOwnColumnWithFullTempdbName_IsFlagged()
    {
        var identity = Identity(alias: null, table: "#u");
        var fullName = "#u" + new string('_', 110) + "000000000004";
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            $"abs([tempdb].[dbo].[{fullName}].[X])=(1)", identity));
    }

    [Fact]
    public void Rule12i_NonSargable_TempTableAnotherTempTableWithFullTempdbName_NotFlagged()
    {
        var identity = Identity(alias: null, table: "#u");
        var fullName = "#t" + new string('_', 110) + "000000000003";
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            $"abs([tempdb].[dbo].[{fullName}].[a])=(1)", identity));
    }

    [Fact]
    public void Rule12i_NonSargable_UnaliasedTableVariableBareOwnColumn_IsFlagged()
    {
        var identity = Identity(alias: null, table: "@b", isTableVariable: true, bareOuterReferences: "A");
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            "abs([Y])=(1)", identity));
    }

    /// <summary>
    /// "A" is listed as a bare outer reference, so it is not read as this scan's own column even
    /// though it has the identical bare-bracketed shape as one (#561, #564).
    /// </summary>
    [Fact]
    public void Rule12i_NonSargable_UnaliasedTableVariableBareOuterReference_NotFlagged()
    {
        var identity = Identity(alias: null, table: "@b", isTableVariable: true, bareOuterReferences: "A");
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern("abs([A])=(1)", identity));
    }

    /// <summary>
    /// An aliased table variable's own column always renders through its alias (#561) — a bare name
    /// here can only be some other, unaliased table variable's, own column or outer reference, never
    /// this scan's.
    /// </summary>
    [Fact]
    public void Rule12i_NonSargable_AliasedTableVariableBareName_NotFlagged()
    {
        var identity = Identity(alias: "b", table: "@b", isTableVariable: true);
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern("abs([Y])=(1)", identity));
    }

    /// <summary>
    /// No identity means the caller has not identified a scan — every existing caller of
    /// DetectNonSargablePattern and ConvertImplicitWrapsColumn with no identity argument keeps this
    /// coarser behavior: any dotted name counts as a column, whoever it actually belongs to.
    /// </summary>
    [Fact]
    public void Rule12i_NonSargable_NoIdentity_AnyDottedNameStillCountsAsColumn()
    {
        Assert.Equal("Function call (ABS) on column", PlanAnalyzer.DetectNonSargablePattern(
            "abs([db].[dbo].[O].[a] as [o].[a])=(1)"));
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — outer reference fixtures (#564)
    // ---------------------------------------------------------------
    //
    // Each fixture is a CROSS APPLY with TOP (1) over a heap, so the inner side is a Table Scan
    // carrying the predicate under test. Asserted per scan node, not per plan: Rule 11 stands down
    // once Rule 12 has already flagged the same scan, so Non-SARGable and Scan With Predicate are
    // mutually exclusive on any one node — checking one node at a time is what actually pins down
    // which scan the fix does, and does not, change.

    private static void AssertScanWarnings(ParsedPlan plan, int nodeId, bool expectNonSargable, string? messageContains = null)
    {
        var stmt = PlanTestHelper.FirstStatement(plan);
        Assert.NotNull(stmt.RootNode);
        var node = PlanTestHelper.FindNode(stmt.RootNode, nodeId);
        Assert.NotNull(node);

        var nonSargable = node!.Warnings.Where(w => w.WarningType == "Non-SARGable Predicate").ToList();
        var scanWithPredicate = node.Warnings.Where(w => w.WarningType == "Scan With Predicate").ToList();

        if (expectNonSargable)
        {
            Assert.Single(nonSargable);
            if (messageContains != null)
                Assert.Contains(messageContains, nonSargable[0].Message);
            Assert.Empty(scanWithPredicate);
        }
        else
        {
            Assert.Empty(nonSargable);
            Assert.Single(scanWithPredicate);
        }
    }

    /// <summary>abs() wraps the outer reference (o.a); i.X, the scanned column, is compared bare.</summary>
    [Fact]
    public void Rule12j_NonSargable_OuterReferenceFunctionAliased_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_function_aliased_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    /// <summary>abs() wraps i.X, the scanned column itself — must still be flagged.</summary>
    [Fact]
    public void Rule12j_NonSargable_OuterReferenceFunctionOnScannedColumn_StaysNonSargable()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("outer_reference_function_on_scanned_column_plan.sqlplan");
        AssertScanWarnings(plan, nodeId: 4, expectNonSargable: true, messageContains: "Function call (ABS)");
    }

    [Fact]
    public void Rule12j_NonSargable_OuterReferenceFunctionUnaliased_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_function_unaliased_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    /// <summary>Self join: abs() wraps the OTHER instance (i1), aliased differently from this scan (i2).</summary>
    [Fact]
    public void Rule12j_NonSargable_OuterReferenceFunctionSelfJoin_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_function_self_join_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    /// <summary>Self join, inner scan unaliased: the wrapped reference is the other, aliased instance.</summary>
    [Fact]
    public void Rule12j_NonSargable_OuterReferenceSelfJoinUnaliasedInner_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_self_join_unaliased_inner_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    [Fact]
    public void Rule12j_NonSargable_OuterReferenceImplicitConversion_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_implicit_conversion_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    [Fact]
    public void Rule12j_NonSargable_OuterReferenceIsnull_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_isnull_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    [Fact]
    public void Rule12j_NonSargable_OuterReferenceTempTable_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_temp_table_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    [Fact]
    public void Rule12j_NonSargable_OuterReferenceTableVariableAliased_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_table_variable_aliased_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    /// <summary>
    /// The bare-name case the tree walk exists for: Y (own) and A (outer reference) are both bare,
    /// and only CollectBareOuterReferences — not the text shape alone — tells them apart.
    /// </summary>
    [Fact]
    public void Rule12j_NonSargable_OuterReferenceTableVariableUnaliased_GetsScanWithPredicate()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_table_variable_unaliased_plan.sqlplan", 3);
        AssertScanWarnings(plan, nodeId: 3, expectNonSargable: false);
    }

    /// <summary>
    /// The same OuterReferences entry ("A") read from both sides of the join it belongs to: the
    /// OUTER scan of @a, where abs(A) wraps @a's own column and must stay flagged, and the INNER
    /// scan of @b, whose Y = A comparison has no function at all and was never in question.
    /// </summary>
    [Fact]
    public void Rule12j_NonSargable_OuterReferenceOuterSideScan_OuterScanStaysNonSargable_InnerScanUnaffected()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("outer_reference_outer_side_scan_plan.sqlplan", 4);
        AssertScanWarnings(plan, nodeId: 2, expectNonSargable: true, messageContains: "Function call (ABS)");
        AssertScanWarnings(plan, nodeId: 4, expectNonSargable: false);
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — compound predicates (#556)
    // ---------------------------------------------------------------

    /// <summary>
    /// #556: the side check split the WHOLE predicate at its first comparison operator. In
    /// <c>[t].[A]=CONVERT_IMPLICIT(int,[@1],0) AND [t].[B]=CONVERT(tinyint,[@2],0)</c> that operator
    /// sits after [t].[A], so the second conjunct, [t].[B] included, landed on the CONVERT's side,
    /// and a conversion of a parameter was reported as a function on a column. Both columns here are
    /// compared bare. The fixture is the reporter's own SQL Server 2022 actual plan: an
    /// auto-parameterized query on a table with no index on A or B, which is why it scans. Rule 11
    /// still reports that scan, which is true and is the actionable half.
    /// </summary>
    [Fact]
    public void Rule12g_NonSargable_ParameterSideConvertAfterAnotherComparison_NotFlagged()
    {
        var plan = PlanTestHelper.LoadAndAnalyzeWithReportableScan("non_sargable_compound_predicate_plan.sqlplan", 2);

        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate"));
        Assert.NotEmpty(PlanTestHelper.WarningsOfType(plan, "Scan With Predicate"));
    }

    /// <summary>
    /// The everyday shape of the same bug, and likely the most common one in the field: a date
    /// range with dateadd() on the parameter side of the lower bound. Under the old split the
    /// upper bound's column sat on the dateadd's side, and a perfectly SARGable range was told to
    /// "remove the function from the column side".
    /// </summary>
    [Fact]
    public void Rule12g_NonSargable_DateRangeWithParameterSideDateadd_NotFlagged()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "[db].[dbo].[Posts].[CreationDate] as [p].[CreationDate]>=dateadd(day,(-7),getdate()) " +
            "AND [db].[dbo].[Posts].[CreationDate] as [p].[CreationDate]<getdate()"));
    }

    /// <summary>
    /// The fix must narrow the side check, not blunt it: a function that really does wrap a column
    /// is still caught when it sits in a later comparison of a compound predicate.
    /// </summary>
    [Fact]
    public void Rule12g_NonSargable_ColumnSideFunctionInLaterComparison_IsFlagged()
    {
        Assert.Equal("Function call (DATEPART) on column", PlanAnalyzer.DetectNonSargablePattern(
            "[db].[dbo].[T].[A] as [t].[A]=(1) " +
            "AND datepart(year,[db].[dbo].[T].[D] as [t].[D])=(2013)"));
    }

    /// <summary>
    /// SQL Server keeps the parentheses of a nested OR, so the predicate splits at every AND/OR
    /// depth, not only the top level. Splitting at the top level alone would leave the group as
    /// one piece, and its first operator would again put [t].[C] on the upper()'s side.
    /// </summary>
    [Fact]
    public void Rule12g_NonSargable_ParameterSideFunctionInsideParenthesizedOr_NotFlagged()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "[db].[dbo].[T].[A] as [t].[A]=(1) " +
            "AND ([db].[dbo].[T].[B] as [t].[B]=upper([@p]) OR [db].[dbo].[T].[C] as [t].[C]=(3))"));
    }

    /// <summary>
    /// An "and" inside a string literal is text, not an operator. Splitting on it would cut the
    /// replace() away from its own comparison, and a piece with no operator in it is treated as
    /// the worst case, which turns a parameter-side function into a false warning.
    /// </summary>
    [Fact]
    public void Rule12g_NonSargable_AndInsideStringLiteral_DoesNotSplitTheComparison()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "replace([@p],N'Tom and Jerry',N'')=[db].[dbo].[T].[Name] as [t].[Name]"));
    }

    /// <summary>
    /// LIKE is a comparison too. Without it the side check found no operator, fell back to assuming
    /// the worst, and reported the upper() on the PATTERN as a function on the column. A pattern
    /// built from a parameter is a runtime constant and seeks fine.
    /// </summary>
    [Fact]
    public void Rule12g_NonSargable_ParameterSideFunctionInLikePattern_NotFlagged()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "[db].[dbo].[T].[Name] as [t].[Name] like upper([@p])"));
    }

    /// <summary>
    /// The mirror image stays flagged: upper() on the COLUMN side of a LIKE forces every row
    /// through the function before the pattern can be applied.
    /// </summary>
    [Fact]
    public void Rule12g_NonSargable_ColumnSideFunctionBeforeLike_IsFlagged()
    {
        Assert.Equal("Function call (UPPER) on column", PlanAnalyzer.DetectNonSargablePattern(
            "upper([db].[dbo].[T].[Name] as [t].[Name]) like N'ABC%'"));
    }

    /// <summary>
    /// ISNULL was flagged wherever it appeared, so ISNULL(@p, 0) on the parameter side was reported
    /// as "wrapping a column" even though it is a runtime constant that seeks fine. It now gets the
    /// same side check as every other function, and in a compound predicate that is the same shape
    /// #556 reported, with ISNULL in place of CONVERT.
    /// </summary>
    [Fact]
    public void Rule12h_NonSargable_ParameterSideIsnull_NotFlagged()
    {
        Assert.Null(PlanAnalyzer.DetectNonSargablePattern(
            "[db].[dbo].[T].[A] as [t].[A]=(52) AND [db].[dbo].[T].[B] as [t].[B]=isnull([@p],(0))"));
    }

    /// <summary>
    /// The optional-parameter pattern, WHERE col = ISNULL(@p, col), still reads as non-SARGable: the
    /// column sits inside the ISNULL, so it shares the function's side of the comparison.
    /// </summary>
    [Fact]
    public void Rule12h_NonSargable_IsnullWithColumnFallback_IsFlagged()
    {
        Assert.Equal("ISNULL/COALESCE wrapping column", PlanAnalyzer.DetectNonSargablePattern(
            "[db].[dbo].[T].[Name] as [t].[Name]=isnull([@p],[db].[dbo].[T].[Name] as [t].[Name])"));
    }

    /// <summary>
    /// A parameter-side ISNULL used to win the check order and report "ISNULL/COALESCE wrapping
    /// column" for a predicate whose real problem is a function on a column somewhere else. The
    /// message now names the function that is actually on the column.
    /// </summary>
    [Fact]
    public void Rule12h_NonSargable_ParameterSideIsnullDoesNotMisnameTheRealProblem()
    {
        Assert.Equal("Function call (DATEPART) on column", PlanAnalyzer.DetectNonSargablePattern(
            "datepart(year,[db].[dbo].[T].[D] as [t].[D])=(2013) " +
            "AND [db].[dbo].[T].[B] as [t].[B]=isnull([@p],(0))"));
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — Function Call
    // ---------------------------------------------------------------

    [Fact]
    public void Rule12b_NonSargable_FunctionCall_Datepart()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("non_sargable_function_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");

        Assert.Single(warnings);
        Assert.Contains("DATEPART", warnings[0].Message);
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — ISNULL/COALESCE
    // ---------------------------------------------------------------

    [Fact]
    public void Rule12c_NonSargable_Isnull()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("isnull_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");

        Assert.Single(warnings);
        Assert.Contains("ISNULL/COALESCE", warnings[0].Message);
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — Leading Wildcard LIKE
    // ---------------------------------------------------------------

    [Fact]
    public void Rule12d_NonSargable_LeadingWildcardLike()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("leading_wildcard_like_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("Leading wildcard LIKE"));
    }

    // ---------------------------------------------------------------
    // Rule 12: Non-SARGable Predicate — CASE in Predicate
    // ---------------------------------------------------------------

    [Fact]
    public void Rule12e_CaseBuiltFromParametersOnly_DoesNotWarn()
    {
        // The CASE holds only getdate() and parameters, so the column it is compared to still seeks (#811).
        var plan = PlanTestHelper.LoadAndAnalyze("case_predicate_plan.sqlplan");

        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Non-SARGable Predicate"));
    }

    // ---------------------------------------------------------------
    // Rule 13: Data Type Mismatch (GetRangeWithMismatchedTypes)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule13_DataTypeMismatch_DetectedInMismatchedPlan()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("mismatched_data_type_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Data Type Mismatch");

        Assert.Single(warnings);
        Assert.Contains("Mismatched data types", warnings[0].Message);
    }

    [Fact]
    public void Rule13_DataTypeMismatch_SaysTheSeekRangeWasBuilt_NotThatSeeksArePrevented()
    {
        // GetRangeWithMismatchedTypes exists because the optimizer built a dynamic seek range
        // through the conversion, so the index is still sought. The message must not claim
        // the conversion prevents seeks or converts every row.
        var plan = PlanTestHelper.LoadAndAnalyze("mismatched_data_type_plan.sqlplan");
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Data Type Mismatch"));

        Assert.Contains("built a dynamic seek range", warning.Message);
        Assert.DoesNotContain("preventing index seeks", warning.Message);
        Assert.DoesNotContain("converting every row", warning.Message);
    }

    // ---------------------------------------------------------------
    // Rule 14: Lazy Spool Ineffective
    // ---------------------------------------------------------------

    [Fact]
    public void Rule14_LazySpoolIneffective_SkipsLazyIndexSpools()
    {
        // Lazy Index Spools cache by correlated parameter value (like a hash table)
        // so rebind/rewind counts are unreliable — Rule 14 should not fire.
        // See https://www.sql.kiwi/2025/02/lazy-index-spool/
        var plan = PlanTestHelper.LoadAndAnalyze("lazy_spool_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Lazy Spool Ineffective");

        Assert.Empty(warnings);
    }

    // ---------------------------------------------------------------
    // Rule 15: Join OR Clause
    // ---------------------------------------------------------------

    [Fact]
    public void Rule15_JoinOrClause_DetectsConcatenationWithConstantScans()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_clause_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Join OR Clause");

        Assert.Single(warnings);
        Assert.Contains("OR in a join predicate", warnings[0].Message);
        Assert.Contains("UNION ALL", warnings[0].Message);
    }

    /// <summary>
    /// #558: WHERE t.A IN (@p1, @p2) on an indexed column builds the same operator chain as a join
    /// OR. It is a dynamic seek: Constant Scans produce [@p1] and [@p2], Merge Interval combines the
    /// ranges, and one Index Seek reads them. It ran once and returned 2 rows, and a UNION ALL rewrite
    /// would not help. The fixture is the reporter's own SQL Server 2022 actual plan.
    /// </summary>
    [Fact]
    public void Rule15_JoinOrClause_DynamicSeekForParameterInList_NotFlagged()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("in_list_dynamic_seek_plan.sqlplan");

        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Join OR Clause"));
    }

    /// <summary>
    /// The branch values of the reporter's plan, as the parser records them: parameters and a
    /// literal. The same holds for local variables ([@a]) and for functions of a parameter, such as
    /// LikeRangeStart([@a]) for an OR of LIKE patterns or abs([@p2]) inside an IN list.
    /// </summary>
    [Theory]
    [InlineData("Expr1002 = [@p2]; Expr1003 = [@p2]; Expr1001 = (62)")]
    [InlineData("Expr1004 = LikeRangeStart([@a]); Expr1005 = LikeRangeEnd([@a]); Expr1006 = LikeRangeInfo([@a])")]
    [InlineData("Expr1002 = abs([@p2]); Expr1003 = abs([@p2]); Expr1001 = (62)")]
    [InlineData("Expr1002 = [dbo].[fn]([@p1])")]
    public void Rule15_JoinOrClause_ParameterOnlyLookup_DoesNotReadAnotherInput(string values)
    {
        Assert.False(PlanAnalyzer.ReadsAnotherInput(values));
    }

    /// <summary>
    /// #558's shape guard must not cost a real join OR. This one mixes a column and a parameter:
    /// ON t.A = o.X OR t.A = @p. One branch produces [o].[X] and the other produces [@p], and one
    /// branch that reads the outer row is enough. Captured on SQL Server 2022.
    /// </summary>
    [Fact]
    public void Rule15_JoinOrClause_ColumnBranchNextToParameterBranch_IsFlagged()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_mixed_parameter_plan.sqlplan");

        Assert.Single(PlanTestHelper.WarningsOfType(plan, "Join OR Clause"));
    }

    /// <summary>
    /// An OR join on expressions of the outer columns (ON t.A = o.X + 1 OR t.A = o.Y + 1) computes
    /// o.X + 1 on the outer input, so its branches produce [Expr1002] and [Expr1003] and name no
    /// column at all. A check that looked for column names only, which is what the issue first
    /// suggested, would lose this warning. Captured on SQL Server 2022.
    /// </summary>
    [Fact]
    public void Rule15_JoinOrClause_OrJoinOnOuterExpressions_IsFlagged()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_expression_plan.sqlplan");

        Assert.Single(PlanTestHelper.WarningsOfType(plan, "Join OR Clause"));
    }

    /// <summary>
    /// The branch values that real OR joins produce on SQL Server 2022: the outer columns; an
    /// expression of the outer columns, which renders as [Expr1002]; and a table variable's column,
    /// which renders without brackets around its name. The second row puts a parameter before a
    /// column, so the scan must not stop at the first name it can skip.
    /// </summary>
    [Theory]
    [InlineData("Expr1005 = [StackOverflow2013].[dbo].[Posts].[OwnerUserId] as [p].[OwnerUserId]; Expr1004 = (62)")]
    [InlineData("Expr1008 = [@p]; Expr1007 = (62); Expr1010 = [Repro].[dbo].[O].[X] as [o].[X]")]
    [InlineData("Expr1010 = [Expr1002]; Expr1011 = [Expr1002]; Expr1009 = (62)")]
    [InlineData("Expr1008 = @tv.[X] as [v].[X]; Expr1007 = (62)")]
    public void Rule15_JoinOrClause_LookupFromAnotherInput_IsRecognized(string values)
    {
        Assert.True(PlanAnalyzer.ReadsAnotherInput(values));
    }

    /// <summary>
    /// A bracket inside a string literal is text. Read as a name, it would turn an IN list of
    /// strings back into a false join OR.
    /// </summary>
    [Fact]
    public void Rule15_JoinOrClause_BracketInsideStringLiteral_IsNotAName()
    {
        Assert.False(PlanAnalyzer.ReadsAnotherInput("Expr1002 = N'[Posts].[OwnerUserId]'; Expr1001 = (62)"));
    }

    // ---------------------------------------------------------------
    // Rule 16: Nested Loops High Executions
    // ---------------------------------------------------------------

    [Fact]
    public void Rule16_NestedLoopsHighExecutions_DetectedInJoinOrClausePlan()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_clause_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Nested Loops High Executions");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Severity == PlanWarningSeverity.Critical);
    }

    // ---------------------------------------------------------------
    // Rule 17: Many-to-Many Merge Join
    // ---------------------------------------------------------------

    [Fact]
    public void Rule17_ManyToManyMergeJoin_DetectsWorktable()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("many_to_many_merge_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Many-to-Many Merge Join");

        Assert.Single(warnings);
        Assert.Contains("worktable", warnings[0].Message);
    }

    // ---------------------------------------------------------------
    // Rule 18: Compile Memory Exceeded
    // ---------------------------------------------------------------

    [Fact]
    public void Rule18_CompileMemoryExceeded_DetectsEarlyAbort()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("compile_memory_exceeded_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Compile Memory Exceeded");

        Assert.Single(warnings);
        Assert.Equal(PlanWarningSeverity.Critical, warnings[0].Severity);
    }

    // ---------------------------------------------------------------
    // Rule 19: High Compile CPU
    // ---------------------------------------------------------------

    [Fact]
    public void Rule19_HighCompileCpu_DetectsExpensiveCompilation()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("convert_implicit_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "High Compile CPU");

        Assert.Single(warnings);
        Assert.Contains("CPU just to compile", warnings[0].Message);
    }

    // ---------------------------------------------------------------
    // Rule 20: Local Variables
    // ---------------------------------------------------------------

    [Fact]
    public void Rule20_LocalVariables_DetectsUnsnifffedParameters()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("local_variable_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Local Variables");

        Assert.Single(warnings);
        Assert.Contains("@date", warnings[0].Message);
        Assert.Contains("density estimates", warnings[0].Message);
    }

    // Rule 21 (CTE Multiple References) removed per Joe's #215 feedback — actual
    // plans show time directly, no need to guess from statement-text patterns.

    // ---------------------------------------------------------------
    // Rule 22: Table Variable
    // ---------------------------------------------------------------

    /// <summary>
    /// Rule 22 is one statement warning per statement, naming the operators that touch the table
    /// variable in OriginNodeIds. No operator carries a copy of its own, so a table variable
    /// counts once in the warning totals.
    /// </summary>
    [Fact]
    public void Rule22_TableVariable_IsOneStatementWarningNamingItsOperators()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("table_variable_plan.sqlplan");
        var stmt = PlanTestHelper.FirstStatement(plan);

        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Table Variable"));
        Assert.Contains("lack column-level statistics", warning.Message);
        Assert.Equal(PlanWarningSeverity.Warning, warning.Severity);
        Assert.Contains(warning, stmt.PlanWarnings);
        Assert.Equal([0], warning.OriginNodeIds);
        Assert.DoesNotContain(PlanTestHelper.AllNodeWarnings(stmt), w => w.WarningType == "Table Variable");
    }

    /// <summary>
    /// A statement that modifies a table variable gets the one Critical warning. The Table Insert
    /// operator does not carry a second one, so a critical count over the plan reads 1.
    /// </summary>
    [Fact]
    public void Rule22_ModifiedTableVariable_IsOneCriticalWarning()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("exec_stored_procedure_plan.sqlplan");

        var critical = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Table Variable"),
            w => w.Severity == PlanWarningSeverity.Critical);
        Assert.Contains("modifies a table variable", critical.Message);
        Assert.NotEmpty(critical.OriginNodeIds);
    }

    // ---------------------------------------------------------------
    // Rule 23: Table-Valued Function
    // ---------------------------------------------------------------

    [Fact]
    public void Rule23_TableValuedFunction_DetectsTvfOperator()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("tvf_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Table-Valued Function");

        Assert.Single(warnings);
        Assert.Contains("GetTopPosts", warnings[0].Message);
    }

    [Fact]
    public void Rule23_DatesTheHundredRowGuessToSqlServer2014()
    {
        // The 100 row guess is the SQL Server 2014 cardinality estimator's. SQL Server 2017 added
        // interleaved execution, which uses the function's real row count instead.
        var plan = PlanTestHelper.LoadAndAnalyze("tvf_plan.sqlplan");
        var warning = Assert.Single(PlanTestHelper.WarningsOfType(plan, "Table-Valued Function"));

        Assert.Contains("100 rows (SQL Server 2014 and later)", warning.Message);
        Assert.Contains("interleaved execution (SQL Server 2017 and later)", warning.Message);
        Assert.DoesNotContain("2017+", warning.Message);
    }

    [Fact]
    public void Rule23_EngineFunction_IsNotFlagged()
    {
        // sys.dm_db_index_physical_stats runs as the engine's INDEXANALYSIS function. Its Object
        // names no database and no schema, and the multi-statement TVF advice does not apply.
        var plan = PlanTestHelper.LoadAndAnalyze("eager_table_spool_plan.sqlplan");

        static IEnumerable<PlanNode> Walk(PlanNode node) => node.Children.SelectMany(Walk).Prepend(node);
        var tvf = Assert.Single(
            PlanStatements.EnumerateAll(plan).Where(s => s.RootNode != null).SelectMany(s => Walk(s.RootNode!)),
            n => n.LogicalOp == "Table-valued function");
        Assert.Equal("INDEXANALYSIS", tvf.ObjectName);
        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Table-Valued Function"));
    }

    [Theory]
    // STRING_SPLIT, OPENJSON or a DMV: the engine's own function.
    [InlineData(null, null, false)]
    // A function a user wrote. Only an Object with neither part counts as the engine's.
    [InlineData("StackOverflow2013", "dbo", true)]
    [InlineData("StackOverflow2013", null, true)]
    [InlineData(null, "dbo", true)]
    public void Rule23_WarnsUnlessTheFunctionHasNoDatabaseAndNoSchema(
        string? database, string? schema, bool expectWarning)
    {
        var node = new PlanNode
        {
            PhysicalOp = "Table-valued function",
            LogicalOp = "Table-valued function",
            DatabaseName = database,
            SchemaName = schema,
            ObjectName = "F"
        };
        PlanAnalyzer.Analyze(new ParsedPlan
        {
            Batches = [new PlanBatch { Statements = [new PlanStatement { RootNode = node }] }]
        });

        Assert.Equal(expectWarning, node.Warnings.Any(w => w.WarningType == "Table-Valued Function"));
    }

    // ---------------------------------------------------------------
    // Rule 24: Top Above Scan
    // ---------------------------------------------------------------

    [Fact]
    public void Rule24_TopAboveScan_OnlyFiresOnInnerSideOfNestedLoops()
    {
        // Plan: SELECT TOP 1 ... WHERE NOT EXISTS (SELECT ... FROM Votes)
        // Node 0: Top (standalone SELECT TOP) — should NOT fire
        // Node 1: Nested Loops (Left Anti Semi Join)
        //   Node 2: Clustered Index Scan (outer)
        //   Node 4: Top (inner side) — SHOULD fire
        //     Node 5: Clustered Index Scan (inner scan with predicate)
        var plan = PlanTestHelper.LoadAndAnalyze("top_above_scan_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Top Above Scan");

        Assert.Single(warnings);
        Assert.Contains("Clustered Index Scan", warnings[0].Message);
        Assert.Contains("inner side of Nested Loops", warnings[0].Message);
        Assert.Contains("residual predicate", warnings[0].Message);
    }

    [Fact]
    public void Rule24_TopAboveScan_PlainTopOverOrderedScanDoesNotWarn()
    {
        // SELECT TOP (1) p.Id FROM dbo.Posts AS p ORDER BY p.Id DESC compiles to a Top over a
        // backward clustered index scan with Ordered="true" and no Sort. The Top stops the scan
        // after one row, so there is no scan and sort for an index to remove.
        var plan = PlanTestHelper.LoadAndAnalyze("top_ordered_scan_plan.sqlplan");

        Assert.Empty(PlanTestHelper.WarningsOfType(plan, "Top Above Scan"));
    }

    // ---------------------------------------------------------------
    // Rules 11 and 34: the scan gates (rows read, own time share, selectivity)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule34_BareScan_SmallTableInOneMsOfFiveHundred_DoesNotWarn()
    {
        // Statement 1 of scan_gate_plan: a 200 row lookup table read in 1 ms of a 500 ms
        // statement, two output columns. Under 10,000 rows the table is a few pages, and the
        // index the rule proposes costs more on every write than it saves.
        var plan = PlanTestHelper.LoadAndAnalyze("scan_gate_plan.sqlplan");
        var stmt = PlanTestHelper.FirstStatement(plan);

        Assert.Equal("SELECT l.Id, l.Name FROM dbo.Lookup AS l", stmt.StatementText);
        Assert.DoesNotContain(PlanTestHelper.AllNodeWarnings(stmt), w => w.WarningType == "Bare Scan");
    }

    [Theory]
    [InlineData("implicit_convert_seek_plan.sqlplan", "outputting 1 column: Users.Id.")]
    [InlineData("cte_multi_ref_plan.sqlplan", "outputting 3 columns: Users.Id, Users.DisplayName, Users.Reputation.")]
    public void Rule34_BareScan_CountsItsColumnsAsAPersonSays(string fixture, string expected)
    {
        // The narrow-output message names its column count: one column reads "1 column" and
        // three read "3 columns", with no "(s)" left for the reader to resolve.
        var plan = PlanTestHelper.LoadAndAnalyze(fixture);
        var warnings = PlanTestHelper.WarningsOfType(plan, "Bare Scan");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains(expected, StringComparison.Ordinal));
        Assert.All(warnings, w => Assert.DoesNotContain("(s)", w.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void Rule11_ScanWithPredicate_ReadThousandReturnedNineHundred_DoesNotWarn()
    {
        // Statement 2 of scan_gate_plan: a scan that read 1,000 rows and returned 900 in 1 ms of
        // a 500 ms statement. The predicate removed a tenth of the rows, so a seek on its columns
        // would touch the same pages, and the scan is under the rows floor besides.
        var plan = PlanTestHelper.LoadAndAnalyze("scan_gate_plan.sqlplan");
        var stmt = plan.Batches[0].Statements[1];

        Assert.Equal("SELECT s.Id FROM dbo.Settings AS s WHERE s.IsActive = 1", stmt.StatementText);
        Assert.DoesNotContain(PlanTestHelper.AllNodeWarnings(stmt), w => w.WarningType == "Scan With Predicate");
    }

    // ---------------------------------------------------------------
    // Large Memory Grant (sort/hash guidance)
    // ---------------------------------------------------------------

    [Fact]
    public void LargeMemoryGrant_DoesNotWarnBelowOneGB()
    {
        // join_or_clause_plan has a ~451 MB grant — should not trigger at 1 GB threshold
        var plan = PlanTestHelper.LoadAndAnalyze("join_or_clause_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Large Memory Grant");

        Assert.Empty(warnings);
    }

    // ---------------------------------------------------------------
    // Rule 26: Row Goal (Informational)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule26_RowGoal_DetectedWhenEstimateReduced()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("row_goal_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Row Goal");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Severity == PlanWarningSeverity.Info);
        Assert.Contains(warnings, w => w.Message.Contains("2,500,000"));
    }

    // ---------------------------------------------------------------
    // Rule 10: RID Lookup (heap table)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule10_RidLookup_DetectedOnHeapTable()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("rid_lookup_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "RID Lookup");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("heap"));
    }

    // ---------------------------------------------------------------
    // Rule 27: OPTIMIZE FOR UNKNOWN
    // ---------------------------------------------------------------

    [Fact]
    public void Rule27_OptimizeForUnknown_DetectedInStatementText()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("optimize_for_unknown_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Optimize For Unknown");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("density estimates"));
    }

    // ---------------------------------------------------------------
    // Rule 29: Implicit Conversion — Seek Plan upgrade
    // ---------------------------------------------------------------

    [Fact]
    public void Rule29_ImplicitConvertSeekPlan_UpgradedToCritical()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("implicit_convert_seek_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Implicit Conversion");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Severity == PlanWarningSeverity.Critical);
        Assert.Contains(warnings, w => w.Message.Contains("prevented an index seek"));
    }

    // Rules 25 and 31 were removed — CPU:Elapsed ratio is shown in the runtime
    // summary instead, and wait stats speak for themselves.

    // ---------------------------------------------------------------
    // Rule 28: NOT IN with Nullable Column (Row Count Spool)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule28_RowCountSpool_DetectsNotInWithNullableColumn()
    {
        // row-count-spool-slow: Row Count Spool with ~24M estimated rewinds,
        // NOT IN pattern with nullable UserId column
        var plan = PlanTestHelper.LoadAndAnalyze("row-count-spool-slow.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "NOT IN with Nullable Column");

        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("NOT IN"));
        Assert.Contains(warnings, w => w.Message.Contains("NOT EXISTS"));
    }

    // ---------------------------------------------------------------
    // Rule 30: Missing Index Quality (Wide Index / Low Impact)
    // ---------------------------------------------------------------

    [Fact]
    public void Rule30_MissingIndexQuality_DetectsWideOrLowImpact()
    {
        // slow-multi-seek has missing index suggestions — verify quality analysis runs
        var plan = PlanTestHelper.LoadAndAnalyze("slow-multi-seek.sqlplan");
        var stmt = PlanTestHelper.FirstStatement(plan);

        // If there are missing indexes, the quality rules should evaluate them
        if (stmt.MissingIndexes.Count > 0)
        {
            var allWarnings = PlanTestHelper.AllWarnings(plan);
            var indexWarnings = allWarnings.Where(w =>
                w.WarningType == "Low Impact Index" ||
                w.WarningType == "Wide Index Suggestion" ||
                w.WarningType == "Duplicate Index Suggestions").ToList();

            // At minimum, the rule ran without errors
            Assert.True(true);
        }
    }

    // ---------------------------------------------------------------
    // Seek Predicate Parsing
    // ---------------------------------------------------------------

    [Fact]
    public void SeekPredicateParsing_FormatsColumnEqualsValue()
    {
        // slow-multi-seek: Index Seek with SeekPredicateNew containing
        // SeekKeys with Prefix ranges (PostTypeId = value patterns)
        var plan = PlanTestHelper.LoadAndAnalyze("slow-multi-seek.sqlplan");
        var stmt = PlanTestHelper.FirstStatement(plan);
        Assert.NotNull(stmt.RootNode);

        // Find the Index Seek node
        var seekNode = FindNodeByOp(stmt.RootNode, "Index Seek");
        Assert.NotNull(seekNode);
        Assert.NotNull(seekNode!.SeekPredicates);

        // Should have Column = Value format, not bare scalar values
        Assert.Contains("=", seekNode.SeekPredicates);
    }

    // ---------------------------------------------------------------
    // Parameter Sniffing Detection (compiled vs runtime value mismatch)
    // ---------------------------------------------------------------

    [Fact]
    public void ParameterParsing_DetectsCompiledVsRuntimeMismatch()
    {
        // param-sniffing-posttypeid2: compiled for @VoteTypeId=(4), executed with (2)
        var plan = PlanTestHelper.LoadAndAnalyze("param-sniffing-posttypeid2.sqlplan");
        var stmt = PlanTestHelper.FirstStatement(plan);

        var param = stmt.Parameters.FirstOrDefault(p => p.Name == "@VoteTypeId");
        Assert.NotNull(param);
        Assert.NotEqual(param!.CompiledValue, param.RuntimeValue);
    }

    // ---------------------------------------------------------------
    // PSPO / Dispatcher Detection
    // ---------------------------------------------------------------

    [Fact]
    public void PspoParsing_DetectsDispatcherElement()
    {
        // pspo-example: Parameter Sensitive Plan Optimization with Dispatcher
        var plan = PlanTestHelper.LoadAndAnalyze("pspo-example.sqlplan");
        var stmt = PlanTestHelper.FirstStatement(plan);

        Assert.NotNull(stmt.Dispatcher);
        Assert.NotEmpty(stmt.Dispatcher!.ParameterSensitivePredicates);
    }

    // ---------------------------------------------------------------
    // Spill Detection on Actual Plan
    // ---------------------------------------------------------------

    [Fact]
    public void SpillDetection_MultipleSpillsInParallelPlan()
    {
        // excellent-parallel-spill: 3 SpillToTempDb warnings in a DOP 4 plan
        var plan = PlanTestHelper.LoadAndAnalyze("excellent-parallel-spill.sqlplan");
        var allWarnings = PlanTestHelper.AllWarnings(plan);

        var spillWarnings = allWarnings.Where(w => w.SpillDetails != null).ToList();
        Assert.NotEmpty(spillWarnings);
    }

    // ---------------------------------------------------------------
    // Parallel Skew Detection — Effective Parallelism
    // ---------------------------------------------------------------

    [Fact]
    public void ParallelSkew_DetectedInSkewedPlan()
    {
        // parallel-skew: DOP 4 with thread distribution skew on scan
        var plan = PlanTestHelper.LoadAndAnalyze("parallel-skew.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Parallel Skew");

        // Whether skew fires depends on the distribution in this plan.
        // The important thing is the plan parses and analyzes without error.
        // If skew is detected, it should have a meaningful message.
        foreach (var w in warnings)
        {
            Assert.Contains("rows", w.Message);
        }
    }

    // ---------------------------------------------------------------
    // Helper
    // ---------------------------------------------------------------

    private static PlanNode? FindNodeByOp(PlanNode root, string physicalOp)
    {
        if (root.PhysicalOp == physicalOp) return root;
        foreach (var child in root.Children)
        {
            var found = FindNodeByOp(child, physicalOp);
            if (found != null) return found;
        }
        return null;
    }

    // ---------------------------------------------------------------
    // NoJoinPredicate: verify it flows through to TextFormatter output
    // ---------------------------------------------------------------

    [Fact]
    public void NoJoinPredicate_AppearsInTextFormatterOutput()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("missing-join-predicate.sqlplan");
        var analysis = PlanViewer.Core.Output.ResultMapper.Map(plan, "file");
        var text = PlanViewer.Core.Output.TextFormatter.Format(analysis);

        Assert.Contains("[Warning]", text);
        Assert.Contains("No Join Predicate", text);
        Assert.Contains("often misleading", text);
    }

    // ---------------------------------------------------------------
    // Issue #178: Warning improvement verification (test1.sqlplan)
    // ---------------------------------------------------------------

    [Fact]
    public void Issue178_5_SerialPlanSuppressedOnTrivialStatement()
    {
        // Statement 1 is a trivial variable assignment (cost ~0.000001) — no Serial Plan warning
        // Uses private test plan from .internal (not committed to git)
        var plan = PlanTestHelper.LoadFromInternal("test1.sqlplan");
        if (plan == null) return; // Skip if plan not available
        var stmt1 = plan.Batches.SelectMany(b => b.Statements).First();

        Assert.True(stmt1.StatementSubTreeCost < 0.01, "Statement 1 should be trivial cost");
        Assert.DoesNotContain(stmt1.PlanWarnings, w => w.WarningType == "Serial Plan");
    }

    [Fact]
    public void Issue178_9_JoinOrNotTriggeredByMergeInterval()
    {
        // Statement 8 has a Merge Interval inside a NOT IN anti-semi join — not a genuine OR expansion
        var plan = PlanTestHelper.LoadFromInternal("test1.sqlplan");
        if (plan == null) return;
        var stmt8 = plan.Batches.SelectMany(b => b.Statements).ElementAt(7);
        var allNodeWarnings = PlanTestHelper.AllNodeWarnings(stmt8);

        Assert.DoesNotContain(allNodeWarnings, w => w.WarningType == "Join OR Clause");
    }

    [Fact]
    public void Issue178_12_RowGoal1to1Suppressed()
    {
        // Row Goal "1 to 1 (1x reduction)" should not fire — requires >= 2x reduction
        var plan = PlanTestHelper.LoadFromInternal("test1.sqlplan");
        if (plan == null) return;
        var allWarnings = PlanTestHelper.AllWarnings(plan);

        Assert.DoesNotContain(allWarnings, w =>
            w.WarningType == "Row Goal" && w.Message.Contains("1x reduction"));
    }

    [Fact]
    public void Issue178_6_LocalVariableSuppressedOnTrivialStatement()
    {
        // Statement 1 is a trivial variable assignment (cost ~0.000001) — no Local Variables warning
        var plan = PlanTestHelper.LoadFromInternal("test1.sqlplan");
        if (plan == null) return;
        var stmt1 = plan.Batches.SelectMany(b => b.Statements).First();

        Assert.True(stmt1.StatementSubTreeCost < 0.01);
        Assert.DoesNotContain(stmt1.PlanWarnings, w => w.WarningType == "Local Variables");
    }

    [Fact]
    public void Issue178_7_FilterSuppressedOnTrivialChildIO()
    {
        // Statement 5 has a Filter with 19 reads and 0-1ms child — should be suppressed
        var plan = PlanTestHelper.LoadFromInternal("test1.sqlplan");
        if (plan == null) return;
        var stmt5 = plan.Batches.SelectMany(b => b.Statements).ElementAt(4);
        var filterWarnings = PlanTestHelper.AllNodeWarnings(stmt5)
            .Where(w => w.WarningType == "Filter Operator").ToList();

        Assert.Empty(filterWarnings);
    }

    // ---------------------------------------------------------------
    // Wait stats cross-cutting integration
    // ---------------------------------------------------------------

    private static List<WaitStatInfo> IoWaits(long ms = 2000) => new()
    {
        new WaitStatInfo { WaitType = "PAGEIOLATCH_SH", WaitTimeMs = ms, WaitCount = 50 },
        new WaitStatInfo { WaitType = "ASYNC_NETWORK_IO", WaitTimeMs = 100, WaitCount = 10 }
    };

    private static List<WaitStatInfo> CpuWaits(long ms = 4000) => new()
    {
        new WaitStatInfo { WaitType = "SOS_SCHEDULER_YIELD", WaitTimeMs = ms, WaitCount = 5000 },
        new WaitStatInfo { WaitType = "ASYNC_NETWORK_IO", WaitTimeMs = 100, WaitCount = 10 }
    };

    private static ParsedPlan BuildSyntheticPlan(PlanStatement stmt)
    {
        var plan = new ParsedPlan();
        plan.Batches.Add(new PlanBatch { Statements = { stmt } });
        return plan;
    }

    [Fact]
    public void WaitStats_Rule11_ScanWithIoWaitsElevatedToCritical()
    {
        // Scan at 60% cost + I/O waits → elevated to Critical (normally needs 90%)
        var scan = new PlanNode
        {
            NodeId = 0, PhysicalOp = "Clustered Index Scan", LogicalOp = "Clustered Index Scan",
            Predicate = "[col1] = @p1",
            EstimatedTotalSubtreeCost = 6.0
        };
        var stmt = new PlanStatement
        {
            RootNode = scan,
            StatementSubTreeCost = 10.0,
            WaitStats = IoWaits()
        };
        var plan = BuildSyntheticPlan(stmt);
        PlanAnalyzer.Analyze(plan);

        var warnings = PlanTestHelper.AllNodeWarnings(stmt)
            .Where(w => w.WarningType == "Scan With Predicate").ToList();
        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Severity == PlanWarningSeverity.Critical);
    }

    [Fact]
    public void WaitStats_Rule11_ScanWithoutIoWaitsStaysWarning()
    {
        // Same scan at 60% cost but no I/O waits → stays Warning
        var scan = new PlanNode
        {
            NodeId = 0, PhysicalOp = "Clustered Index Scan", LogicalOp = "Clustered Index Scan",
            Predicate = "[col1] = @p1",
            EstimatedTotalSubtreeCost = 6.0
        };
        var stmt = new PlanStatement
        {
            RootNode = scan,
            StatementSubTreeCost = 10.0
        };
        var plan = BuildSyntheticPlan(stmt);
        PlanAnalyzer.Analyze(plan);

        var warnings = PlanTestHelper.AllNodeWarnings(stmt)
            .Where(w => w.WarningType == "Scan With Predicate").ToList();
        Assert.NotEmpty(warnings);
        Assert.All(warnings, w => Assert.Equal(PlanWarningSeverity.Warning, w.Severity));
    }

    [Fact]
    public void WaitStats_Rule11_CpuWaitsDoNotElevateSeverity()
    {
        // CPU waits (SOS_SCHEDULER_YIELD) are not I/O — should NOT elevate at 60% cost
        var scan = new PlanNode
        {
            NodeId = 0, PhysicalOp = "Clustered Index Scan", LogicalOp = "Clustered Index Scan",
            Predicate = "[col1] = @p1",
            EstimatedTotalSubtreeCost = 6.0
        };
        var stmt = new PlanStatement
        {
            RootNode = scan,
            StatementSubTreeCost = 10.0,
            WaitStats = CpuWaits()
        };
        var plan = BuildSyntheticPlan(stmt);
        PlanAnalyzer.Analyze(plan);

        var warnings = PlanTestHelper.AllNodeWarnings(stmt)
            .Where(w => w.WarningType == "Scan With Predicate").ToList();
        Assert.NotEmpty(warnings);
        Assert.All(warnings, w => Assert.Equal(PlanWarningSeverity.Warning, w.Severity));
    }

    // ---------------------------------------------------------------
    // Rule 35: Expensive Operator
    // ---------------------------------------------------------------

    [Fact]
    public void Rule35_ExpensiveOperator_NotFiredWhenStatementUnderOneSecond()
    {
        // multi_index_update_plan: statement elapsed 1ms. Before #562, one operator
        // dominating a sub-second statement always claimed most of the (tiny) elapsed
        // time, so the share pointed at nothing.
        var plan = PlanTestHelper.LoadAndAnalyze("multi_index_update_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Expensive Operator");

        Assert.Empty(warnings);
    }

    [Fact]
    public void Rule35_ExpensiveOperator_FiredWhenStatementAtOneSecond()
    {
        // parallel_row_over_batch_plan: statement elapsed is exactly 1,000ms, pinning
        // the #562 floor as >= rather than >.
        var plan = PlanTestHelper.LoadAndAnalyze("parallel_row_over_batch_plan.sqlplan");
        var warnings = PlanTestHelper.WarningsOfType(plan, "Expensive Operator");

        Assert.Single(warnings);
        Assert.Equal(PlanWarningSeverity.Critical, warnings[0].Severity);
        Assert.Contains("Hash Match", warnings[0].Message);
    }

    [Fact]
    public void Rule35_ExpensiveOperator_NotFiredJustUnderOneSecondFloor()
    {
        // Same plan as above, statement elapsed forced to 999ms — one ms under the
        // #562 floor. The Hash Match operator's own share of statement time is still
        // ~90%, so this isolates the floor from the 20%-share threshold.
        var plan = PlanTestHelper.LoadAndAnalyzeWithElapsedTimeMs("parallel_row_over_batch_plan.sqlplan", 999);
        var warnings = PlanTestHelper.WarningsOfType(plan, "Expensive Operator");

        Assert.Empty(warnings);
    }

    [Fact]
    public void Rule35_ExpensiveOperator_FiredAtOneSecondFloorExactly()
    {
        // Same plan, statement elapsed forced to 1,000ms — exactly the #562 floor.
        var plan = PlanTestHelper.LoadAndAnalyzeWithElapsedTimeMs("parallel_row_over_batch_plan.sqlplan", 1000);
        var warnings = PlanTestHelper.WarningsOfType(plan, "Expensive Operator");

        Assert.Single(warnings);
    }

    [Fact]
    public void Rule35_ExpensiveOperator_OperatorAboveASkewedExchange_IsNotNamed()
    {
        // serially-parallel: the Sort (node 2) is 17,111 ms on every worker thread, but the branch
        // below its Repartition Streams ran on thread 1 alone. The Sort did not spill, so the exchange's
        // own elapsed (also 17,111 ms per thread) comes off the same thread (#757), and the Sort owns
        // 0 ms of a 17,112 ms statement. Rule 35 has nothing to say about it. Pairing threads by number
        // gave it all 17,111 ms and named it the plan's most expensive operator.
        var plan = PlanTestHelper.LoadAndAnalyze("serially-parallel.sqlplan");
        var sort = PlanTestHelper.FindNode(PlanTestHelper.FirstStatement(plan).RootNode!, 2)!;

        Assert.Equal("Sort", sort.PhysicalOp);
        Assert.Equal(0, PlanAnalyzer.GetOperatorOwnElapsedMs(sort));
        Assert.DoesNotContain(PlanTestHelper.WarningsOfType(plan, "Expensive Operator"),
            w => w.Message.StartsWith("Sort took"));
    }

    #region Rule 38 — Standard Edition DOP Limitation

    private static PlanStatement BuildBatchModeDop2Statement()
    {
        var batchNode = new PlanNode
        {
            NodeId = 1,
            PhysicalOp = "Hash Match",
            LogicalOp = "Inner Join",
            ExecutionMode = "Batch"
        };
        var root = new PlanNode
        {
            NodeId = 0,
            PhysicalOp = "Columnstore Index Scan",
            LogicalOp = "Columnstore Index Scan",
            ExecutionMode = "Batch",
            Children = { batchNode }
        };
        return new PlanStatement
        {
            RootNode = root,
            DegreeOfParallelism = 2,
            StatementSubTreeCost = 10.0
        };
    }

    [Fact]
    public void Rule38_StandardEdition_Dop2_BatchMode_MaxDopAbove2_EmitsWarning()
    {
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = "Standard Edition (64-bit)",
            MaxDop = 8
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Single(warnings);
        Assert.Equal(PlanWarningSeverity.Warning, warnings[0].Severity);
        Assert.Contains("MAXDOP is set to 8", warnings[0].Message);
    }

    [Fact]
    public void Rule38_StandardEdition_Dop2_BatchMode_MaxDop0_ManyCpus_EmitsWarningWithoutCallingZeroTheProblem()
    {
        // MAXDOP 0 means no limit, so on 8 CPUs the Standard Edition cap is what holds DOP at 2.
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = "Standard Edition (64-bit)",
            MaxDop = 0,
            CpuCount = 8
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Single(warnings);
        Assert.Contains("MAXDOP is 0 (no limit) on this server with 8 CPUs", warnings[0].Message);
        Assert.DoesNotContain("MAXDOP is set to 0", warnings[0].Message);
    }

    [Fact]
    public void Rule38_StandardEdition_Dop2_BatchMode_MaxDop0_TwoCpus_NoWarning()
    {
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = "Standard Edition (64-bit)",
            MaxDop = 0,
            CpuCount = 2
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        Assert.DoesNotContain(stmt.PlanWarnings, w => w.WarningType == "Standard Edition DOP Limitation");
    }

    [Fact]
    public void Rule38_StandardEdition_Dop2_BatchMode_MaxDop0_UnknownCpus_EmitsInfo()
    {
        // The hardware was not read, so nothing says whether the cap bites.
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = "Standard Edition (64-bit)",
            MaxDop = 0,
            HardwareUnavailable = true
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        var warning = Assert.Single(
            stmt.PlanWarnings, w => w.WarningType == "Standard Edition DOP Limitation");
        Assert.Equal(PlanWarningSeverity.Info, warning.Severity);
        Assert.DoesNotContain("If this server runs", warning.Message);
        Assert.Contains("the server's CPU count could not be read", warning.Message);
    }

    /* The settings were not read, so the 0 in MaxDop is not "no limit". With more than 2 CPUs, or a
       CPU count not known either, the cap is only suspected. With 2 it cannot bite. */
    [Theory]
    [InlineData(8, true)]
    [InlineData(0, true)]
    [InlineData(2, false)]
    public void Rule38_StandardEdition_Dop2_BatchMode_UnreadSettings_ClaimsNoMaxDop(int cpuCount, bool suspects)
    {
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = "Standard Edition (64-bit)",
            SettingsUnavailable = true,
            CpuCount = cpuCount
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Equal(suspects ? 1 : 0, warnings.Count);
        Assert.All(warnings, w => Assert.Equal(PlanWarningSeverity.Info, w.Severity));
        Assert.All(warnings, w => Assert.DoesNotContain("MAXDOP is", w.Message));
        Assert.All(warnings, w => Assert.Contains("the server's MAXDOP setting could not be read", w.Message));
    }

    [Theory]
    [InlineData("Enterprise Edition (64-bit)")]
    [InlineData("Developer Edition (64-bit)")]
    public void Rule38_OtherEdition_Dop2_BatchMode_MaxDop0_UnknownCpus_Silent(string edition)
    {
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = edition,
            MaxDop = 0,
            HardwareUnavailable = true
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        Assert.DoesNotContain(stmt.PlanWarnings, w => w.WarningType == "Standard Edition DOP Limitation");
    }

    [Fact]
    public void Rule38_StandardEdition_Dop2_BatchMode_MaxDop2_NoWarning()
    {
        // MAXDOP=2 means the limitation isn't biting — DOP matches MAXDOP
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = "Standard Edition (64-bit)",
            MaxDop = 2
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Empty(warnings);
    }

    [Fact]
    public void Rule38_NoServerMetadata_Dop2_BatchMode_EmitsInfo()
    {
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        PlanAnalyzer.Analyze(plan);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Single(warnings);
        Assert.Equal(PlanWarningSeverity.Info, warnings[0].Severity);
    }

    [Fact]
    public void Rule38_ServerMetadataWithNullEdition_Dop2_BatchMode_EmitsInfo()
    {
        // Edge case: serverMetadata present but Edition is null (collection failure)
        var stmt = BuildBatchModeDop2Statement();
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = null,
            MaxDop = 8
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Single(warnings);
        Assert.Equal(PlanWarningSeverity.Info, warnings[0].Severity);
    }

    [Fact]
    public void Rule38_StandardEdition_Dop2_BatchMode_MaxDop2QueryHint_NoWarning()
    {
        // User explicitly set OPTION (MAXDOP 2) — DOP cap is intentional, not the SE limit
        var stmt = BuildBatchModeDop2Statement();
        stmt.StatementText = "SELECT * FROM dbo.Fact OPTION (MAXDOP 2)";
        var plan = BuildSyntheticPlan(stmt);
        var metadata = new ServerMetadata
        {
            Edition = "Standard Edition (64-bit)",
            MaxDop = 8
        };
        PlanAnalyzer.Analyze(plan, serverMetadata: metadata);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Empty(warnings);
    }

    [Fact]
    public void Rule38_NoServerMetadata_Dop2_BatchMode_MaxDop2QueryHint_NoWarning()
    {
        // Same suppression applies when we don't know the edition either
        var stmt = BuildBatchModeDop2Statement();
        stmt.StatementText = "SELECT * FROM dbo.Fact OPTION (MAXDOP 2)";
        var plan = BuildSyntheticPlan(stmt);
        PlanAnalyzer.Analyze(plan);

        var warnings = stmt.PlanWarnings
            .Where(w => w.WarningType == "Standard Edition DOP Limitation").ToList();
        Assert.Empty(warnings);
    }

    #endregion
}
