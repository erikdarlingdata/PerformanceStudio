using System.Security.Cryptography;
using System.Text;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public sealed class PlanXmlPreflightTests
{
    [Fact]
    public async Task ValidateAsync_HashesTheExactPreflightBytes()
    {
        var path = Path.GetFullPath(Path.Combine("Plans", "row_goal_plan.sqlplan"));
        var expected = SHA256.HashData(await File.ReadAllBytesAsync(
            path,
            TestContext.Current.CancellationToken));
        await using var stream = OpenPlan(path);

        var result = await PlanXmlPreflight.ValidateAsync(
            stream,
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.ContentHash);
    }

    [Fact]
    public async Task ValidateAsync_RejectsStatementBudgetBeforeMaterialization()
    {
        var path = Path.Combine(Path.GetTempPath(), $"preflight-statements-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements>");
            for (var id = 0; id <= PlanOperations.DefaultMaxStatements; id++)
                xml.Append($"<StmtSimple StatementId=\"{id}\" StatementText=\"SELECT 1\" />");
            xml.Append("</Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("statement complexity", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, stream.Position);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidateAsync_RejectsFallbackStatementsBeforeMaterialization()
    {
        var path = Path.Combine(Path.GetTempPath(), $"preflight-fallback-statements-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><QueryPlan>");
            for (var id = 0; id <= PlanOperations.DefaultMaxStatements; id++)
                xml.Append($"<StmtSimple StatementId=\"{id}\" StatementText=\"SELECT 1\" />");
            xml.Append("</QueryPlan></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            await using var stream = OpenPlan(path);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("statement complexity", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, stream.Position);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidateAsync_RejectsAlternateStatementsNestedUnderCondition()
    {
        var path = Path.Combine(Path.GetTempPath(), $"preflight-condition-statements-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements><StmtCond><Condition>");
            for (var id = 0; id < PlanOperations.DefaultMaxStatements; id++)
                xml.Append($"<StmtUseDb Database=\"db{id}\" StatementType=\"USE DATABASE\" />");
            xml.Append("</Condition></StmtCond></Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);
            await using var stream = OpenPlan(path);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("statement complexity", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidateAsync_RejectsAlternateStatementTypesBeforeMaterialization()
    {
        var path = Path.Combine(Path.GetTempPath(), $"preflight-alternate-statements-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements>");
            for (var id = 0; id <= PlanOperations.DefaultMaxStatements; id++)
                xml.Append($"<StmtUseDb Database=\"db{id}\" StatementType=\"USE DATABASE\" />");
            xml.Append("</Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            await using var stream = OpenPlan(path);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("statement complexity", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, stream.Position);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidateAsync_RejectsCursorOperationsAsStatementsBeforeMaterialization()
    {
        var path = Path.Combine(Path.GetTempPath(), $"preflight-cursor-statements-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder(
                "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence><Batch><Statements><StmtCursor><CursorPlan>");
            for (var id = 0; id < PlanOperations.DefaultMaxStatements; id++)
                xml.Append($"<Operation OperationType=\"Fetch\"><QueryPlan><RelOp NodeId=\"{id}\" /></QueryPlan></Operation>");
            xml.Append("</CursorPlan></StmtCursor></Statements></Batch></BatchSequence></ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            await using var stream = OpenPlan(path);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("statement complexity", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, stream.Position);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidateAsync_RejectsExcessiveElementCountBeforeMaterialization()
    {
        const int maximumElements = PlanXmlPreflight.DefaultMaxXmlElements;
        var path = Path.Combine(Path.GetTempPath(), $"preflight-elements-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder("<ShowPlanXML>");
            for (var index = 0; index < maximumElements; index++)
                xml.Append("<Element />");
            xml.Append("</ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            await using var stream = OpenPlan(path);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("element", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, stream.Position);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidateAsync_RejectsExcessiveAttributeCountBeforeMaterialization()
    {
        const int elementCount = (PlanXmlPreflight.DefaultMaxXmlAttributes / 5) + 1;
        var path = Path.Combine(Path.GetTempPath(), $"preflight-attributes-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder("<ShowPlanXML>");
            for (var index = 0; index < elementCount; index++)
                xml.Append("<Element A=\"1\" B=\"2\" C=\"3\" D=\"4\" E=\"5\" />");
            xml.Append("</ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            await using var stream = OpenPlan(path);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("attribute", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, stream.Position);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidateAsync_RejectsExcessiveXmlDepthAndRewindsTheStream()
    {
        var path = Path.Combine(Path.GetTempPath(), $"preflight-depth-{Guid.NewGuid():N}.sqlplan");
        try
        {
            var xml = new StringBuilder("<ShowPlanXML>");
            for (var depth = 0; depth <= PlanXmlPreflight.DefaultMaxXmlDepth; depth++)
                xml.Append("<Element>");
            for (var depth = 0; depth <= PlanXmlPreflight.DefaultMaxXmlDepth; depth++)
                xml.Append("</Element>");
            xml.Append("</ShowPlanXML>");
            await File.WriteAllTextAsync(path, xml.ToString(), TestContext.Current.CancellationToken);

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => PlanXmlPreflight.ValidateAsync(stream, TestContext.Current.CancellationToken));

            Assert.Contains("depth", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, stream.Position);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAsync_ReadsAUtf8PlanThatDeclaresUtf16(bool byteOrderMark)
    {
        var source = await File.ReadAllTextAsync(
            Path.Combine("Plans", "row_goal_plan.sqlplan"),
            TestContext.Current.CancellationToken);
        var xml = source.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.Ordinal);
        Assert.Contains("encoding=\"utf-16\"", xml, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), $"preflight-declared-utf16-{Guid.NewGuid():N}.sqlplan");
        try
        {
            await File.WriteAllTextAsync(path, xml, new UTF8Encoding(byteOrderMark), TestContext.Current.CancellationToken);
            var operations = new PlanOperations(new InMemoryPlanCatalog());

            var opened = await operations.OpenAsync(path, TestContext.Current.CancellationToken);

            Assert.True(opened.StatementCount > 0);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_ReadsAUtf16PlanWithAByteOrderMark()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = await WriteUtf16PlanAsync(byteOrderMark: true);
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            Assert.Equal(new byte[] { 0xFF, 0xFE }, bytes[..2]);
            await using (var utf8 = OpenPlan(Path.Combine("Plans", "row_goal_plan.sqlplan")))
            await using (var utf16 = OpenPlan(path))
            {
                var expected = await PlanXmlPreflight.ValidateAsync(utf8, cancellationToken);
                var actual = await PlanXmlPreflight.ValidateAsync(utf16, cancellationToken);

                Assert.Equal(expected.StatementCount, actual.StatementCount);
                Assert.Equal(expected.OperatorCount, actual.OperatorCount);
                Assert.Equal(expected.ElementCount, actual.ElementCount);
                Assert.Equal(expected.AttributeCount, actual.AttributeCount);
                Assert.Equal(SHA256.HashData(bytes), actual.ContentHash);
            }
            var operations = new PlanOperations(new InMemoryPlanCatalog());

            var opened = await operations.OpenAsync(path, cancellationToken);

            Assert.True(opened.StatementCount > 0);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Only a byte order mark says a file is UTF-16: without one the preflight reads it as UTF-8, as the
    /// full read does, and refuses it before anything is parsed.
    /// </summary>
    [Fact]
    public async Task OpenAsync_RefusesAUtf16PlanWithoutAByteOrderMark()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = await WriteUtf16PlanAsync(byteOrderMark: false);
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            Assert.Equal(new byte[] { (byte)'<', 0 }, bytes[..2]);
            await using (var stream = OpenPlan(path))
            {
                await Assert.ThrowsAsync<InvalidDataException>(
                    () => PlanXmlPreflight.ValidateAsync(stream, cancellationToken));
            }
            var operations = new PlanOperations(new InMemoryPlanCatalog());

            var error = await Assert.ThrowsAsync<InvalidDataException>(
                () => operations.OpenAsync(path, cancellationToken));

            Assert.Contains("Could not parse plan XML", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, operations.RetainedEstimateBytes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A small plan saved as SSMS saves one: UTF-16, declaring utf-16.</summary>
    private static async Task<string> WriteUtf16PlanAsync(bool byteOrderMark)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var source = await File.ReadAllTextAsync(
            Path.Combine("Plans", "row_goal_plan.sqlplan"),
            cancellationToken);
        var xml = source.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.Ordinal);
        Assert.Contains("encoding=\"utf-16\"", xml, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), $"preflight-utf16-{Guid.NewGuid():N}.sqlplan");
        await File.WriteAllTextAsync(
            path,
            xml,
            new UnicodeEncoding(bigEndian: false, byteOrderMark),
            cancellationToken);
        return path;
    }

    private static FileStream OpenPlan(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read,
        64 * 1024,
        FileOptions.Asynchronous | FileOptions.SequentialScan);
}
