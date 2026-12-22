using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #810: an estimated plan runs nothing, whatever the script does to showplan.
/// </summary>
public class EstimatedPlanShowplanTests
{
    /// <summary>A session that runs whatever it is sent while showplan is off.</summary>
    private sealed class FakeSession
    {
        private const string Plan = "<ShowPlanXML />";
        private bool _showplan;

        public List<string> Sent { get; } = new();
        public List<string> Ran { get; } = new();
        public bool RefuseShowplan { get; init; }

        public Task<IReadOnlyList<string>> Send(string batch)
        {
            Sent.Add(batch);
            IReadOnlyList<string> results = Array.Empty<string>();

            if (batch == "SET SHOWPLAN_XML ON") _showplan = !RefuseShowplan;
            else if (batch.Contains("SHOWPLAN_XML OFF", StringComparison.OrdinalIgnoreCase)) _showplan = false;
            else if (batch == "SELECT 1;") results = new[] { _showplan ? Plan : "1" };
            else if (_showplan) results = new[] { Plan };
            else Ran.Add(batch);

            return Task.FromResult(results);
        }
    }

    private static Task<List<string>> PlanScript(FakeSession session, string script) =>
        EstimatedPlanExecutor.PlanBatchesAsync(
            SqlBatchSplitter.Split(script), session.Send, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("SET SHOWPLAN_XML OFF")]
    [InlineData("-- done\n/* for now */ ;set showplan_xml off;")]
    [InlineData("BEGIN SET SHOWPLAN_XML OFF END")]
    public async Task AShowplanOffBatchIsNotSentAndLaterBatchesDoNotRun(string offBatch)
    {
        var session = new FakeSession();

        var plans = await PlanScript(session, $"SELECT 1 AS a\nGO\n{offBatch}\nGO\nDELETE dbo.t");

        Assert.Empty(session.Ran);
        Assert.DoesNotContain(session.Sent, b => b.Contains("showplan_xml off", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, plans.Count);
    }

    /// <summary>A way of turning showplan off that the text check does not know.</summary>
    [Fact]
    public async Task ShowplanIsSetAgainBeforeEveryBatch()
    {
        var session = new FakeSession();

        await PlanScript(session, "IF 1 = 1 SET SHOWPLAN_XML OFF\nGO\nDELETE dbo.t");

        Assert.Empty(session.Ran);
        Assert.Contains("DELETE dbo.t", session.Sent);
    }

    [Fact]
    public async Task ARunStopsWhenTheServerDoesNotConfirmShowplan()
    {
        var session = new FakeSession { RefuseShowplan = true };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PlanScript(session, "DELETE dbo.t\nGO\nDELETE dbo.u"));

        Assert.Contains("Stopped before batch 1 of 2", error.Message);
        Assert.Empty(session.Ran);
        Assert.DoesNotContain(session.Sent, b => b.StartsWith("DELETE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SET SHOWPLAN_XML ON", true)]
    [InlineData("SET SHOWPLAN_ALL OFF;", true)]
    [InlineData("set\n  showplan_text /* x /* nested */ y */ on -- z", true)]
    [InlineData("SET SHOWPLAN_XML OFF; DELETE dbo.t", false)]
    [InlineData("SELECT 'SET SHOWPLAN_XML OFF'", false)]
    [InlineData("SELECT '--'\nSET SHOWPLAN_XML OFF", false)]
    [InlineData("-- SET SHOWPLAN_XML OFF\nSELECT 1", false)]
    [InlineData("SET NOCOUNT ON", false)]
    public void OnlyABatchThatJustSetsShowplanIsLeftOut(string batch, bool leftOut) =>
        Assert.Equal(leftOut, EstimatedPlanExecutor.IsShowplanOnlyBatch(batch));
}
