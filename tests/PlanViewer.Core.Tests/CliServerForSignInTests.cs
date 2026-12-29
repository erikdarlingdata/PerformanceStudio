using Microsoft.Data.SqlClient;
using PlanViewer.Cli;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A sign-in from the command line goes only to a server from the command line, and a .env file does
/// not turn off certificate validation for a stored credential. No test here reaches a server.
/// </summary>
public sealed class CliServerForSignInTests
{
    private const string Server = "no-such-server.invalid";
    private const string FileWithServer = $"PLANVIEW_SERVER={Server}\nPLANVIEW_DATABASE=d\nPLANVIEW_TRUST_CERT=true\n";
    private const string FileWithSignIn = FileWithServer + "PLANVIEW_LOGIN=env-user\nPLANVIEW_PASSWORD=env-pw\n";

    private static async Task<CliProcess.Outcome> Run(string envFile, string input, params string[] args)
    {
        var directory = Directory.CreateTempSubdirectory("planview-server-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory.FullName, ".env"), envFile, TestContext.Current.CancellationToken);
            return await CliProcess.RunWithInputAsync(
                directory.FullName, input, TestContext.Current.CancellationToken, args);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /* The piped password ends with a space, which prints a warning when it is read. One line on stderr
       therefore means that the command read no password and tried no connection. */
    [Theory]
    [InlineData(FileWithServer, "--login", "u")]
    [InlineData(FileWithServer, "--login", "")]
    [InlineData(FileWithServer, "--login", "u", "--password", "x")]
    [InlineData(FileWithServer, "--login", "u", "--password-stdin")]
    [InlineData(FileWithServer, "--login", "u", "--auth", "sql")]
    [InlineData(FileWithServer, "--login", "u", "--auth", "entra")]
    [InlineData(FileWithServer, "--login", "u", "--auth", "windows")]
    [InlineData(FileWithSignIn, "--login", "u")]
    [InlineData(FileWithSignIn, "--password", "x")]
    [InlineData(FileWithSignIn, "--password-stdin")]
    public async Task ASignInFromTheCommandLine_NeedsAServerFromTheCommandLine(string envFile, params string[] signIn)
    {
        var run = await Run(envFile, "piped \n", ["analyze", "--query", "SELECT 1", "--estimated", .. signIn]);

        Assert.Equal(1, run.ExitCode);
        var line = Assert.Single(run.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("A login or password from the command line is not used for the server in ", line);
        Assert.Contains("Pass --server", line);
        Assert.Equal("", run.StandardOutput);
    }

    /* Each of these gets past the sign-in rule and stops at a value that is checked after the password is read. */
    [Theory]
    [InlineData("analyze", FileWithSignIn)]
    [InlineData("analyze", FileWithServer, "--auth", "windows")]
    [InlineData("analyze", FileWithServer, "--password-stdin", "false")]
    [InlineData("analyze", FileWithServer, "--server", Server, "--login", "u", "--password-stdin")]
    [InlineData("analyze", FileWithServer, "--server", "other.invalid", "--login", "u", "--password-stdin")]
    [InlineData("query-store", FileWithServer, "--server", Server, "--database", "d", "--login", "u", "--password-stdin")]
    public async Task OtherSignIns_StillPass(string command, string envFile, params string[] options)
    {
        string[] query = command == "analyze" ? ["--query", "SELECT 1", "--timeout", "-1"] : ["--top", "0"];

        var run = await Run(envFile, "piped \n", [command, .. query, .. options]);

        Assert.Equal(1, run.ExitCode);
        Assert.DoesNotContain("Pass --server", run.StandardError);
        if (command == "analyze" && !options.Contains("other.invalid"))
            Assert.Contains("PLANVIEW_TRUST_CERT", run.StandardError);
        Assert.Contains(command == "analyze" ? "--timeout must be" : "--top must be", run.StandardError);
        Assert.Equal(options.Contains("--password-stdin") && !options.Contains("false"), run.StandardError.Contains("ends with a space"));
    }

    [Fact]
    public async Task QueryStore_TakesNoServerFromTheFile()
    {
        var run = await Run(FileWithServer, "piped \n", "query-store", "--database", "d", "--login", "u", "--password-stdin");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("--server", run.StandardError);
        Assert.DoesNotContain("Using settings from", run.StandardError);
        Assert.DoesNotContain("ends with a space", run.StandardError);
    }

    private static (EnvFile Env, bool Trusted, SqlConnectionStringBuilder Built) Connect(
        string? server, string? auth, bool? trustCert, string? fileLogin, ICredentialService store)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLANVIEW_SERVER"] = "srv",
            ["PLANVIEW_TRUST_CERT"] = "true"
        };
        if (fileLogin is not null)
            values["PLANVIEW_LOGIN"] = fileLogin;
        var env = new EnvFile("/work/.env", values);

        Assert.True(CliConnectionResolver.TryFill(
            env, new ConnectionSettings(server, "d", null, trustCert), auth, null, false, store,
            out var settings, out var refusal));
        Assert.Null(refusal);

        var built = new SqlConnectionStringBuilder(CliConnectionResolver.BuildConnectionString(
            settings.Server!, "d", auth, settings.Login, null, settings.TrustCert ?? false, store));
        return (env, built.TrustServerCertificate, built);
    }

    private static InMemoryCredentialService StoreWithLogin()
    {
        var store = new InMemoryCredentialService();
        store.SaveCredential("srv", "stored-user", "stored-pw");
        return store;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "sql")]
    [InlineData("srv", null)]
    [InlineData("srv", "sql")]
    public void AStoredCredential_KeepsValidationOn_WhateverTheFileSays(string? server, string? auth)
    {
        var (env, trusted, built) = Connect(server, auth, trustCert: null, fileLogin: null, StoreWithLogin());

        Assert.Equal("stored-user", built.UserID);
        Assert.False(trusted);
        Assert.DoesNotContain("PLANVIEW_TRUST_CERT", env.Notice ?? "");
        var warning = Assert.Single(env.Warnings);
        Assert.StartsWith("Ignored PLANVIEW_TRUST_CERT in /work/.env: ", warning);
        Assert.Contains("Pass --trust-cert", warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("srv")]
    public void TrustCertOnTheCommandLine_WorksForAStoredCredential(string? server)
    {
        var (env, trusted, built) = Connect(server, null, trustCert: true, fileLogin: null, StoreWithLogin());

        Assert.Equal("stored-user", built.UserID);
        Assert.True(trusted);
        Assert.Empty(env.Warnings);
    }

    /// <summary>As in an SSH session: the sign-in is then a Windows one, so the file's setting applies.</summary>
    [Fact]
    public void AStoreThatCannotBeRead_IsNotAStoredCredential()
    {
        var env = new EnvFile("/work/.env", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLANVIEW_SERVER"] = "srv",
            ["PLANVIEW_TRUST_CERT"] = "true"
        });

        Assert.True(CliConnectionResolver.TryFill(
            env, new ConnectionSettings(null, "d", null, null), null, null, false, UnreadableStore.Create(),
            out var settings, out _));

        Assert.True(settings.TrustCert);
        Assert.Empty(env.Warnings);
    }

    [Theory]
    [InlineData("windows", null, true)]
    [InlineData(null, null, false)]
    [InlineData(null, "env-user", true)]
    public void TheFileStillTurnsValidationOff_ForWindowsAndForItsOwnLogin(string? auth, string? fileLogin, bool hasSaved)
    {
        var store = hasSaved ? StoreWithLogin() : new InMemoryCredentialService();

        var (env, trusted, built) = Connect(null, auth, trustCert: null, fileLogin, store);

        Assert.Equal(fileLogin ?? "", built.UserID);
        Assert.Equal(fileLogin is null, built.IntegratedSecurity);
        Assert.True(trusted);
        Assert.Contains("PLANVIEW_TRUST_CERT", env.Notice);
        Assert.Empty(env.Warnings);
    }
}
