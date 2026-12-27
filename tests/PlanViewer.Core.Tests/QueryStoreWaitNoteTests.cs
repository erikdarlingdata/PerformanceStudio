using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using PlanViewer.App.Controls;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using PlanWaitList = System.Collections.Generic.List<(long PlanId, PlanViewer.Core.Models.WaitCategoryTotal Wait)>;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What the Query Store grid's status strip says about a wait read that failed. Opening the wait panel
/// again reads under the same fetch, so the strip still holds what the earlier read left in it.
/// </summary>
public class QueryStoreWaitNoteTests
{
    private const string PlanNote = "Wait stats could not be read: Timeout expired.";
    private const string ChartNote = "The wait stats chart could not be read: Timeout expired.";

    private static readonly DateTime Earlier = new(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Latest = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void ALaterReadThatSucceedsTakesTheNoteOut(QueryStoreGroupBy mode) => OnGrid(mode, grid =>
    {
        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>();
        Fetch(grid);
        Assert.EndsWith($". {PlanNote}", Status(grid));
        var found = Status(grid)[..^(PlanNote.Length + 2)];

        grid.PlanWaitsFetcher = (_, _, _, _) => Task.FromResult(new PlanWaitList());
        ReadWaitsAgain(grid);

        Assert.Equal(found, Status(grid));
    });

    [Theory]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void ALaterReadThatSucceedsTakesTheNoteOfTheGroupWaitsOut(QueryStoreGroupBy mode) => OnGrid(mode, grid =>
    {
        var calls = 0;
        grid.PlanWaitsFetcher = (_, _, _, _) =>
            ++calls == 2 ? Failed<PlanWaitList>() : Task.FromResult(new PlanWaitList());
        Fetch(grid);
        const string note = ". The waits of the groups could not be read: Timeout expired.";
        Assert.EndsWith(note, Status(grid));
        var found = Status(grid)[..^note.Length];

        ReadWaitsAgain(grid);

        Assert.Equal(found, Status(grid));
    });

    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void ALaterFailureTakesThePlaceOfTheEarlierNote(QueryStoreGroupBy mode) => OnGrid(mode, grid =>
    {
        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>();
        Fetch(grid);
        var found = Status(grid)[..^(PlanNote.Length + 2)];

        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>("Connection lost.");
        ReadWaitsAgain(grid);

        Assert.Equal($"{found}. Wait stats could not be read: Connection lost.", Status(grid));
    });

    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void ANoteTakenOutAndPutBackReadsAsItDidTheFirstTime(QueryStoreGroupBy mode) => OnGrid(mode, grid =>
    {
        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>();
        Fetch(grid);
        var first = Status(grid);

        grid.PlanWaitsFetcher = (_, _, _, _) => Task.FromResult(new PlanWaitList());
        ReadWaitsAgain(grid);
        Assert.DoesNotContain(PlanNote, Status(grid));

        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>();
        ReadWaitsAgain(grid);

        Assert.Equal(first, Status(grid));
    });

    /// <summary>The reason of a pick refused during the fetch stands in front, and stays there.</summary>
    [Fact]
    public void TakingANoteOutKeepsTheReasonOfARefusedPick() => OnGrid(QueryStoreGroupBy.None, grid =>
    {
        const string reason = "Query Store not enabled on B (OFF)";
        Set(grid, "_refusedPickReason", reason);
        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>();
        Fetch(grid);
        Assert.StartsWith($"{reason}. ", Status(grid));
        Assert.EndsWith($". {PlanNote}", Status(grid));
        var kept = Status(grid)[..^(PlanNote.Length + 1)];

        grid.PlanWaitsFetcher = (_, _, _, _) => Task.FromResult(new PlanWaitList());
        ReadWaitsAgain(grid);

        Assert.Equal(kept, Status(grid));
    });

    /// <summary>A database check owns the strip while it is out, so the note goes from the text a
    /// called-off pick puts back.</summary>
    [Fact]
    public void ANoteTakenOutDuringADatabaseCheckIsNotPutBack() => OnGrid(QueryStoreGroupBy.None, grid =>
    {
        grid.QueryStoreCheck = (_, _) => new TaskCompletionSource<(bool, string?, bool)>().Task;
        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>();
        Fetch(grid);
        var found = Status(grid)[..^(PlanNote.Length + 2)];

        var box = grid.FindControl<ComboBox>("QsDatabaseBox")!;
        box.SelectedItem = "B";
        var checking = Status(grid);
        grid.PlanWaitsFetcher = (_, _, _, _) => Task.FromResult(new PlanWaitList());
        ReadWaitsAgain(grid);
        Assert.Equal(checking, Status(grid));

        box.SelectedItem = "master";
        Pump();
        Assert.Equal(found, Status(grid));
    });

    [Theory]
    [InlineData(QueryStoreGroupBy.None, true)]
    [InlineData(QueryStoreGroupBy.None, false)]
    [InlineData(QueryStoreGroupBy.QueryHash, true)]
    [InlineData(QueryStoreGroupBy.QueryHash, false)]
    [InlineData(QueryStoreGroupBy.Module, true)]
    [InlineData(QueryStoreGroupBy.Module, false)]
    public void AReadThatALaterOneReplacedSaysNothing(QueryStoreGroupBy mode, bool earlierFails) => OnGrid(mode, grid =>
    {
        var held = new TaskCompletionSource<PlanWaitList>();
        grid.PlanWaitsFetcher = (_, _, _, _) => held.Task;
        Fetch(grid);
        var found = Status(grid);

        // The later read ends the other way round, so the earlier one would undo what it said.
        grid.PlanWaitsFetcher = (_, _, _, _) =>
            earlierFails ? Task.FromResult(new PlanWaitList()) : Failed<PlanWaitList>();
        ReadWaitsAgain(grid);
        var said = Status(grid);
        Assert.Equal(earlierFails ? found : $"{found}. {PlanNote}", said);

        if (earlierFails)
            held.SetException(new InvalidOperationException("Connection lost."));
        else
            held.SetResult(new PlanWaitList());
        Pump();

        Assert.Equal(said, Status(grid));
    });

    [Fact]
    public void ACalledOffUngroupedReadSaysNothing() => OnGrid(QueryStoreGroupBy.None, grid =>
    {
        var held = new TaskCompletionSource<PlanWaitList>();
        grid.PlanWaitsFetcher = (_, _, _, _) => held.Task;
        Fetch(grid);
        var found = Status(grid);

        grid.CancelFetch();
        held.SetException(new InvalidOperationException("A severe error occurred."));
        Pump();

        Assert.Equal(found, Status(grid));
    });

    /// <summary>The chart's waits are read beside the plans, so they can fail first. What the fetch then
    /// finds must not write over the note.</summary>
    [Theory]
    [InlineData(QueryStoreGroupBy.None)]
    [InlineData(QueryStoreGroupBy.QueryHash)]
    [InlineData(QueryStoreGroupBy.Module)]
    public void AFailedChartReadIsSaidAfterWhatTheFetchFinds(QueryStoreGroupBy mode) => OnGrid(mode, grid =>
    {
        var plans = new TaskCompletionSource<List<QueryStorePlan>>();
        var grouped = new TaskCompletionSource<QueryStoreGroupedResult>();
        grid.TopPlansFetcher = (_, _) => plans.Task;
        grid.GroupedFetcher = (_, _, _) => grouped.Task;
        grid.GlobalWaitsFetcher = (_, _, _) => Failed<List<WaitCategoryTotal>>();
        Fetch(grid);

        plans.SetResult(OnePlan());
        grouped.SetResult(OneGroup());
        Pump();

        Assert.EndsWith($". {ChartNote}", Status(grid));
        Assert.DoesNotContain("Fetching", Status(grid));
        var found = Status(grid)[..^(ChartNote.Length + 2)];

        grid.GlobalWaitsFetcher = (_, _, _) => Task.FromResult(new List<WaitCategoryTotal>());
        ReadWaitsAgain(grid);

        Assert.Equal(found, Status(grid));
    });

    [Fact]
    public void AFailedReadOfTheChartOverTimeIsSaidToo() => OnGrid(QueryStoreGroupBy.None, grid =>
    {
        grid.RibbonFetcher = (_, _, _) => Failed<List<WaitCategoryTimeSlice>>();
        Fetch(grid);

        Assert.EndsWith($". {ChartNote}", Status(grid));
    });

    [Fact]
    public void ACalledOffChartReadSaysNothing() => OnGrid(QueryStoreGroupBy.None, grid =>
    {
        var held = new TaskCompletionSource<List<WaitCategoryTotal>>();
        grid.GlobalWaitsFetcher = (_, _, _) => held.Task;
        Fetch(grid);
        var found = Status(grid);

        grid.CancelFetch();
        held.SetException(new InvalidOperationException("A severe error occurred."));
        Pump();

        Assert.Equal(found, Status(grid));
    });

    /// <summary>The chart's twin of <see cref="AReadThatALaterOneReplacedSaysNothing"/>.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChartReadThatALaterOneReplacedSaysNothing(bool earlierFails) => OnGrid(QueryStoreGroupBy.None, grid =>
    {
        var held = new TaskCompletionSource<List<WaitCategoryTotal>>();
        grid.GlobalWaitsFetcher = (_, _, _) => held.Task;
        Fetch(grid);
        var found = Status(grid);

        grid.GlobalWaitsFetcher = (_, _, _) => earlierFails
            ? Task.FromResult(new List<WaitCategoryTotal>())
            : Failed<List<WaitCategoryTotal>>();
        ReadWaitsAgain(grid);
        var said = Status(grid);
        Assert.Equal(earlierFails ? found : $"{found}. {ChartNote}", said);

        if (earlierFails)
            held.SetException(new InvalidOperationException("Connection lost."));
        else
            held.SetResult(new List<WaitCategoryTotal>());
        Pump();

        Assert.Equal(said, Status(grid));
    });

