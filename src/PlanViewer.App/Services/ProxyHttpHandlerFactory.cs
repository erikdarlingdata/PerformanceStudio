using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;

namespace PlanViewer.App.Services;

/// <summary>
/// Builds an <see cref="HttpClientHandler"/> configured from <see cref="ProxySettings"/>.
/// Centralised so the update check and the Velopack downloader share one source of truth.
/// </summary>
internal static class ProxyHttpHandlerFactory
{
    /// <summary>
    /// Builds the proxy for a manual address, or returns false when <see cref="WebProxy"/> cannot
    /// take it. The Settings window asks the same question before it saves one. An address without
    /// a scheme, such as <c>proxy:8080</c>, is read as http.
    /// </summary>
    public static bool TryCreateManualProxy(string address, [NotNullWhen(true)] out WebProxy? proxy)
    {
        try
        {
            proxy = new WebProxy(address);
            return true;
        }
        catch (UriFormatException)
        {
            proxy = null;
            return false;
        }
    }

    /// <summary>
    /// The reason an address is refused. Anything in front of an @ is left out, because it can be
    /// a password typed into the address.
    /// </summary>
    public static string BadAddressMessage(string address) =>
        $"The proxy address \"{address[(address.LastIndexOf('@') + 1)..]}\" is not a valid address. " +
        "Correct it in Settings, under Integrations.";

    /// <exception cref="InvalidOperationException">The manual proxy address cannot be used.</exception>
    public static HttpClientHandler Create(ProxySettings settings)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        if (settings.Mode == ProxyMode.Manual && !string.IsNullOrWhiteSpace(settings.Address))
        {
            /* Refused rather than replaced with the system proxy, which would send the request
               round the proxy the user asked for. */
            if (!TryCreateManualProxy(settings.Address, out var proxy))
            {
                handler.Dispose();
                throw new InvalidOperationException(BadAddressMessage(settings.Address));
            }

            proxy.Credentials = string.IsNullOrEmpty(settings.Username)
                ? CredentialCache.DefaultNetworkCredentials
                : new NetworkCredential(settings.Username, settings.Password);

            handler.UseProxy = true;
            handler.Proxy = proxy;
            handler.PreAuthenticate = true;
        }
        else
        {
            // System / auto-discovered proxy — most corporate setups need default
            // Windows credentials sent for NTLM/Negotiate. This is the cheap fix
            // that solves auto-detected proxies without any UI.
            handler.UseProxy = true;
            try
            {
                handler.Proxy = WebRequest.GetSystemWebProxy();
            }
            catch
            {
                // GetSystemWebProxy can throw on some Linux configs — fall back to
                // HttpClient's default proxy resolution.
            }
            handler.DefaultProxyCredentials = CredentialCache.DefaultNetworkCredentials;
            handler.PreAuthenticate = true;
        }

        return handler;
    }
}
