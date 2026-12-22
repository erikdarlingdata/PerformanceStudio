using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// SQL Server adds the partitioning column to an aligned index that does not name it, with
/// <c>key_ordinal</c> 0. It is not a key, and listed as one it sorts in front of the real keys
/// (#834). XML and spatial index columns have <c>key_ordinal</c> 0 too and are still listed.
/// Only the query text can be checked here, because what it returns needs a server.
/// </summary>
public class IndexQueryTests
{
    [Fact]
    public void TheKeyListLeavesOutAnAddedPartitioningColumnAndNothingElse()
    {
        var query = SchemaQueryService.IndexQuery;
        var start = query.IndexOf("STUFF((", StringComparison.Ordinal);
        var end = query.IndexOf("AS key_columns", StringComparison.Ordinal);
        var keyList = query.Substring(start, end - start);

        Assert.Contains("(ic2.key_ordinal > 0 OR ic2.partition_ordinal = 0)", keyList);
        // The include list keeps every column, and so does a columnstore index's list, which it is.
        Assert.DoesNotContain("key_ordinal", query.Substring(end));
    }
}