    /// <summary>A note leaves a strip that holds nothing else, and one that stands in front of another
    /// note. The chart is read first, so its note is in front.</summary>
    [Fact]
    public void ANoteIsTakenOutOfTheFrontOfTheStripAndFromAloneInIt() => OnGrid(QueryStoreGroupBy.None, grid =>
    {
        Fetch(grid);
        grid.FindControl<TextBlock>("StatusText")!.Text = "";
        grid.GlobalWaitsFetcher = (_, _, _) => Failed<List<WaitCategoryTotal>>();
        grid.PlanWaitsFetcher = (_, _, _, _) => Failed<PlanWaitList>();
        ReadWaitsAgain(grid);
        Assert.Equal($"{ChartNote} {PlanNote}", Status(grid));

        grid.GlobalWaitsFetcher = (_, _, _) => Task.FromResult(new List<WaitCategoryTotal>());
        ReadWaitsAgain(grid);
        Assert.Equal(PlanNote, Status(grid));

        grid.PlanWaitsFetcher = (_, _, _, _) => Task.FromResult(new PlanWaitList());
        ReadWaitsAgain(grid);
        Assert.Equal("", Status(grid));
    });

    /// <summary>The waits were read and making the profiles out of them threw: the note says that, and a
    /// later build that works takes it out.</summary>
    [Theory]
    [InlineData(QueryStoreGroupBy.None, 1)]
    [InlineData(QueryStoreGroupBy.QueryHash, 2)]
    [InlineData(QueryStoreGroupBy.Module, 2)]
    public void AProfileThatCannotBeBuiltIsSaidAsThat(QueryStoreGroupBy mode, int badCall) => OnGrid(mode, grid =>
    {
        var calls = 0;
        grid.PlanWaitsFetcher = (_, durations, _, _) =>
        {
            var waits = new PlanWaitList();
            if (++calls == badCall)
            {
                // A wait that is not there, which no profile can be made of.
                waits.Add((badCall, null!));
                if (durations != null) durations[badCall] = 100;
            }
            return Task.FromResult(waits);
        };
        Fetch(grid);
        Assert.Contains(". The wait profiles could not be built: ", Status(grid));
        var found = Status(grid)[..Status(grid).IndexOf(". The wait profiles", StringComparison.Ordinal)];

        ReadWaitsAgain(grid);

        Assert.Equal(found, Status(grid));
    });

