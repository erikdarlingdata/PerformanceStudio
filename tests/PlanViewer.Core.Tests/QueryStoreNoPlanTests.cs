using System.Data;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class QueryStoreNoPlanTests
{
    [Fact]
    public async Task ARowWithNoStoredPlanKeepsItsNumbers()
    {
        var table = new DataTable();
        object[] row = [1L, 2L, "SELECT 1", DBNull.Value, 1d, 1d, 1d, 1d, 1d, 1d, 7L, 7L, 7L, 7L, 7L, 7L, 7L,
            DateTimeOffset.UnixEpoch, "0x01", "0x02", "", "Regular"];
        for (var i = 0; i < row.Length; i++)
            table.Columns.Add($"c{i}", i == 3 ? typeof(string) : row[i].GetType());
        table.Rows.Add(row);

        var plan = Assert.Single(await QueryStoreService.ReadTopPlansAsync(
            table.CreateDataReader(), TestContext.Current.CancellationToken));

        Assert.Equal("", plan.PlanXml);
        Assert.Equal(7, plan.CountExecutions);
    }
}
