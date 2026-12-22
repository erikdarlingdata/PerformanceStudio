using System.IO;
using System.Text;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class ZzEmitQuerySqlTests
{
    [Fact]
    public void Emit()
    {
        var exact = new QueryStoreFilter { ModuleName = "dbo.skew_lookup" };
        var like = new QueryStoreFilter { ModuleName = "dbo.skew%" };
        var sb = new StringBuilder();
        void Add(string name, string sql) => sb.Append("@@CASE ").Append(name).Append('\n').Append(sql).Append("\n@@END\n");
        Add("flat_none", QueryStoreService.BuildTopPlansSql(25, "cpu", 24, null, null, null).Sql);
        Add("flat_exact", QueryStoreService.BuildTopPlansSql(25, "cpu", 24, exact, null, null).Sql);
        Add("flat_like", QueryStoreService.BuildTopPlansSql(25, "cpu", 24, like, null, null).Sql);
        Add("module_none", QueryStoreService.BuildGroupedByModuleSql(25, "cpu", null, null, null).Sql);
        Add("module_exact", QueryStoreService.BuildGroupedByModuleSql(25, "cpu", exact, null, null).Sql);
        Add("hash_none", QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", null, null, null).Sql);
        Add("hash_exact", QueryStoreService.BuildGroupedByQueryHashSql(25, "cpu", exact, null, null).Sql);
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "emit.sql.txt"), sb.ToString());
    }
}
