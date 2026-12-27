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
        var keychain = new FakeKeychain(("sa", "one")) { KeepsAccount = "sa" };
        var service = new KeychainCredentialService(keychain.Run);

        Assert.False(service.DeleteCredential("srv"));
        Assert.False(service.SaveCredential("srv", "app", "two"));
        Assert.Equal([("sa", "one")], keychain.Items);
    }

    [Fact]
    public void ASaveThatCannotRemoveOneEarlierItemLeavesTheLoginInUse()
    {
        var keychain = new FakeKeychain(("sa", "one"), ("reader", "two")) { KeepsAccount = "reader" };
        var service = new KeychainCredentialService(keychain.Run);

        Assert.False(service.SaveCredential("srv", "app", "three"));

        Assert.Equal(("sa", "one"), service.GetCredential("srv"));
    }

    /// <summary>A proxy login can have no user name, and changing it leaves one item.</summary>
    [Fact]
    public void ALoginWithNoUserNameIsReadAndReplaced()
    {
        var keychain = new FakeKeychain();
        var service = new KeychainCredentialService(keychain.Run);

        Assert.True(service.SaveCredential("srv", "", "one"));
        Assert.Equal(("", "one"), service.GetCredential("srv"));
        Assert.True(service.SaveCredential("srv", "sa", "two"));

        Assert.Equal([("sa", "two")], keychain.Items);
    }

    /// <summary>The other items show only one at a time, so no save can promise to put them back.</summary>
    [Theory]
    [InlineData("app", 1)]
    [InlineData("app", 2)]
    [InlineData("user2", 2)]
    [InlineData("app", 21)]
    public void ASaveForAnotherAccountWithoutTheKeychainsListChangesNothing(string account, int items)
    {
        var accounts = Enumerable.Range(1, items).Select(n => ($"user{n}", "old")).ToArray();
        var keychain = new FakeKeychain(accounts) { RefusesTheList = true };
        var service = new KeychainCredentialService(keychain.Run);

        var error = Assert.Throws<InvalidOperationException>(() => service.SaveCredential("srv", account, "new"));

        Assert.Contains("PlanViewer:srv", error.Message);
        Assert.Equal(accounts, keychain.Items);
        Assert.Equal(("user1", "old"), service.GetCredential("srv"));
    }

    [Fact]
    public void AFirstSaveWithoutTheKeychainsListIsStored()
    {
        var keychain = new FakeKeychain { RefusesTheList = true };

        Assert.True(new KeychainCredentialService(keychain.Run).SaveCredential("srv", "app", "one"));

        Assert.Equal([("app", "one")], keychain.Items);
    }

    /// <summary>A password that reads back differently fails the save and removes no login.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewPasswordForTheLoginInUseWithoutTheKeychainsListRemovesNothing(bool readsBackWrong)
    {
        var keychain = new FakeKeychain(("sa", "one"), ("reader", "two"))
        {
            RefusesTheList = true,
            ReadsBackWrong = readsBackWrong,
        };

        Assert.Equal(!readsBackWrong, new KeychainCredentialService(keychain.Run).SaveCredential("srv", "sa", "three"));

        Assert.Equal([("sa", "three"), ("reader", "two")], keychain.Items);
    }

    /// <summary>The item is in an unlocked keychain and the default one refuses every write.</summary>
    [Theory]
    [InlineData("sa", true)]
    [InlineData("app", false)]
    public void ADefaultKeychainThatRefusesWritesCostsNoLogin(string account, bool saved)
    {
        var keychain = new FakeKeychain { RefusesAddsTo = FakeKeychain.Default };
        keychain.Add("/other.keychain-db", "sa", "one");
        var service = new KeychainCredentialService(keychain.Run);

        Assert.Equal(saved, service.SaveCredential("srv", account, "two"));

        Assert.Equal([("sa", saved ? "two" : "one")], keychain.Items);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AServerWithMoreThanTwentyAccountsLosesNoneToAFailedSave(int addsToRefuse)
    {
        var accounts = Enumerable.Range(1, 25).Select(n => ($"user{n}", "old")).ToArray();
        var keychain = new FakeKeychain(accounts) { AddsToRefuse = addsToRefuse };
        var service = new KeychainCredentialService(keychain.Run);

        var saved = service.SaveCredential("srv", "app", "new");

        Assert.Equal(addsToRefuse == 0, saved);
        Assert.Equal(saved ? [("app", "new")] : accounts, keychain.Items);
    }

    [Fact]
    public void AKeychainAddThatFailsLeavesTheEarlierLogin()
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
    /// The <c>security</c> commands the service runs, for one server: find and delete act on the
    /// first item that matches, and add updates only an item with the same account in the same
    /// keychain. A command that names no keychain searches them all, and adds to the default one.
    /// </summary>
    private sealed class FakeKeychain
    {
        public const string Default = "/login.keychain-db";

        private readonly List<(string Keychain, string Account, string Password)> _items = [];

        public FakeKeychain(params (string Account, string Password)[] items)
        {
            foreach (var (account, password) in items)
                Add(Default, account, password);
        }

        public void Add(string keychain, string account, string password) =>
            _items.Add((keychain, account, password));

        public List<(string Account, string Password)> Items =>
            _items.Select(i => (i.Account, i.Password)).ToList();

        /// <summary>An account whose item cannot be deleted.</summary>
        public string? KeepsAccount { get; init; }

        public string? RefusesAddsTo { get; init; }

        public bool RefusesTheList { get; init; }

        /// <summary>A read gives another password than the one that is stored.</summary>
        public bool ReadsBackWrong { get; init; }

        public int AddsToRefuse { get; set; }

        public (int ExitCode, string StdOut, string StdErr) Run(string[] args, string? stdin)
        {
            if (stdin != null)
                args = Regex.Matches(stdin, "\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();

            string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var at ? args[at + 1] : null;

            var keychain = args.FirstOrDefault(a => a.EndsWith(".keychain-db", StringComparison.Ordinal));
            var found = _items.FindIndex(i =>
                (keychain == null || i.Keychain == keychain) && (Option("-a") is not { } a || i.Account == a));

            switch (args[0])
            {
                case "dump-keychain" when !RefusesTheList:
                    return (0, string.Concat(_items.Select(Printed)), "");
                case "find-generic-password" when found >= 0:
                    return (0, Printed(_items[found]), $"password: \"{_items[found].Password}{(ReadsBackWrong ? "?" : "")}\"\n");
                case "delete-generic-password" when found >= 0 && _items[found].Account != KeepsAccount:
                    _items.RemoveAt(found);
                    return (0, "", "");
                case "add-generic-password" when AddsToRefuse > 0:
                    AddsToRefuse--;
                    return (1, "", "");
                case "add-generic-password" when (keychain ?? Default) != RefusesAddsTo:
                    var item = (Keychain: keychain ?? Default, Account: Option("-a")!,
                        Password: Encoding.UTF8.GetString(Convert.FromHexString(Option("-X")!)));
                    var same = _items.FindIndex(i => i.Keychain == item.Keychain && i.Account == item.Account);
                    if (same < 0) _items.Add(item);
                    else _items[same] = item;
                    return (0, "", "");
                default:
                    return (44, "", "");
            }
        }

        private static string Printed((string Keychain, string Account, string Password) item) =>
            $"keychain: \"{item.Keychain}\"\nclass: \"genp\"\nattributes:\n" +
            $"    \"acct\"<blob>={(item.Account.Length > 0 ? $"\"{item.Account}\"" : "<NULL>")}\n" +
            $"    \"svce\"<blob>=\"PlanViewer:srv\"\n";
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

    [Fact]
    public async Task AddSaysWhyTheStoreRefused()
    {
        var realError = Console.Error;
        var realExitCode = Environment.ExitCode;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            var store = new KeepingCredentialService { Refusal = "PlanViewer:srv" };
            await CliRoot.Create(store).Parse(["credential", "add", "srv", "--user", "x", "--password", "y"])
                .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, Environment.ExitCode);
            Assert.Contains("PlanViewer:srv", captured.ToString());
            Assert.DoesNotContain(nameof(InvalidOperationException), captured.ToString());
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
        public string? Refusal { get; init; }

        public bool SaveCredential(string serverId, string username, string password)
        {
            Saves++;
            return Refusal == null ? true : throw new InvalidOperationException(Refusal);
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
