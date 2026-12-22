using System.CommandLine;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using PlanViewer.Cli;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// One login per server in the macOS keychain (run here against a stand-in for
/// <c>security</c>, so every platform runs it) and one in-memory store per process where there is
/// no system store.
/// </summary>
public sealed class CredentialStoreTests
{
    [Fact]
    public void ASaveLeavesOneKeychainItemForTheServer()
    {
        var keychain = new FakeKeychain(("sa", "one"), ("reader", "two"));
        var service = new KeychainCredentialService(keychain.Run);

        Assert.True(service.SaveCredential("srv", "app", "three"));

        Assert.Equal([("app", "three")], keychain.Items);
        Assert.Equal(("app", "three"), service.GetCredential("srv"));
    }

    [Fact]
    public void ADeleteRemovesEveryKeychainItemForTheServer()
    {
        var keychain = new FakeKeychain(("sa", "one"), ("reader", "two"));

        Assert.True(new KeychainCredentialService(keychain.Run).DeleteCredential("srv"));

        Assert.Empty(keychain.Items);
    }

    [Fact]
    public void AKeychainItemThatStaysFailsTheDeleteAndTheSave()
    {
        var keychain = new FakeKeychain(("sa", "one")) { RefuseDelete = true };
        var service = new KeychainCredentialService(keychain.Run);

        Assert.False(service.DeleteCredential("srv"));
        Assert.False(service.SaveCredential("srv", "app", "two"));
        Assert.Equal([("sa", "one")], keychain.Items);
    }

    [Fact]
    public void AKeychainAddThatFailsPutsTheEarlierLoginBack()
    {
        var keychain = new FakeKeychain(("sa", "one")) { AddsToRefuse = 1 };
        var service = new KeychainCredentialService(keychain.Run);

        Assert.False(service.SaveCredential("srv", "app", "two"));

        Assert.Equal([("sa", "one")], keychain.Items);
    }

    [Fact]
    public void TheWindowsListLeavesOutTheProxyLogin()
    {
        // Only the list is faked, so this runs on every platform.
#pragma warning disable CA1416
        var service = new WindowsCredentialService(() =>
        [
            ("planview:srv", "sa"),
            ("planview:__proxy__", "proxyuser"),
            ("planview:__PROXY__", "proxyuser"),
            ("another app", "someone"),
        ]);

        Assert.Equal([("srv", "sa")], service.ListAll());
#pragma warning restore CA1416
    }

    [Fact]
    public void TheKeychainListLeavesOutTheProxyLogin()
    {
        static string Item(string server, string account) =>
            $"keychain: \"test\"\n    \"acct\"<blob>=\"{account}\"\n    \"svce\"<blob>=\"PlanViewer:{server}\"\n";
        var service = new KeychainCredentialService(
            (_, _) => (0, Item("srv", "sa") + Item("__proxy__", "proxyuser") + Item("__PROXY__", "proxyuser"), ""));

        Assert.Equal([("srv", "sa")], service.ListAll());
    }

    [Fact]
    public void TheInMemoryStoreIsOneForTheProcess()
    {
        // Other tests can use the same store at the same time, so this one touches only its own key.
        var server = Guid.NewGuid().ToString("N");
        CredentialServiceFactory.CreateForPlatform(isWindows: false, isMacOS: false)
            .SaveCredential(server, "user", "password");

        Assert.Equal(("user", "password"),
            CredentialServiceFactory.CreateForPlatform(isWindows: false, isMacOS: false).GetCredential(server));

        Assert.True(CredentialServiceFactory.CreateForPlatform(isWindows: false, isMacOS: false).DeleteCredential(server));
        Assert.Null(CredentialServiceFactory.CreateForPlatform(isWindows: false, isMacOS: false).GetCredential(server));
    }

    /// <summary>
    /// The three <c>security</c> commands the service runs, for one server: find and delete act on
    /// the first item of the service, and add updates only an item with the same account.
    /// </summary>
    private sealed class FakeKeychain(params (string Account, string Password)[] items)
    {
        public List<(string Account, string Password)> Items { get; } = [.. items];

        public bool RefuseDelete { get; init; }

        public int AddsToRefuse { get; set; }

