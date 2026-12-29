namespace PlanViewer.Core.Interfaces;

public interface ICredentialService
{
    bool SaveCredential(string serverId, string username, string password);

    /// <summary>The login, or null when none is saved.</summary>
    /// <exception cref="CredentialReadException">The store could not be read.</exception>
    (string Username, string Password)? GetCredential(string serverId);

    bool DeleteCredential(string serverId);

    /// <summary>Whether a login is saved.</summary>
    /// <exception cref="CredentialReadException">The store could not be read.</exception>
    bool CredentialExists(string serverId);

    bool UpdateCredential(string serverId, string username, string password);
}
