using System;
using System.Linq;
using System.Threading;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// ScriptDom calls itself for each level of a long expression. On the stack a caller has, the
/// texts here end the process, so without <see cref="ScriptDomStack"/> these tests do not fail:
/// the test run dies.
/// </summary>
public class ScriptDomStackTests
{
    private static string Repeat(string part, int count) => string.Concat(Enumerable.Repeat(part, count));

    /* Each has several times the levels that fit in 1.5 MB */
    public static TheoryData<string> DeepTexts => new()
    {
        "select * from dbo.t where id = 1" + Repeat(" or id = 1", 40_000),
        "select 1" + Repeat("+1", 40_000) + " from dbo.t",
        "select " + Repeat("(", 5_000) + "1" + Repeat(")", 5_000) + " from dbo.t",
        "select 1 from dbo.t where " + Repeat("(", 5_000),
    };

    [Theory]
    [MemberData(nameof(DeepTexts), DisableDiscoveryEnumeration = true)]
    public void ADeepTextIsResolvedAndFormatted(string sql)
    {
        var at = sql.IndexOf("dbo.t", StringComparison.Ordinal) + "dbo.".Length;

        SqlObjectResolver.Resolve(sql, at);
        SqlObjectResolver.ResolveAll(sql);
        SqlFormattingService.Format(sql);
    }

    [Fact]
    public void ALongOrListStillFindsItsTableAndIsFormatted()
    {
        var sql = "select * from dbo.t where id = 1" + Repeat(" or id = 1", 20_000);

        Assert.Equal("[dbo].[t]", SqlObjectResolver.Resolve(sql, sql.IndexOf("dbo.t", StringComparison.Ordinal) + 4)!.FullName);
        Assert.Equal("[dbo].[t]", SqlObjectResolver.ResolveAll(sql).Single().FullName);
        var (formatted, errors, _) = SqlFormattingService.Format(sql);
        Assert.Null(errors);
        Assert.StartsWith("SELECT *", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextTooLongToParseGetsTheSafeAnswer()
    {
        var sql = "select * from dbo.t" + new string(' ', 1_000_000);

        Assert.False(ScriptDomStack.Fits(sql));
        Assert.Null(SqlObjectResolver.Resolve(sql, sql.IndexOf("dbo.t", StringComparison.Ordinal) + 4));
        Assert.Empty(SqlObjectResolver.ResolveAll(sql));

        var (formatted, errors, commentCount) = SqlFormattingService.Format(sql);
        Assert.Same(sql, formatted);
        Assert.Equal(SqlFormattingService.TooLongMessage, Assert.Single(errors!).Message);
        Assert.Equal(0, commentCount);
    }

    [Fact]
    public void TheFormatterSizesEachBatchOnItsOwn()
    {
        var batch = "select 1" + new string(' ', 600_000);

        var (formatted, errors, _) = SqlFormattingService.Format(batch + "\ngo\n" + batch);

        Assert.Null(errors);
        Assert.StartsWith("SELECT 1", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkRunsOnABackgroundThread()
    {
        var caller = Environment.CurrentManagedThreadId;

        var (thread, background) = ScriptDomStack.Run("select 1",
            () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.IsBackground));

        Assert.NotEqual(caller, thread);
        Assert.True(background);
    }

    [Fact]
    public void AnExceptionFromTheWorkReachesTheCaller()
    {
        var thrown = Assert.Throws<InvalidOperationException>(
            () => ScriptDomStack.Run<int>("select 1", () => throw new InvalidOperationException("from the work")));

        Assert.Equal("from the work", thrown.Message);
    }
}
