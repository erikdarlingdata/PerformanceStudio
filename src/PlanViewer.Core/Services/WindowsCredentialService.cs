using System.ComponentModel;
using System.Runtime.Versioning;
using Meziantou.Framework.Win32;
using PlanViewer.Core.Interfaces;

namespace PlanViewer.Core.Services;

[SupportedOSPlatform("windows5.1.2600")]
public class WindowsCredentialService : ICredentialService
{
    private const string Prefix = "planview:";

    private readonly Func<IEnumerable<(string ApplicationName, string? UserName)>> _entries;
    private readonly Func<string, (string? UserName, string? Password)?> _read;

    public WindowsCredentialService()
        : this(() => CredentialManager.EnumerateCredentials().Select(c => (c.ApplicationName, c.UserName)))
    {
    }

    /// <summary>
    /// For tests: <paramref name="entries"/> answers in place of the Credential Manager's list, and
    /// <paramref name="read"/> in place of its read of one name.
    /// </summary>
    internal WindowsCredentialService(
        Func<IEnumerable<(string ApplicationName, string? UserName)>> entries,
        Func<string, (string? UserName, string? Password)?>? read = null)
    {
        _entries = entries;
        _read = read ?? ReadFromCredentialManager;
    }

    private static (string? UserName, string? Password)? ReadFromCredentialManager(string applicationName) =>
        CredentialManager.ReadCredential(applicationName) is { } cred ? (cred.UserName, cred.Password) : null;

    /// <summary>
    /// The entry, or null when there is none. Windows refuses the read in a session that has no
    /// Credential Manager, such as an SSH logon.
    /// </summary>
    private (string? UserName, string? Password)? Read(string serverId)
    {
        try
        {
            return _read(Prefix + serverId);
        }
        catch (Win32Exception ex)
        {
            throw new CredentialReadException(
                $"The saved login could not be read from the Windows Credential Manager. {ex.Message}", ex);
        }
    }

    public bool SaveCredential(string serverId, string username, string password)
    {
        try
        {
            CredentialManager.WriteCredential(
                applicationName: Prefix + serverId,
                userName: username,
                secret: password,
                comment: "planview credential",
                persistence: CredentialPersistence.Enterprise);
            return true;
        }
        catch { return false; }
    }

    public (string Username, string Password)? GetCredential(string serverId)
    {
        if (Read(serverId) is not { } cred) return null;
        return (cred.UserName ?? "", cred.Password ?? "");
    }

    public bool DeleteCredential(string serverId)
    {
        try
        {
            CredentialManager.DeleteCredential(Prefix + serverId);
            return true;
        }
        catch { return false; }
    }

    public bool CredentialExists(string serverId)
    {
        return Read(serverId) != null;
    }

    public bool UpdateCredential(string serverId, string username, string password)
    {
        return SaveCredential(serverId, username, password);
    }

    /// <summary>
    /// The server logins planview has in the Windows Credential Manager. The app's proxy login is
    /// not a server, so it is left out.
    /// </summary>
    public IReadOnlyList<(string ServerName, string Username)> ListAll()
    {
        return _entries()
            .Where(c => c.ApplicationName.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(c => (ServerName: c.ApplicationName[Prefix.Length..], Username: c.UserName ?? ""))
            .Where(c => !CredentialServiceFactory.IsProxyId(c.ServerName))
            .ToList();
    }
}
