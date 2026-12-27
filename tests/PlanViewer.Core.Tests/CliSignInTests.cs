using System.CommandLine;
using Microsoft.Data.SqlClient;
using PlanViewer.Cli;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// How analyze --server and query-store sign in. --auth wins over a login from the command line or a
/// .env file, and only a sign-in that needs a stored credential asks for a credential store
/// (issue #831). No test here connects to a server.
///
/// <para>In the Entra collection because the Entra cases flip the process-wide registration state.</para>
/// </summary>
[Collection("EntraInteractiveAuth process-wide state")]
public sealed class CliSignInTests
{
    private const string Server = "srv";

    private static string Build(string? auth, string? login, string? password, ICredentialService? store) =>
        CliConnectionResolver.BuildConnectionString(Server, "d", auth, login, password, trustCert: false, store);

    private static InMemoryCredentialService StoreWith(string user, string password)
    {
        var store = new InMemoryCredentialService();
        store.SaveCredential(Server, user, password);
        return store;
    }

    [Theory]
    [InlineData("windows", false)]
    [InlineData("WINDOWS", false)]
    [InlineData("windows", true)]
    public void AuthWindows_UsesNoLoginOrPasswordFromAnySource(string auth, bool hasStore)
    {
        var store = hasStore ? StoreWith("stored-user", "stored-pw") : null;

        var built = new SqlConnectionStringBuilder(Build(auth, "given-user", "given-pw", store));

        Assert.True(built.IntegratedSecurity);
        Assert.Equal("", built.UserID);
        Assert.Equal("", built.Password);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sql")]
    [InlineData("SQL")]
    public void ALoginIsASqlLogin_WithoutAuthOrWithAuthSql(string? auth)
    {
        var built = new SqlConnectionStringBuilder(Build(auth, "given-user", "given-pw", null));

        Assert.False(built.IntegratedSecurity);
        Assert.Equal("given-user", built.UserID);
        Assert.Equal("given-pw", built.Password);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuthEntra_UsesTheLoginOnlyAsTheUserHint(bool hasStore)
    {
        var store = hasStore ? StoreWith("stored-user", "stored-pw") : null;

        /* Registers on Windows, where the CLI itself never does and refuses Entra. Off Windows this
           does nothing and Entra is always supported. */
        EntraInteractiveAuth.Register(() => IntPtr.Zero);
        try
        {
            var built = new SqlConnectionStringBuilder(Build("entra", "user@example.com", "given-pw", store));

            Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryInteractive, built.Authentication);
            Assert.Equal("user@example.com", built.UserID);
            Assert.Equal("", built.Password);
        }
        finally
        {
            EntraInteractiveAuth.ResetRegistrationForTests();
        }
    }

    [Fact]
    public void AuthSqlWithNoLogin_IsRefusedWhereThereIsNoStore()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Build("sql", null, null, null));

