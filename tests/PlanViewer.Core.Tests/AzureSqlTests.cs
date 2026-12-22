using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The two Azure questions (#1019): is this an Azure service, and is it one that cannot
/// <c>USE</c> another database. The server's engine edition answers both once it is known; the
/// host name does only until then.
/// </summary>
public class AzureSqlTests
{
    [Theory]
    // Azure SQL Database, public and sovereign clouds, and the forms of its name.
    [InlineData("made-up.database.windows.net", true, true)]
    [InlineData("MADE-UP.DATABASE.WINDOWS.NET", true, true)]
    [InlineData(" tcp:made-up.database.windows.net,1433 ", true, true)]
    [InlineData("made-up.privatelink.database.windows.net", true, true)]
    [InlineData("group.secondary.database.windows.net", true, true)]
    [InlineData("made-up.database.azure.com", true, true)]
    [InlineData("made-up.database.usgovcloudapi.net", true, true)]
    [InlineData("tcp:made-up.database.chinacloudapi.cn,1433", true, true)]
    // Managed Instance: its DNS zone, and "public" on the public endpoint.
    [InlineData("mi.a1b2c3.database.windows.net", true, false)]
    [InlineData("tcp:mi.public.a1b2c3.database.windows.net,3342", true, false)]
    [InlineData("mi.privatelink.a1b2c3.database.windows.net", true, false)]
    [InlineData("group.secondary.a1b2c3.database.windows.net", true, false)]
    [InlineData("mi.a1b2c3.database.usgovcloudapi.net", true, false)]
    [InlineData("mi.a1b2c3.database.chinacloudapi.cn", true, false)]
    // Not Azure. The end of the host counts, not a part of it.
    [InlineData("sql2022", false, false)]
    [InlineData("tcp:127.0.0.1,1433", false, false)]
    [InlineData(@".\SQLEXPRESS", false, false)]
    [InlineData("made-up.database.windows.net.contoso.example", false, false)]
    [InlineData("mydatabase.windows.net", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void UntilTheServerAnswersTheHostNameDoes(string? host, bool azure, bool sqlDatabase)
    {
        Assert.Equal(azure, AzureSql.IsAzureService(null, host));
        Assert.Equal(sqlDatabase, AzureSql.IsAzureSqlDatabase(null, host));
    }

    [Theory]
    // A box server behind an Azure name.
    [InlineData(2, "made-up.database.windows.net", false, false)]
    [InlineData(3, "mi.a1b2c3.database.windows.net", false, false)]
    [InlineData(4, "made-up.database.usgovcloudapi.net", false, false)]
    // Azure behind a name of one's own, or behind the other kind's name.
    [InlineData(5, "sql.contoso.example", true, true)]
    [InlineData(8, "sql.contoso.example", true, false)]
    [InlineData(8, "made-up.database.windows.net", true, false)]
    [InlineData(5, "mi.a1b2c3.database.windows.net", true, true)]
    // Synapse dedicated and serverless, SQL database in Fabric, and Azure SQL Edge.
    [InlineData(6, "made-up.sql.azuresynapse.net", true, true)]
    [InlineData(11, "made-up-ondemand.sql.azuresynapse.net", true, false)]
    [InlineData(12, "made-up.database.fabric.microsoft.com", true, true)]
    [InlineData(9, "edge01", false, false)]
    public void TheServersAnswerBeatsTheHostName(int edition, string host, bool azure, bool sqlDatabase)
    {
        Assert.Equal(azure, AzureSql.IsAzureService(edition, host));
        Assert.Equal(sqlDatabase, AzureSql.IsAzureSqlDatabase(edition, host));
    }
}