    /// <summary>A grid that has one plan, or one group of it, and waits that are all read.</summary>
    private static void OnGrid(QueryStoreGroupBy mode, Action<QueryStoreGridControl> test) => HeadlessUi.Run(() =>
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new NoCredentials(),
            new ServerUtcOffset(),
            initialDatabase: "master",
            databases: new List<string> { "master", "B" },
            supportsWaitStats: true);
        try
        {
            Set(grid, "_groupByMode", mode);
            /* The constructor posts the first fetch. Run it now, on a slicer with nothing to show, or
               it lands in a test's own Pump. */
            grid.TimeSliceFetcher = (_, _) => Task.FromResult(new List<QueryStoreTimeSlice>());
            Pump();
            Set(grid, "_slicerStartUtc", Earlier);
            Set(grid, "_slicerEndUtc", Latest);
            grid.TopPlansFetcher = (_, _) => Task.FromResult(OnePlan());
            grid.GroupedFetcher = (_, _, _) => Task.FromResult(OneGroup());
            grid.GlobalWaitsFetcher = (_, _, _) => Task.FromResult(new List<WaitCategoryTotal>());
            grid.RibbonFetcher = (_, _, _) => Task.FromResult(new List<WaitCategoryTimeSlice>());
            grid.PlanWaitsFetcher = (_, _, _, _) => Task.FromResult(new PlanWaitList());
            test(grid);
        }
        finally
        {
            grid.CancelFetch();
        }
    });

    private static List<QueryStorePlan> OnePlan() => [new QueryStorePlan { QueryId = 1, PlanId = 1 }];

    /// <summary>One group with one leaf, plan 1, and another plan behind its totals.</summary>
    private static QueryStoreGroupedResult OneGroup()
    {
        var result = new QueryStoreGroupedResult();
        result.IntermediateRows.Add(new QueryStoreGroupedPlanRow
        {
            ModuleName = "dbo.busy", QueryHash = "0xAA", QueryPlanHash = "0x01",
        });
        result.LeafRows.Add(new QueryStoreGroupedPlanRow
        {
            ModuleName = "dbo.busy", QueryHash = "0xAA", QueryPlanHash = "0x01",
            QueryId = 1, PlanId = 1, IsTopRepresentative = true,
        });
        result.PlanKeys.Add(new QueryStoreGroupedPlanKey("dbo.busy", "0xAA", "0x01", 2));
        return result;
    }

    private static Task<T> Failed<T>(string message = "Timeout expired.") =>
        Task.FromException<T>(new InvalidOperationException(message));

    private static void Fetch(QueryStoreGridControl grid)
    {
        _ = (Task)Method("FetchPlansForRangeAsync").Invoke(grid, null)!;
        Pump();
    }

    /// <summary>What opening the wait panel runs, under the fetch the grid is on.</summary>
    private static void ReadWaitsAgain(QueryStoreGridControl grid)
    {
        var token = ((CancellationTokenSource)Field("_fetchCts").GetValue(grid)!).Token;
        _ = (Task)Method("FetchWaitStatsAsync").Invoke(grid, [Earlier, Latest, token])!;
        Pump();
    }

    private static MethodInfo Method(string name) =>
        typeof(QueryStoreGridControl).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static FieldInfo Field(string name) =>
        typeof(QueryStoreGridControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Set(QueryStoreGridControl grid, string field, object value) =>
        Field(field).SetValue(grid, value);

    private static string Status(QueryStoreGridControl grid) =>
        grid.FindControl<TextBlock>("StatusText")!.Text ?? "";

    private static void Pump()
    {
        for (var i = 0; i < 20; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
