using System;
using System.IO;
using System.Text.Json.Nodes;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

internal enum ProxyMode
{
    System,
    Manual
}

internal sealed class ProxySettings
{
    private const string CredentialServerId = CredentialServiceFactory.ProxyCredentialId;

    public ProxyMode Mode { get; set; } = ProxyMode.System;
    public string Address { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    /// <summary>Why <see cref="Load"/> could not read the stored password, or null. <see cref="Password"/> is then empty.</summary>
    public string? PasswordError { get; set; }

    /// <summary>
    /// When false, <see cref="Save"/> writes the JSON fields but leaves the stored
    /// credential untouched. Used by the UI to support "leave blank to keep" — the
    /// user shouldn't have to retype the password every time they change a non-secret
    /// field like the proxy address.
    /// </summary>
    public bool TouchCredential { get; set; } = true;

    public static ProxySettings Load()
    {
        var obj = SettingsFile.Read();
        var s = new ProxySettings();

        if (Enum.TryParse<ProxyMode>(Text("proxy_mode"), ignoreCase: true, out var mode))
            s.Mode = mode;
        s.Address = Text("proxy_address");
        s.Username = Text("proxy_username");
        s.Password = StoredPassword(out var error);
        s.PasswordError = error;

        return s;

        // A key edited by hand to another type counts as not set, as in McpSettings.
        string Text(string key) =>
            obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    }

    private static string StoredPassword(out string? error)
    {
        error = null;
        try
        {
            return CredentialServiceFactory.Create().GetCredential(CredentialServerId)?.Password ?? "";
        }
        catch (Exception ex)
        {
            // The store's own message says the same first, so only its cause is added.
            var cause = ex is CredentialReadException { InnerException: { } inner } ? inner : ex;
            error = $"The saved proxy password could not be read. {cause.Message}";
            return "";
        }
    }

    /// <summary>
    /// Writes the stored password, when <see cref="TouchCredential"/> is set, and then the proxy keys.
    ///
    /// <para>The stored password goes to whatever address is in the file, so the two are kept
    /// together. A password is written with all three keys, the ones it was typed beside, and
    /// first: a refused one leaves the file as it was. The save lock and the file are tried before
    /// it, so a file that cannot be written leaves the stored password as it was. An address is not changed under a password
    /// that was saved after <paramref name="loaded"/> was read, or that could not be read then or now. The credential store can wait on
    /// a prompt, so it is never used under the settings save lock.</para>
    /// </summary>
    /// <param name="loaded">
    /// What the caller read before its changes. Only the keys that differ from it are written, so
    /// the others keep what another copy saved since. Null writes all three.
    /// </param>
    /// <param name="passwordSaved">
    /// Called once the stored password is written or removed, before the file is written, which
    /// can still fail.
    /// </param>
    /// <exception cref="IOException">Something was not saved. The message says which part.</exception>
    public void Save(ProxySettings? loaded = null, Action? passwordSaved = null)
    {
        var from = TouchCredential ? null : loaded;

        if (from != null && Address != from.Address)
        {
            var stored = StoredPassword(out var unreadable);

            // With no user name the stored password is never sent, so the address can change.
            if (unreadable != null && Username.Length > 0)
                throw new IOException("The proxy address was not saved. " + unreadable);

            if (stored.Length > 0 && stored != from.Password)
            {
                throw new IOException("The proxy address was not saved, because " + (from.PasswordError == null
                        ? "another copy of Performance Studio saved a new proxy password. "
                        : "the saved proxy password could not be read when Settings opened. ")
                    + "Close Settings, open it again and change the address.");
            }
        }

        var password = "";
        if (TouchCredential)
        {
            UpdateFile(_ => { });
            SaveCredential();
            passwordSaved?.Invoke();
            password = Password.Length > 0
                ? "The proxy password was saved, but the address was not. "
                : "The proxy password was removed, but the address was not changed. ";
        }

        UpdateFile(o =>
        {
            if (from == null || Mode != from.Mode)
                o["proxy_mode"] = Mode.ToString().ToLowerInvariant();
            if (from == null || Address != from.Address)
                o["proxy_address"] = Address;
            if (from == null || Username != from.Username)
                o["proxy_username"] = Username;
        });

        void UpdateFile(Action<JsonObject> change)
        {
            try
            {
                SettingsFile.Update(change);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    password + SettingsFileStore.NotSaved("The proxy settings", SettingsFile.Path, ex), ex);
            }
        }
    }

    private void SaveCredential()
    {
        bool done;
        var reason = "";
        try
        {
            var svc = CredentialServiceFactory.Create();
            // A delete also answers false when there was nothing left to delete.
            done = Password.Length > 0
                ? svc.SaveCredential(CredentialServerId, Username, Password)
                : svc.DeleteCredential(CredentialServerId) || !svc.CredentialExists(CredentialServerId);
        }
        catch (Exception ex)
        {
            done = false;
            reason = " " + ex.Message;
        }

        if (!done)
        {
            throw new IOException((Password.Length > 0
                    ? "The proxy password was not saved, so the other proxy settings were not saved either. "
                    : "The saved proxy password was not removed, so the other proxy settings were not saved either. ")
                + "Check that the system credential store is unlocked and allows saving." + reason);
        }
    }
}
