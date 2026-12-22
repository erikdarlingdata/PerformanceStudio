using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// SQL Server stores a #temp table under its visible name padded with underscores to 116
/// characters, followed by a 12-character hex suffix, and plans show that internal name.
/// CleanTempTableName strips the padding and the suffix. A plan also writes the name as typed, and
/// that one must come back unchanged, also when it ends in an underscore and digits. Before the guard ported from
/// PerformanceMonitor b31e5d18, an all-hex name such as "#deadbeef1", or a table variable's
/// internal name such as "#A1B2C3D4", came back as a bare "#".
/// </summary>
public class TempTableNameTests
{
    [Theory]
    [InlineData("#u", "000000012653")]
    [InlineData("#OldUsers", "00000000000C")]
    [InlineData("#deadbeef", "00000000000A")]
    [InlineData("#orders_20240101", "000000008603")]
    public void InternalName_ReducesToTheVisibleName(string visibleName, string suffix)
    {
        var internalName = visibleName.PadRight(116, '_') + suffix;

        Assert.Equal(visibleName, ShowPlanParser.CleanTempTableName(internalName));
    }

    [Theory]
    [InlineData("#deadbeef1")]
    [InlineData("#A1B2C3D4")]
    [InlineData("#OldUsers")]
    [InlineData("#t")]
    [InlineData("#orders_20240101")]
    [InlineData("#orders_20240201")]
    [InlineData("#sales_00000000")]
    [InlineData("#orders_202401010000")]
    [InlineData("##global")]
    [InlineData("Users")]
    public void NameWithoutPadding_IsUnchanged(string name)
    {
        Assert.Equal(name, ShowPlanParser.CleanTempTableName(name));
    }

    /// <summary>A name of 116 characters gets no padding, and the full length of 128 still marks it.</summary>
    [Fact]
    public void LongestName_HasNoPaddingAndIsStillReduced()
    {
        var visibleName = "#".PadRight(116, 'x');

        Assert.Equal(visibleName, ShowPlanParser.CleanTempTableName(visibleName + "00000000000A"));
    }

    /// <summary>Under the full length it takes a run of 20 underscores to mark the internal form.</summary>
    [Theory]
    [InlineData(20, true)]
    [InlineData(19, false)]
    public void ShortenedName_IsReducedOnlyFromTwentyUnderscores(int underscores, bool reduced)
    {
        var name = "#orders" + new string('_', underscores) + "00000000000A";

        Assert.True(name.Length < 128);
        Assert.Equal(reduced ? "#orders" : name, ShowPlanParser.CleanTempTableName(name));
    }

    /// <summary>
    /// #681: a statistic in OptimizerStatsUsage names its table the same internal way an operator's
    /// Object does, so the statistic's table is cleaned as the operator's is and the two agree.
    /// </summary>
    [Fact]
    public void StatisticsTableName_IsCleanedLikeTheOperators()
    {
        var plan = PlanTestHelper.LoadAndAnalyze("stats_usage_plan.sqlplan");
        var stmt = plan.Batches.SelectMany(b => b.Statements).Single(s => s.StatsUsage.Count > 0);
        var tempStat = Assert.Single(stmt.StatsUsage, s => s.DatabaseName == "tempdb");
        var tempScan = Assert.Single(stmt.RootNode!.Children.Single().Children, n => n.DatabaseName == "tempdb");

        Assert.Equal("#orders", tempStat.TableName);
        Assert.Equal("dbo.#orders", tempScan.ObjectName);
    }

    [Fact]
    public void InternalNameWithNothingBeforeThePadding_IsNotCollapsedToAHash()
    {
        // Every character between the # and the hex suffix is an underscore, so no name is left
        // once the padding is stripped. The name comes back whole instead of as a bare "#".
        var internalName = "#".PadRight(116, '_') + "00000000000A";

        Assert.Equal(internalName, ShowPlanParser.CleanTempTableName(internalName));
    }
}