        Assert.Equal("No credentials provided. " + CredentialCommand.NoStoreMessage, ex.Message);
    }

    [Fact]
    public void WithoutAuthOrLogin_WindowsAuthenticationIsUsedWhereThereIsNoStore()
    {
        var built = new SqlConnectionStringBuilder(Build(null, null, null, null));

        Assert.True(built.IntegratedSecurity);
        Assert.Equal("", built.UserID);
    }

    [Theory]
    [InlineData(null, null, false, true)]
    [InlineData(null, null, true, false)]
    [InlineData(null, "u", false, false)]
    [InlineData("windows", null, false, false)]
    public void TheFallbackToWindowsIsSaidOnlyWhereNothingChoseIt(string? auth, string? login, bool hasStore, bool said)
    {
        var note = CliConnectionResolver.WindowsFallbackNote(
            auth, login, hasStore ? new InMemoryCredentialService() : null);

        Assert.Equal(said, note is not null);
        if (said)
            Assert.Contains("--login", note);
    }

    [Fact]
    public void AuthWindows_NeedsNoStore()
    {
        Assert.True(new SqlConnectionStringBuilder(Build("windows", null, null, null)).IntegratedSecurity);
    }

    [Fact]
    public void AuthEntra_NeedsNoStore()
    {
        EntraInteractiveAuth.Register(() => IntPtr.Zero);
        try
        {
            var built = new SqlConnectionStringBuilder(Build("entra", null, null, null));

            Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryInteractive, built.Authentication);
            Assert.Equal("", built.UserID);
        }
        finally
        {
            EntraInteractiveAuth.ResetRegistrationForTests();
        }
    }

    [Fact]
    public void WithoutAuthOrLogin_TheStoredCredentialWinsAndElseWindows()
    {
        var stored = new SqlConnectionStringBuilder(Build(null, null, null, StoreWith("stored-user", "stored-pw")));
        var none = new SqlConnectionStringBuilder(Build(null, null, null, new InMemoryCredentialService()));

        Assert.Equal("stored-user", stored.UserID);
        Assert.True(none.IntegratedSecurity);
    }

    [Fact]
    public void AnUnknownAuthValueIsAnErrorEvenWithALogin()
    {
        var ex = Assert.Throws<ArgumentException>(() => Build("windwos", "given-user", "given-pw", null));

        Assert.Contains("Unknown auth type: windwos", ex.Message);
    }

    [Theory]
    [InlineData("analyze", "plan.sqlplan", "--auth", "windwos")]
    [InlineData("analyze", "--server", "s", "--database", "d", "--login", "u", "--auth", "windwos")]
    [InlineData("query-store", "--server", "s", "--database", "d", "--login", "u", "--auth", "windwos")]
    public void BothCommandsRejectAnUnknownAuthValueAtParseTime(params string[] args)
    {
        var errors = CliRoot.Create(null).Parse(args).Errors;

        Assert.Contains(errors, e => e.Message.Contains("Unknown auth type: windwos", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("analyze", "windows")]
    [InlineData("analyze", "Entra")]
    [InlineData("query-store", "SQL")]
    public void BothCommandsAcceptTheKnownAuthValuesInAnyCase(string command, string auth)
    {
        var errors = CliRoot.Create(null)
            .Parse([command, "--server", "s", "--database", "d", "--auth", auth]).Errors;

        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("windows", "Note: --auth windows does not use --login or --password.")]
    [InlineData("Entra", "Note: --auth entra does not use --password.")]
    [InlineData("sql", null)]
    [InlineData(null, null)]
    public void OptionsThatTheAuthValueDoesNotUse_AreNamed(string? auth, string? expected)
    {
        Assert.Equal(expected, CliConnectionResolver.UnusedOptionsNote(auth, "u", "pw", passwordStdin: false));
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("query-store")]
    public async Task BothCommandsSayThatAGivenLoginIsNotUsed(string command)
    {
        string[] args = [command, "--server", "no-such-server.invalid", "--database", "d", "--auth", "windows", "--login", "u"];
        if (command == "analyze")
            args = [.. args, "--query", "SELECT 1", "--estimated"];
        var directory = Directory.CreateTempSubdirectory("planview-signin-");
        try
        {
            var run = await CliProcess.RunAsync(directory.FullName, TestContext.Current.CancellationToken, args);

            Assert.Contains("Note: --auth windows does not use --login.", run.StandardError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /* The .env notice names what was used, so a sign-in that takes no login or password must not ask. */
    [Theory]
    [InlineData("analyze", "windows")]
    [InlineData("query-store", "windows")]
    public async Task AuthWindows_TakesNoLoginOrPasswordFromTheEnvFile(string command, string auth)
    {
        var directory = Directory.CreateTempSubdirectory("planview-signin-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory.FullName, ".env"),
                "PLANVIEW_LOGIN=env-user\nPLANVIEW_PASSWORD=env-pw\n",
                TestContext.Current.CancellationToken);
            string[] args = [command, "--server", "no-such-server.invalid", "--database", "d", "--auth", auth];
            if (command == "analyze")
                args = [.. args, "--query", "SELECT 1", "--estimated"];

            var run = await CliProcess.RunAsync(directory.FullName, TestContext.Current.CancellationToken, args);

            Assert.DoesNotContain("PLANVIEW_LOGIN", run.StandardError);
            Assert.DoesNotContain("PLANVIEW_PASSWORD", run.StandardError);
            // Reached the connection, on every operating system.
            Assert.DoesNotContain(CredentialCommand.NoStoreMessage, run.StandardError);
            Assert.NotEqual(0, run.ExitCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void WithAuthEntra_TheEnvFileGivesTheUserHintButIsNotAskedForAPassword()
    {
        var env = new EnvFile("/work/.env", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLANVIEW_LOGIN"] = "env-user",
            ["PLANVIEW_PASSWORD"] = "env-pw"
        });

        var settings = env.Fill(
            new ConnectionSettings(Server, "d", null, false), CliConnectionResolver.UsesLogin("entra"));

        Assert.Equal("env-user", settings.Login);
        Assert.False(CliConnectionResolver.UsesPassword("entra"));
        Assert.DoesNotContain("PLANVIEW_PASSWORD", env.Notice);
    }
}
