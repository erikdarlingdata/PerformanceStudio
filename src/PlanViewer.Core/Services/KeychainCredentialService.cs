using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PlanViewer.Core.Interfaces;

namespace PlanViewer.Core.Services;

/// <summary>
/// macOS Keychain implementation of ICredentialService.
/// Shells out to /usr/bin/security for generic-password operations. A save sends its command
/// to <c>security -i</c> on stdin, so the password is never in a process's argument list.
///
/// <para>Calling the Security framework directly would also keep it off the command line, but
/// the keychain lets only the app that created an item read its password without asking. Every
/// item saved so far was created by /usr/bin/security, so reading them from this process would
/// show a keychain prompt for each one. Staying with /usr/bin/security keeps both old and new
/// items readable without a prompt.</para>
/// </summary>
public class KeychainCredentialService : ICredentialService
{
    private const string ServicePrefix = "PlanViewer";
    private const string DefaultSecurityPath = "/usr/bin/security";

    // `security -i` reads each line into a 4096-byte buffer and runs whatever doesn't fit as a
    // separate command. 4094 bytes plus the newline is the longest line it reads whole.
    private const int MaxInteractiveLineBytes = 4094;

    // More than the number of logins one server is likely to have collected.
    private const int MaxItemsPerService = 20;

    private readonly string? _keychainPath;
    private readonly string _securityPath = DefaultSecurityPath;

    private readonly Func<string[], string?, (int ExitCode, string StdOut, string StdErr)> _run;

    public KeychainCredentialService() => _run = RunProcess;

    /// <summary>For tests on any platform: <paramref name="run"/> answers in place of <c>security</c>.</summary>
    internal KeychainCredentialService(Func<string[], string?, (int ExitCode, string StdOut, string StdErr)> run) =>
        _run = run;

    /// <summary>
    /// For tests: works in one keychain file instead of the user's default keychain, and runs
    /// <paramref name="securityPath"/> in place of /usr/bin/security.
    /// </summary>
    internal KeychainCredentialService(string keychainPath, string securityPath = DefaultSecurityPath)
    {
        _keychainPath = keychainPath;
        _securityPath = securityPath;
        _run = RunProcess;
    }

    private static string ServiceName(string serverId) => $"{ServicePrefix}:{serverId}";

    /// <summary>
    /// Stores the login before any other item of the server is removed, so a refused save leaves
    /// the earlier login as it was. An item for the same account is updated in the keychain it is
    /// in, which need not be the default one.
    /// <para>One case differs: without the keychain's list, the items are found one at a time. When a
    /// later one cannot be removed, the save fails and the earlier ones are gone.</para>
    /// </summary>
    public bool SaveCredential(string serverId, string username, string password)
    {
        var listed = Items(serverId);
        var earlier = listed ?? FoundItem(serverId);
        var same = earlier.FirstOrDefault(i => i.Account == username);

        var line = AddLine(serverId, username, password, same?.Keychain ?? _keychainPath);
        if (line == null || RunSecurity(["-i"], stdin: line).ExitCode != 0) return false;

        if (listed == null)
            return RemoveUntilRead(serverId, username, password, updated: same != null);

        /* Reads search by service alone, so an item for another account has to go. The one that
           reads find goes last: if one stays, the earlier login is still the one in use. */
        foreach (var item in earlier.Where(i => i != same).Reverse())
        {
            if (RemoveItem(serverId, item)) continue;
            if (same != null) break;

            RemoveItem(serverId, new KeychainItem(_keychainPath, username));
            return false;
        }

        // An item that stayed, or one that the list did not show, can still be the one in use.
        return GetCredential(serverId) == (username, password);
    }

    /// <summary>
    /// Removes the item that a read finds until that is the new login. For a save without the list
    /// of the items, where each one shows only when the one before it is gone.
    /// </summary>
    /// <param name="updated">The new login replaced the password of an item that was there.</param>
    private bool RemoveUntilRead(string serverId, string username, string password, bool updated)
    {
        for (var removed = 0; removed <= MaxItemsPerService; removed++)
        {
            var read = GetCredential(serverId);
            if (read == (username, password)) return true;

            // A password that cannot be read does not say that the item is an old one.
            if (read == null || FoundItem(serverId) is not [var item] || !RemoveItem(serverId, item))
                break;
        }

        if (!updated)
            RemoveItem(serverId, new KeychainItem(_keychainPath, username));
        return false;
    }

