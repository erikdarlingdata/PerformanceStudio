using System.Runtime.Versioning;
using Meziantou.Framework.Win32;
using PlanViewer.Core.Interfaces;

namespace PlanViewer.Core.Services;

[SupportedOSPlatform("windows5.1.2600")]
public class WindowsCredentialService : ICredentialService
{
    private const string Prefix = "planview:";

    private readonly Func<IEnumerable<(string ApplicationName, string? UserName)>> _entries;

    public WindowsCredentialService() =>
        _entries = () => CredentialManager.EnumerateCredentials().Select(c => (c.ApplicationName, c.UserName));

    /// <summary>For tests: <paramref name="entries"/> answers in place of the Credential Manager's list.</summary>
    internal WindowsCredentialService(Func<IEnumerable<(string ApplicationName, string? UserName)>> entries) =>
        _entries = entries;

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
        var cred = CredentialManager.ReadCredential(Prefix + serverId);
        if (cred == null) return null;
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
        return CredentialManager.ReadCredential(Prefix + serverId) != null;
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
            .Where(c => !c.ServerName.Equals(CredentialServiceFactory.ProxyCredentialId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
