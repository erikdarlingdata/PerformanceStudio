using System;
using System.IO;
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

        if (obj["proxy_mode"]?.GetValue<string>() is { } modeStr &&
            Enum.TryParse<ProxyMode>(modeStr, ignoreCase: true, out var mode))
        {
            s.Mode = mode;
        }
        s.Address = obj["proxy_address"]?.GetValue<string>() ?? "";
        s.Username = obj["proxy_username"]?.GetValue<string>() ?? "";
        s.Password = StoredPassword();

        return s;
    }

    private static string StoredPassword()
    {
        try
        {
            return CredentialServiceFactory.Create().GetCredential(CredentialServerId)?.Password ?? "";
        }
        catch
        {
            // Credential store unavailable — leave password empty.
            return "";
        }
    }

    /// <summary>
    /// Writes the proxy keys and, when <see cref="TouchCredential"/> is set, the stored password.
    ///
    /// <para>The stored password goes to whatever address is in the file, so the two are kept
    /// together. A password is written with all three keys, the ones it was typed beside. An
    /// address is not changed under a password that was saved after <paramref name="loaded"/> was
    /// read. Both writes are made under the settings save lock.</para>
    /// </summary>
    /// <param name="loaded">
    /// What the caller read before its changes. Only the keys that differ from it are written, so
    /// the others keep what another copy saved since. Null writes all three.
    /// </param>
    /// <exception cref="IOException">
    /// The settings file could not be read, or the address was not saved because the stored
    /// password is a new one.
    /// </exception>
    public void Save(ProxySettings? loaded = null)
    {
        var from = TouchCredential ? null : loaded;

        SettingsFile.Update(
            o =>
            {
                if (from != null && Address != from.Address
                    && StoredPassword() is { Length: > 0 } stored && stored != from.Password)
                {
                    throw new IOException("The proxy address was not saved, because another copy of " +
                        "Performance Studio saved a new proxy password. Close Settings, open it again " +
                        "and change the address.");
                }

                if (from == null || Mode != from.Mode)
                    o["proxy_mode"] = Mode.ToString().ToLowerInvariant();
                if (from == null || Address != from.Address)
                    o["proxy_address"] = Address;
                if (from == null || Username != from.Username)
                    o["proxy_username"] = Username;
            },
            afterWrite: TouchCredential ? SaveCredential : null);
    }

    private void SaveCredential()
    {
        try
        {
            var svc = CredentialServiceFactory.Create();
            if (string.IsNullOrEmpty(Password))
                svc.DeleteCredential(CredentialServerId);
            else
                svc.SaveCredential(CredentialServerId, Username, Password);
        }
        catch
        {
            // Credential store unavailable — password not persisted.
        }
    }
}
