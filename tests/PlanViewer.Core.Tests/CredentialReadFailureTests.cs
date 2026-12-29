using System.ComponentModel;
using Microsoft.Data.SqlClient;
using PlanViewer.Cli;
using PlanViewer.Cli.Commands;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The Windows store in a session where Windows refuses every read, such as an SSH logon.</summary>
internal static class UnreadableStore
{
    /// <summary>ERROR_NO_SUCH_LOGON_SESSION.</summary>
    private const int NoLogonSession = 1312;

    public const string Says = "The saved login could not be read from the Windows Credential Manager.";

    public static ICredentialService Create() => Reading(_ => throw new Win32Exception(NoLogonSession));

#pragma warning disable CA1416 // Both seams are replaced, so nothing here reaches Windows.
    public static ICredentialService Reading(Func<string, (string? UserName, string? Password)?> read) =>
        new WindowsCredentialService(() => [], read);
#pragma warning restore CA1416
}

/// <summary>
/// A credential store that cannot be read is not the same as one with no login in it. In the
/// collection of the other tests that redirect Console.Error, so they never run at once.
/// </summary>
[Collection("EntraInteractiveAuth process-wide state")]
public sealed class CredentialReadFailureTests
{
    [Fact]
    public void AFailedReadIsNotAMissingLogin()
    {
        var store = UnreadableStore.Create();

        var get = Assert.Throws<CredentialReadException>(() => store.GetCredential("srv"));
        Assert.StartsWith(UnreadableStore.Says, get.Message);
        Assert.Contains(get.InnerException!.Message, get.Message);
        Assert.Throws<CredentialReadException>(() => store.CredentialExists("srv"));
    }

    [Fact]
    public void AMissingLoginIsNull_AndASavedOneIsRead()
    {
        var store = UnreadableStore.Reading(name => name == "planview:srv" ? ("sa", "pw") : null);

        Assert.Equal(("sa", "pw"), store.GetCredential("srv"));
        Assert.True(store.CredentialExists("srv"));
        Assert.Null(store.GetCredential("other"));
        Assert.False(store.CredentialExists("other"));
    }

    /// <summary>The real store: a name nobody saved is missing, or the session has no store.</summary>
    [Fact]
    public void TheRealStoreNeverLetsItsOwnExceptionOut()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the store is the Windows Credential Manager");

#pragma warning disable CA1416
        ICredentialService store = new WindowsCredentialService();
#pragma warning restore CA1416
        try
        {
            Assert.Null(store.GetCredential("planview-test-" + Guid.NewGuid()));
        }
        catch (CredentialReadException ex)
        {
            // ERROR_NOT_FOUND means that none is saved, and is not a failed read.
            Assert.NotEqual(1168, Assert.IsType<Win32Exception>(ex.InnerException).NativeErrorCode);
        }
    }

    [Fact]
    public void WindowsSignInDoesNotReadTheStore()
    {
        var (built, said) = Build("windows");

        Assert.True(built.IntegratedSecurity);
        Assert.Equal("", said);
    }

    [Fact]
    public void WithNoAuthOption_WindowsSignInIsUsed_AndTheReasonIsSaid()
    {
        var (built, said) = Build(auth: null);

        Assert.True(built.IntegratedSecurity);
        Assert.Contains(UnreadableStore.Says, said);
        Assert.Contains("Windows authentication is used", said);
        Assert.Contains("--password-stdin", said);
    }

    [Fact]
    public void AuthSql_IsRefusedWithTheReason()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Build("sql"));

        Assert.StartsWith(UnreadableStore.Says, ex.Message);
        Assert.Contains("--password-stdin", ex.Message);
    }

    [Fact]
    public async Task RemoveSaysThatTheStoreCouldNotBeRead()
    {
        var (_, said) = await Captured(async () =>
        {
            await CliRoot.Create(UnreadableStore.Create()).Parse(["credential", "remove", "srv"])
                .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, Environment.ExitCode);
            return 0;
        });

        Assert.Contains($"Failed to remove credential for srv. {UnreadableStore.Says}", said);
        Assert.DoesNotContain("No credential found", said);
    }

    [Fact]
    public void AConnectionReadsTheStoreOnlyForASignInThatNeedsIt()
    {
        var store = UnreadableStore.Create();
        var connection = new ServerConnection { Id = "srv", ServerName = "srv" };

        Assert.True(new SqlConnectionStringBuilder(connection.GetConnectionString(store)).IntegratedSecurity);

        connection.AuthenticationType = AuthenticationTypes.SqlServer;
        var ex = Assert.Throws<CredentialReadException>(() => connection.GetConnectionString(store));
        Assert.StartsWith(UnreadableStore.Says, ex.Message);
    }

    private static (SqlConnectionStringBuilder Built, string Said) Build(string? auth) =>
        Captured(() => Task.FromResult(new SqlConnectionStringBuilder(CliConnectionResolver.BuildConnectionString(
            "srv", "db", auth, login: null, password: null, trustCert: false, UnreadableStore.Create()))))
        .GetAwaiter().GetResult();

    /// <summary>Runs <paramref name="body"/> with stderr captured, and puts stderr and the exit code back.</summary>
    private static async Task<(T Result, string Said)> Captured<T>(Func<Task<T>> body)
    {
        var realError = Console.Error;
        var realExitCode = Environment.ExitCode;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            var result = await body();
            return (result, captured.ToString());
        }
        finally
        {
            Console.SetError(realError);
            Environment.ExitCode = realExitCode;
        }
    }
}