    /// <summary>One item of a server. The keychain is null for the user's default one.</summary>
    private sealed record KeychainItem(string? Keychain, string Account);

    /// <summary>The server's items in every keychain, in the order in which a read finds them. Null
    /// when the keychain does not give the list.</summary>
    private List<KeychainItem>? Items(string serverId)
    {
        var (exitCode, output, _) = RunSecurity(Command("dump-keychain"));
        return exitCode == 0 ? ItemsIn(output, serverId) : null;
    }

    /// <summary>The one item that a read finds, or none.</summary>
    private List<KeychainItem> FoundItem(string serverId) =>
        ItemsIn(RunSecurity(Command("find-generic-password", "-s", ServiceName(serverId))).StdOut, serverId);

    private static List<KeychainItem> ItemsIn(string output, string serverId) =>
        Entries(output)
            .Where(e => e.Service == ServiceName(serverId))
            .Select(e => new KeychainItem(e.Keychain, e.Account))
            .ToList();

    private bool RemoveItem(string serverId, KeychainItem item)
    {
        string[] args = ["delete-generic-password", "-s", ServiceName(serverId), "-a", item.Account];
        return RunSecurity(item.Keychain == null ? args : [.. args, item.Keychain]).ExitCode == 0;
    }

    /// <summary>The generic password items in what <c>security</c> printed that have an account.</summary>
    private static IEnumerable<(string? Keychain, string Service, string Account)> Entries(string output)
    {
        foreach (var entry in Regex.Split(output, "^keychain: ", RegexOptions.Multiline))
        {
            if (ReadAttribute(entry, "svce") is { } service && ReadAccount(entry) is { } account)
                yield return (DecodePrintedValue(entry.Split('\n')[0].TrimEnd()), service, account);
        }
    }

    /// <summary>The line that adds the item, or null when it can't be sent intact.</summary>
    private static string? AddLine(string serverId, string username, string password, string? keychain)
    {
        // -X takes the password as hex, so it needs no quoting whatever characters it holds.
        string[] args =
        [
            "add-generic-password",
            "-s", ServiceName(serverId),
            "-a", username,
            "-X", Convert.ToHexStringLower(Encoding.UTF8.GetBytes(password)),
            "-U"
        ];
        return InteractiveLine(keychain == null ? args : [.. args, keychain]);
    }

    public (string Username, string Password)? GetCredential(string serverId)
    {
        // -g prints the attributes on stdout and the password on stderr, in a form that
        // decodes exactly. -w prints hex for a password with any byte outside printable ASCII,
        // with nothing to tell it apart from a password that is itself hex digits.
        var (exitCode, stdout, stderr) = RunSecurity(Command("find-generic-password", "-g", "-s", ServiceName(serverId)));
        if (exitCode != 0) return null;

        var username = ReadAccount(stdout);
        if (username == null) return null;

        var match = Regex.Match(stderr, "^password: (.*)$", RegexOptions.Multiline);
        var password = match.Success ? DecodePrintedValue(match.Groups[1].Value) : null;
        if (password == null) return null;

        return (username, password);
    }

    /// <summary>Removes every item for the server. True when there was one and none is left.</summary>
    public bool DeleteCredential(string serverId) =>
        RemoveItems(serverId) > 0 && !CredentialExists(serverId);

    /// <summary>
    /// Deletes the server's items one at a time, as <c>security</c> does, until there is no
    /// more to delete. Returns how many were deleted.
    /// </summary>
    private int RemoveItems(string serverId)
    {
        var removed = 0;
        while (removed < MaxItemsPerService &&
            RunSecurity(Command("delete-generic-password", "-s", ServiceName(serverId))).ExitCode == 0)
        {
            removed++;
        }

        return removed;
    }

    public bool CredentialExists(string serverId)
    {
        var (exitCode, _, _) = RunSecurity(Command("find-generic-password", "-s", ServiceName(serverId)));
        return exitCode == 0;
    }

