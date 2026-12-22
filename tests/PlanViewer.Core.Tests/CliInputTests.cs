using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Xml;
using PlanViewer.Cli;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What the CLI reads: a plan on stdin, a .sql file in an ANSI code page, and a piped password
/// (issue #831). No test here connects to a server or writes to the machine's credential store.
///
/// <para>In the shared collection because one test swaps the process-wide Console.Error.</para>
/// </summary>
[Collection("EntraInteractiveAuth process-wide state")]
public sealed class CliInputTests
{
    private const string StatementText = "SELECT N'café Ünïcode'";

    private const string Plan =
        "<?xml version=\"1.0\"?>" +
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\" Version=\"1.564\" Build=\"16.0\">" +
        "<BatchSequence><Batch><Statements>" +
        "<StmtSimple StatementText=\"" + StatementText + "\" StatementType=\"SELECT\">" +
        "<QueryPlan><RelOp NodeId=\"0\" PhysicalOp=\"Constant Scan\" LogicalOp=\"Constant Scan\" EstimateRows=\"1\">" +
        "<ConstantScan /></RelOp></QueryPlan>" +
        "</StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";

    /* The bytes SSMS saves (UTF-16 with a mark) and plain UTF-8. */
    private static byte[] PlanBytes(string encoding) => encoding switch
    {
        "utf-16" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(Plan)],
        "utf-8-bom" => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(Plan)],
        _ => Encoding.UTF8.GetBytes(Plan)
    };

    private static string FirstStatementText(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("statements")[0].GetProperty("statement_text").GetString()!;
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-8-bom")]
    [InlineData("utf-8")]
    public async Task APlanOnStdinReadsAsTheSameFileDoes(string encoding)
    {
        var directory = Directory.CreateTempSubdirectory("planview-stdin-");
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var bytes = PlanBytes(encoding);
            var path = Path.Combine(directory.FullName, "plan.sqlplan");
            await File.WriteAllBytesAsync(path, bytes, cancellationToken);

            var fromFile = await CliProcess.RunAsync(directory.FullName, cancellationToken, "analyze", path);
            var fromStdin = await CliProcess.RunWithBytesAsync(
                directory.FullName, bytes, cancellationToken, "analyze", "--stdin");

            Assert.Equal(0, fromFile.ExitCode);
            Assert.True(fromStdin.ExitCode == 0, fromStdin.StandardError);
            Assert.Equal(FirstStatementText(fromFile.StandardOutput), FirstStatementText(fromStdin.StandardOutput));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-8-bom")]
    [InlineData("utf-8")]
    public async Task ReadStreamAsync_FindsTheEncoding(string encoding)
    {
        using var stream = new MemoryStream(PlanBytes(encoding));

        Assert.Equal(Plan, await PlanXml.ReadStreamAsync(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadStreamAsync_KeepsThePlanSizeLimit()
    {
        var bytes = new byte[PlanXml.MaxCharacters + 1];
        Array.Fill(bytes, (byte)' ');
        using var stream = new MemoryStream(bytes);

        await Assert.ThrowsAsync<XmlException>(
            () => PlanXml.ReadStreamAsync(stream, TestContext.Current.CancellationToken));
    }

    /* 0xE9 is é in Windows-1252 and not valid UTF-8 on its own. */
    private static byte[] AnsiSql() => [.. "SELECT N'caf"u8, 0xE9, .. "';"u8];

    [Fact]
    public void AnAnsiSqlFileIsReadWithTheCodePage()
    {
        var (text, ansi) = SqlFileText.Decode(AnsiSql(), 1252);

        Assert.Equal("SELECT N'café';", text);
        Assert.Equal(1252, ansi!.CodePage);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-8-bom")]
    [InlineData("utf-16")]
    public void AUnicodeSqlFileIsNotReadWithTheCodePage(string encoding)
    {
        const string sql = "SELECT N'café';";
        byte[] bytes = encoding switch
        {
            "utf-16" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(sql)],
            "utf-8-bom" => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sql)],
            _ => Encoding.UTF8.GetBytes(sql)
        };

        var (text, ansi) = SqlFileText.Decode(bytes, 1252);

        Assert.Equal(sql, text);
        Assert.Null(ansi);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Analyze_SaysWhichSqlFileItReadWithACodePage(bool wholeDirectory)
    {
        var directory = Directory.CreateTempSubdirectory("planview-ansi-");
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var path = Path.Combine(directory.FullName, "ansi.sql");
            await File.WriteAllBytesAsync(path, AnsiSql(), cancellationToken);

            var run = await CliProcess.RunAsync(
                directory.FullName, cancellationToken,
                "analyze", wholeDirectory ? directory.FullName : path,
                "--server", "no-such-server.invalid", "--database", "d", "--auth", "windows", "--estimated");

            Assert.Contains("ansi.sql is not UTF-8. It is read with code page", run.StandardError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("secret pw ", true)]
    [InlineData("secret pw", false)]
    public void APipedPasswordKeepsEverySpaceAndWarnsOfOneAtTheEnd(string piped, bool warns)
    {
        var error = new StringWriter();

        var password = PasswordResolver.ReadPiped(new StringReader(piped + "\r\n"), error);

        Assert.Equal(piped, password);
        Assert.Equal(warns, error.ToString().Contains("ends with a space", StringComparison.Ordinal));
        Assert.DoesNotContain("secret", error.ToString());
    }

    [Fact]
    public async Task PasswordStdin_WarnsOfATrailingSpaceWithoutShowingThePassword()
    {
        var run = await CliProcess.RunWithInputAsync(
            Path.GetTempPath(), "hunter2 \r\n", TestContext.Current.CancellationToken,
            "analyze", "--server", "no-such-server.invalid", "--database", "d",
            "--login", "u", "--password-stdin", "--query", "SELECT 1", "--estimated");

        Assert.Contains("ends with a space", run.StandardError);
        Assert.DoesNotContain("hunter2", run.StandardError);
    }

    [Fact]
    public async Task CredentialAdd_SuggestsAPipeThatAddsNoSpace()
    {
        var realError = Console.Error;
        var realOutput = Console.Out;
        var captured = new StringWriter();
        Console.SetError(captured);
        Console.SetOut(new StringWriter());
        try
        {
            var command = CredentialCommand.Create(new InMemoryCredentialService());

            await command.Parse(["add", "srv", "--user", "u", "--password", "pw"])
                .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            Console.SetError(realError);
            Console.SetOut(realOutput);
        }

        Assert.Contains("echo hunter2| planview credential add", captured.ToString());
        Assert.DoesNotContain("hunter2 |", captured.ToString());
    }
}
