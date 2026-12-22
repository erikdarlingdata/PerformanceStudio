using System;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using Avalonia.Controls;
using PlanViewer.App.Controls;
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

    private static string Nested(string before, string open, int levels, string middle, string close, string after = "") =>
        before + Repeat(open, levels) + middle + Repeat(close, levels) + after;

    /* The stack that the UI thread and the pool threads have on Windows. A test thread has 8 MB on
       Linux, where some of these texts would pass without the fix. */
    internal static void OnAnAppThreadsStack(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }, 1_500_000);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static int TableAt(string sql) => sql.IndexOf("dbo.t", StringComparison.Ordinal) + "dbo.".Length;

    /* Each has at least 1.5 times the levels that fit in 1.5 MB on the platform where most fit */
    public static TheoryData<string, string> DeepTexts => new()
    {
        { "or", "select * from dbo.t where id = 1" + Repeat(" or id = 1", 40_000) },
        { "plus", "select 1" + Repeat("+1", 40_000) + " from dbo.t" },
        { "parentheses", Nested("select ", "(", 5_000, "1", ")", " from dbo.t") },
        { "tilde", Nested("select ", "~", 40_000, "1", "", " from dbo.t") },
        { "minus", Nested("select ", "- ", 40_000, "1", "", " from dbo.t") },
        { "plus and minus", Nested("select ", "+-", 20_000, "1", "", " from dbo.t") },
        { "not", Nested("select 1 from dbo.t where ", "not ", 40_000, "1=1", "") },
        { "function", Nested("select ", "f(", 5_000, "1", ")", " from dbo.t") },
        { "method", "select a" + Repeat(".f()", 5_000) + " from dbo.t" },
        { "subquery", Nested("select ", "(select ", 1_500, "1", ")", " from dbo.t") },
        { "union", "select 1 from dbo.t" + Repeat(" union select 1", 20_000) },
        { "begin", Nested("", "begin ", 3_000, "select 1 from dbo.t", " end") },
        { "if", Nested("", "if 1=1 ", 5_000, "select 1 from dbo.t", "") },
    };

    [Theory]
    [MemberData(nameof(DeepTexts), DisableDiscoveryEnumeration = true)]
    public void ADeepTextIsResolvedAndFormatted(string shape, string sql) => OnAnAppThreadsStack(() =>
    {
        Assert.True(SqlObjectResolver.Resolve(sql, TableAt(sql)) is { FullName: "[dbo].[t]" }, $"{shape}: not resolved");
        Assert.Equal("[dbo].[t]", Assert.Single(SqlObjectResolver.ResolveAll(sql)).FullName);

        var (formatted, errors, _) = SqlFormattingService.Format(sql);
        Assert.Null(errors);
        Assert.Contains("dbo.t", formatted, StringComparison.Ordinal);
    });

    /* Large enough that the stack is the levels and not the 4 MB every text gets, so that levels
       that cost half as much again end the run here */
    public static TheoryData<string, string> TextsThatEndInTheMiddle => new()
    {
        { "parentheses", "select 1 from dbo.t where " + Repeat("(", 20_000) },
        { "function", "select 1 from dbo.t where " + Repeat("f(", 10_000) },
        { "case", "select " + Repeat("case ", 20_000) },
        { "case and tilde", "select " + Repeat("case~", 20_000) },
    };

    [Theory]
    [MemberData(nameof(TextsThatEndInTheMiddle), DisableDiscoveryEnumeration = true)]
    public void ADeepTextThatEndsInTheMiddleIsAParseError(string shape, string sql) => OnAnAppThreadsStack(() =>
    {
        Assert.Empty(SqlObjectResolver.ResolveAll(sql));

        var error = Assert.Single(SqlFormattingService.Format(sql).errors!);
        Assert.True(error.Message != SqlFormattingService.TooLongMessage, $"{shape}: refused");
    });

    /* A parenthesis that is only text must not count as a closed one: the stack would be too small */
    [Theory]
    [InlineData("select (((1)))", 3)]
    [InlineData("select (1), (2), ((3))", 2)]
    [InlineData("select ((')))', (1)))", 3)]
    [InlineData("select ((N'it''s ))', (1)))", 3)]
    [InlineData("select (([a)]])], (1)))", 3)]
    [InlineData("select ((\"a)\"\")\", (1)))", 3)]
    [InlineData("select (( /* ) /* ) */ ) */ (1)))", 3)]
    [InlineData("select (( -- ))\r\n (1)))", 3)]
    [InlineData("select ((1 - - (1)))", 3)]
    [InlineData("))) select (((1", 3)]
    [InlineData("select (((1, 'never closed )))", 3)]
    [InlineData("select (((1 /* never closed )))", 3)]
    [InlineData("select '(((', [(((], \"(((\" -- (((", 0)]
    public void OnlyParenthesesOpenAtOnceCount(string sql, int deepest) =>
        Assert.Equal(deepest, ScriptDomStack.Nesting(sql).Deepest);

    [Fact]
    public void ALargeFlatInsertIsResolvedAndFormatted()
    {
        var sql = "insert into dbo.t values (100,200)" + Repeat(",(100,200)", 69_999);

        Assert.Equal("[dbo].[t]", SqlObjectResolver.Resolve(sql, TableAt(sql))!.FullName);
        Assert.Equal("[dbo].[t]", Assert.Single(SqlObjectResolver.ResolveAll(sql)).FullName);
        Assert.Null(SqlFormattingService.Format(sql).errors);
    }

    /* The parser reads the tables in parentheses again for each pair around them, so few levels of
       those take as long as many of any others */
    [Theory]
    [InlineData("select 1 from ", 1_000, true)]
    [InlineData("select 1 from dbo.t join ", 1_000, true)]
    [InlineData("select 1 from dbo.t, ", 1_000, true)]
    [InlineData("select 1 from dbo.t cross apply ", 1_000, true)]
    [InlineData("merge dbo.t using ", 1_000, true)]
    [InlineData("select 1 from ", 200, false)]
    [InlineData("select 1 from dbo.t where ", 10_000, false)]
    [InlineData("select 1 from dbo.t where ", 20_000, true)]
    public void TheLookupRefusesNestingThatWouldHoldTheWindow(string before, int levels, bool refused)
    {
        SqlObjectResolver.Resolve(before + Repeat("(", levels), 0, out var wasRefused);

        Assert.Equal(refused, wasRefused);
    }

    [Fact]
    public void TheLookupRefusesManyNestedGroupsThatTogetherWouldHoldTheWindow()
    {
        var group = Nested("select 1 from ", "(", 100, "dbo.t join dbo.t on 1=1", ")", ";");

        Assert.NotNull(SqlObjectResolver.Resolve(group, TableAt(group)));
        Assert.Null(SqlObjectResolver.Resolve(Repeat(group, 1_000), TableAt(group), out var refused));
        Assert.True(refused);
    }

    /* What query builders write: ((a=1) or a=1) or a=1 ... */
    [Fact]
    public void ALongOrListInNestedParenthesesIsResolved()
    {
        var sql = Nested("select 1 from dbo.t where ", "(", 5_000, "a=1", " or a=1)");

        Assert.Equal("[dbo].[t]", SqlObjectResolver.Resolve(sql, TableAt(sql))!.FullName);
    }

    [Theory]
    [InlineData("select * from dbo.t where 1=1", false)]
    [InlineData("select * from dbo.t where ((((", true)]
    public void TheEditorsMenuSaysWhenTheScriptIsTooNestedToLookIn(string start, bool refused)
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var connection = typeof(QuerySessionControl).GetField("_connectionString", hidden);
            Assert.True(connection != null, "QuerySessionControl has no _connectionString field to set");
            var opening = typeof(QuerySessionControl).GetMethod("OnContextMenuOpening", hidden);
            Assert.True(opening != null, "QuerySessionControl has no OnContextMenuOpening method to call");
            connection.SetValue(session, "Server=tcp:127.0.0.1,1;Integrated Security=True");
            session.QueryEditor.Text = start + (refused ? Repeat("(", 20_000) : "");
            session.QueryEditor.CaretOffset = TableAt(start);

            opening.Invoke(session, [null, new CancelEventArgs()]);

            var item = session.QueryEditor.TextArea.ContextMenu!.Items.OfType<MenuItem>()
                .Single(i => i.Header as string == QuerySessionControl.LookupRefusedText);
            Assert.Equal(refused, item.IsVisible);
            Assert.False(item.IsEnabled);
        });
    }

    [Fact]
    public void ATextTooLongToParseGetsTheSafeAnswer()
    {
        var sql = "select * from dbo.t" + new string(' ', 1_000_000);

        Assert.Null(SqlObjectResolver.Resolve(sql, TableAt(sql), out var refused));
        Assert.True(refused);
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
    public void WorkRunsOnANamedBackgroundThread()
    {
        var caller = Environment.CurrentManagedThreadId;

        Assert.True(ScriptDomStack.TryRun("select 1",
            () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.IsBackground, Thread.CurrentThread.Name),
            out var work));

        Assert.NotEqual(caller, work.CurrentManagedThreadId);
        Assert.True(work.IsBackground);
        Assert.Equal("ScriptDom", work.Name);
    }

    [Fact]
    public void AnExceptionFromTheWorkReachesTheCaller()
    {
        var thrown = Assert.Throws<InvalidOperationException>(
            () => ScriptDomStack.TryRun<int>("select 1", () => throw new InvalidOperationException("from the work"), out _));

        Assert.Equal("from the work", thrown.Message);
    }

    [Fact]
    public void WorkThatRunsOutOfMemoryIsRefused() =>
        Assert.False(ScriptDomStack.TryRun<int>("select 1", () => throw new OutOfMemoryException(), out _));
}
