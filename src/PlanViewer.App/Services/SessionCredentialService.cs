using PlanViewer.Core.Interfaces;

namespace PlanViewer.App.Services;

/// <summary>
/// The credential store as one connection sees it. For its own server it answers from memory with
/// the login the connection opened with, so a session keeps that login until it connects again,
/// even when another connect to the same server stores a different one. A connection that opened
/// without a login answers that there is none. Everything else goes to <see cref="Store"/>.
/// </summary>
public sealed class SessionCredentialService : ICredentialService
{
    private readonly string _serverId;
    private readonly (string Username, string Password)? _login;

    public SessionCredentialService(ICredentialService store, string serverId,
        (string Username, string Password)? login)
    {
        Store = store;
        _serverId = serverId;
        _login = login;
    }

    /// <summary>The store behind this one, which the connection dialog reads and writes.</summary>
    public ICredentialService Store { get; }

    public (string Username, string Password)? GetCredential(string serverId) =>
        serverId == _serverId ? _login : Store.GetCredential(serverId);

    public bool CredentialExists(string serverId) =>
        serverId == _serverId ? _login != null : Store.CredentialExists(serverId);

    public bool SaveCredential(string serverId, string username, string password) =>
        Store.SaveCredential(serverId, username, password);

    public bool DeleteCredential(string serverId) => Store.DeleteCredential(serverId);

    public bool UpdateCredential(string serverId, string username, string password) =>
        Store.UpdateCredential(serverId, username, password);
}