        public (int ExitCode, string StdOut, string StdErr) Run(string[] args, string? stdin)
        {
            if (stdin != null)
                args = Regex.Matches(stdin, "\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();

            string Option(string name) => args[Array.IndexOf(args, name) + 1];

            switch (args[0])
            {
                case "find-generic-password" when Items.Count > 0:
                    return (0, $"    \"acct\"<blob>=\"{Items[0].Account}\"\n", $"password: \"{Items[0].Password}\"\n");
                case "delete-generic-password" when Items.Count > 0 && !RefuseDelete:
                    Items.RemoveAt(0);
                    return (0, "", "");
                case "add-generic-password" when AddsToRefuse > 0:
                    AddsToRefuse--;
                    return (1, "", "");
                case "add-generic-password":
                    var item = (Option("-a"), Encoding.UTF8.GetString(Convert.FromHexString(Option("-X"))));
                    var same = Items.FindIndex(i => i.Account == item.Item1);
                    if (same < 0) Items.Add(item);
                    else Items[same] = item;
                    return (0, "", "");
                default:
                    return (44, "", "");
            }
        }
    }
}

/// <summary>
/// `planview credential remove` says when it could not remove. In the collection of the other
/// tests that redirect Console.Error, so they never run at once.
/// </summary>
[Collection("EntraInteractiveAuth process-wide state")]
public sealed class CredentialRemoveTests
{
    [Fact]
    public async Task RemoveSaysWhenTheCredentialStayed()
    {
        var realError = Console.Error;
        var realExitCode = Environment.ExitCode;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            await CliRoot.Create(new KeepingCredentialService()).Parse(["credential", "remove", "srv"])
                .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, Environment.ExitCode);
            Assert.Contains("Failed to remove credential for srv", captured.ToString());
        }
        finally
        {
            Console.SetError(realError);
            Environment.ExitCode = realExitCode;
        }
    }

    [Fact]
    public async Task ListSaysWhenTheSessionHasNoCredentialManager()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows lists the Credential Manager");

        var realError = Console.Error;
        var realExitCode = Environment.ExitCode;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
#pragma warning disable CA1416
            // What Windows answers in an SSH session: ERROR_NO_SUCH_LOGON_SESSION.
            var store = new WindowsCredentialService(() => throw new Win32Exception(1312));
#pragma warning restore CA1416

            var code = await CliRoot.Create(store).Parse(["credential", "list"])
                .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, Environment.ExitCode);
            Assert.Equal(0, code);
            Assert.StartsWith("Could not read the Windows Credential Manager: ", captured.ToString());
        }
        finally
        {
            Console.SetError(realError);
            Environment.ExitCode = realExitCode;
        }
    }

    [Theory]
    [InlineData("__proxy__")]
    [InlineData("__PROXY__")]
    public async Task RemoveLeavesTheProxyLogin(string name)
    {
        var realError = Console.Error;
        var realExitCode = Environment.ExitCode;
        var captured = new StringWriter();
        var store = new KeepingCredentialService();
        Console.SetError(captured);
        try
        {
            await CliRoot.Create(store).Parse(["credential", "remove", name])
                .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, Environment.ExitCode);
            Assert.Equal(0, store.Deletes);
            Assert.Contains("is the proxy login of the Performance Studio app", captured.ToString());
        }
        finally
        {
            Console.SetError(realError);
            Environment.ExitCode = realExitCode;
        }
    }

    [Theory]
    [InlineData("__proxy__")]
    [InlineData("__PROXY__")]
    public async Task AddLeavesTheProxyLogin(string name)
    {
        var realError = Console.Error;
        var realExitCode = Environment.ExitCode;
        var captured = new StringWriter();
        var store = new KeepingCredentialService();
        Console.SetError(captured);
        try
        {
            await CliRoot.Create(store).Parse(["credential", "add", name, "--user", "x", "--password", "y"])
                .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, Environment.ExitCode);
            Assert.Equal(0, store.Saves);
            Assert.Contains("is the proxy login of the Performance Studio app", captured.ToString());
        }
        finally
        {
            Console.SetError(realError);
            Environment.ExitCode = realExitCode;
        }
    }

    private sealed class KeepingCredentialService : ICredentialService
    {
        public int Deletes { get; private set; }
        public int Saves { get; private set; }

        public bool SaveCredential(string serverId, string username, string password)
        {
            Saves++;
            return true;
        }

        public (string Username, string Password)? GetCredential(string serverId) => ("sa", "password");

        public bool DeleteCredential(string serverId)
        {
            Deletes++;
            return false;
        }

        public bool CredentialExists(string serverId) => true;
        public bool UpdateCredential(string serverId, string username, string password) => true;
    }
}