    public bool UpdateCredential(string serverId, string username, string password) =>
        SaveCredential(serverId, username, password);

    /// <summary>
    /// The server logins PlanViewer has in the macOS Keychain. The app's proxy login is not a
    /// server, so it is left out.
    /// </summary>
    public IReadOnlyList<(string ServerName, string Username)> ListAll()
    {
        var (exitCode, output, _) = RunSecurity(Command("dump-keychain"));
        if (exitCode != 0) return [];

        var results = new List<(string, string)>();
        foreach (var (_, service, account) in Entries(output))
        {
            if (!service.StartsWith(ServicePrefix + ":", StringComparison.Ordinal)) continue;

            var server = service[(ServicePrefix.Length + 1)..];
            if (CredentialServiceFactory.IsProxyId(server)) continue;

            results.Add((server, account));
        }

        return results;
    }

    /// <summary>The command's arguments, followed by the keychain file when there is one.</summary>
    private string[] Command(params string[] args) =>
        _keychainPath == null ? args : [.. args, _keychainPath];

    /// <summary>
    /// Joins a command into one line for <c>security -i</c>, or returns null when it can't be
    /// sent intact. Each argument is double-quoted with <c>\</c> before any backslash or quote,
    /// which is how <c>security</c> splits an interactive line. A newline would end the
    /// command early and a NUL would cut the argument short.
    /// </summary>
    private static string? InteractiveLine(IEnumerable<string> args)
    {
        var line = new StringBuilder();
        foreach (var arg in args)
        {
            if (arg.Contains('\n') || arg.Contains('\0')) return null;

            if (line.Length > 0) line.Append(' ');
            line.Append('"').Append(arg.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
        }

        var text = line.ToString();
        return Encoding.UTF8.GetByteCount(text) <= MaxInteractiveLineBytes ? text : null;
    }

    /// <summary>The account. An item saved with an empty one is printed as having none.</summary>
    private static string? ReadAccount(string output) =>
        Regex.IsMatch(output, "^\\s*\"acct\"<blob>=<NULL>\\s*$", RegexOptions.Multiline)
            ? ""
            : ReadAttribute(output, "acct");

    private static string? ReadAttribute(string output, string name)
    {
        var match = Regex.Match(output, $"^\\s*\"{name}\"<blob>=(.*)$", RegexOptions.Multiline);
        return match.Success ? DecodePrintedValue(match.Groups[1].Value) : null;
    }

    /// <summary>
    /// Decodes a value as <c>security</c> prints it: <c>"text"</c> when every byte is printable
    /// ASCII other than a backslash, otherwise <c>0x</c> and the bytes in hex, then an escaped
    /// copy that is ignored here. An empty value prints as nothing. Returns null for anything
    /// else, such as <c>&lt;NULL&gt;</c> for a missing attribute.
    /// </summary>
    private static string? DecodePrintedValue(string printed)
    {
        if (printed.Length == 0) return "";

        if (printed.StartsWith("0x", StringComparison.Ordinal))
        {
            var end = printed.IndexOf(' ');
            var hex = end < 0 ? printed[2..] : printed[2..end];
            try { return Encoding.UTF8.GetString(Convert.FromHexString(hex)); }
            catch (FormatException) { return null; }
        }

        if (printed.Length >= 2 && printed[0] == '"' && printed[^1] == '"')
            return printed[1..^1];

        return null;
    }

    private (int ExitCode, string StdOut, string StdErr) RunSecurity(string[] args, string? stdin = null) =>
        _run(args, stdin);

    private (int ExitCode, string StdOut, string StdErr) RunProcess(string[] args, string? stdin)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _securityPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi);
        if (process == null) return (-1, string.Empty, string.Empty);

        // Read both streams concurrently. Doing stderr synchronously while stdout is
        // async can deadlock if stderr fills its pipe buffer before the process exits
        // (reproduces on `security dump-keychain` with large keychains).
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (stdin != null)
            process.StandardInput.Write(stdin + "\n");
        process.StandardInput.Close();

        process.WaitForExit();
        Task.WaitAll(stdoutTask, stderrTask);

        return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
    }
}
