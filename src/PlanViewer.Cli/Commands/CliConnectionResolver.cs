using System;
using System.CommandLine;
using System.Linq;
using System.Threading.Tasks;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Cli.Commands;

/// <summary>
/// Shared connection/credential resolution for the live-capture CLI commands
/// (analyze --server and querystore), which previously duplicated this logic.
/// </summary>
public static class CliConnectionResolver
{
    private static readonly string[] AuthTypes = ["windows", "sql", "entra"];

    /// <summary>The --auth option of both live commands. A value it does not know is a parse error.</summary>
    public static Option<string?> CreateAuthOption(string description)
    {
        var option = new Option<string?>("--auth") { Description = description };
        option.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<string?>();
            if (value is not null && !AuthTypes.Contains(value.ToLowerInvariant()))
                result.AddError(UnknownAuthMessage(value));
        });
        return option;
    }

    /// <summary>The --trust-cert value, or null when the command line does not have the option.</summary>
    public static bool? ReadTrustCert(ParseResult parseResult, Option<bool> option) =>
        parseResult.GetResult(option) is { Implicit: false } ? parseResult.GetValue(option) : null;

    private static string UnknownAuthMessage(string auth) =>
        $"Unknown auth type: {TerminalText.Safe(auth)}. Use: {string.Join(", ", AuthTypes)}";

    /// <summary>Whether a sign-in chosen with --auth takes a login from --login or a .env file.</summary>
    public static bool UsesLogin(string? auth) =>
        !string.Equals(auth, "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a sign-in chosen with --auth takes a password. With Entra the login is only the user hint.</summary>
    public static bool UsesPassword(string? auth) =>
        auth is null || string.Equals(auth, "sql", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The command line's settings with the gaps filled from the .env file, for both live commands.
    /// False with a line for stderr when the command must stop. Call it before the password is resolved.
    /// </summary>
    public static bool TryFill(
        EnvFile env, ConnectionSettings commandLine, string? auth, string? password, bool passwordStdin,
        ICredentialService? credentialService, out ConnectionSettings settings, out string? refusal)
    {
        settings = commandLine;
        refusal = env.SignInRefusal(commandLine, password is not null || passwordStdin);
        if (refusal is not null)
            return false;

        settings = env.Fill(
            commandLine, UsesLogin(auth), (server, login) => UsesSavedLogin(server, auth, login, credentialService));
        return true;
    }

    /// <summary>
    /// Whether <see cref="BuildConnectionString"/> signs in with a stored credential. When the store
    /// cannot be read, it uses Windows authentication or stops, so the answer is no.
    /// </summary>
    private static bool UsesSavedLogin(string server, string? auth, string? login, ICredentialService? credentialService)
    {
        if (credentialService is null || !UsesPassword(auth) || !string.IsNullOrEmpty(login))
            return false;

        try
        {
            return credentialService.CredentialExists(server);
        }
        catch (CredentialReadException)
        {
            return false;
        }
    }

    /// <summary>
    /// A line for stderr that names the sign-in options from the command line that the --auth value does
    /// not use, or null when it uses them all.
    /// </summary>
    public static string? UnusedOptionsNote(string? auth, string? login, string? password, bool passwordStdin)
    {
        var unused = new[]
        {
            login is not null && !UsesLogin(auth) ? "--login" : null,
            password is not null && !UsesPassword(auth) ? "--password" : null,
            passwordStdin && !UsesPassword(auth) ? "--password-stdin" : null
        }.OfType<string>().ToList();

        return unused.Count == 0
            ? null
            : $"Note: --auth {auth!.ToLowerInvariant()} does not use {string.Join(" or ", unused)}.";
    }

    /// <summary>
    /// A line for stderr for each password option that has no login to go with it, so the sign-in takes
    /// no password. <paramref name="login"/> is the one after a .env file filled it.
    /// </summary>
    public static IEnumerable<string> PasswordWithoutLoginNotes(
        string? auth, string? login, string? password, bool passwordStdin)
    {
        // An --auth value that takes no password gets UnusedOptionsNote instead.
        if (!string.IsNullOrEmpty(login) || !UsesPassword(auth))
            yield break;

        if (password is not null)
            yield return "Note: --password is ignored without --login.";
        if (passwordStdin)
            yield return "Note: --password-stdin is ignored without --login.";
    }

    /// <summary>
    /// A line for stderr when Windows authentication is used because nothing else was given and this
    /// operating system has no credential store, or null. Without a Kerberos ticket the sign-in fails
    /// with an error that does not name the other ways to sign in.
    /// </summary>
    public static string? WindowsFallbackNote(string? auth, string? login, ICredentialService? credentialService) =>
        auth is null && string.IsNullOrEmpty(login) && credentialService is null
            ? "Note: no login was given, so Windows authentication is used. It needs a valid Kerberos ticket. " +
              "For a SQL login, pass --server, --login and --password-stdin, or put PLANVIEW_LOGIN and PLANVIEW_PASSWORD in a .env file."
            : null;

    /// <summary>
    /// The connection string for a live command. --auth decides the sign-in. Without it, a login
    /// means a SQL login, then a stored credential, then Windows authentication. The credential
    /// store is null on an operating system that has none, and only --auth sql with no login is
    /// refused for that. Throws with a message for stderr.
    /// </summary>
    public static string BuildConnectionString(
        string server, string database, string? auth, string? login, string? password,
        bool trustCert, ICredentialService? credentialService, bool multipleActiveResultSets = false)
    {
        var requested = ParseAuth(auth);
        var hasLogin = !string.IsNullOrEmpty(login);

        if (hasLogin && requested is null or AuthenticationTypes.SqlServer)
        {
            return ConnectionHelper.BuildConnectionString(
                server, database, login!, password ?? "", trustCert, multipleActiveResultSets);
        }

        if (credentialService == null && requested == AuthenticationTypes.SqlServer)
            throw new InvalidOperationException("No credentials provided. " + CredentialCommand.NoStoreMessage);

        // Windows and Entra need no stored credential, so an empty store stands in where there is none.
        var store = credentialService ?? new InMemoryCredentialService();
        var connection = BuildServerConnection(server, auth, trustCert, store);

        return requested == AuthenticationTypes.EntraMFA && hasLogin
            ? connection.GetConnectionString(login, null, database)
            : connection.GetConnectionString(store, database);
    }

    /// <summary>The authentication type that --auth names, or null when it was not given.</summary>
    private static string? ParseAuth(string? auth) => auth?.ToLowerInvariant() switch
    {
        null => null,
        "windows" => AuthenticationTypes.Windows,
        "sql" => AuthenticationTypes.SqlServer,
        "entra" => AuthenticationTypes.EntraMFA,
        _ => throw new ArgumentException(UnknownAuthMessage(auth))
    };

    /// <summary>
    /// Builds a ServerConnection from the --auth flag and trust-cert setting,
    /// resolving the auth type and validating that a stored credential exists for
    /// SQL auth. When the store cannot be read, --auth sql is refused with the reason, and no
    /// --auth means Windows authentication with the reason on stderr. On a missing credential it prints guidance, sets a failing exit
    /// code, and throws so the caller can abort.
    /// </summary>
    public static ServerConnection BuildServerConnection(
        string server, string? auth, bool trustCert, ICredentialService credentialService)
    {
        var requested = ParseAuth(auth);
        var hasSavedLogin = false;
        if (requested is null or AuthenticationTypes.SqlServer)
        {
            const string otherWays =
                "For a SQL login, pass --server, --login and --password-stdin, or put PLANVIEW_LOGIN and PLANVIEW_PASSWORD in a .env file.";
            try
            {
                hasSavedLogin = credentialService.CredentialExists(server);
            }
            catch (CredentialReadException ex) when (requested is null)
            {
                Console.Error.WriteLine(TerminalText.Safe(
                    $"Note: {ex.Message} Windows authentication is used instead. {otherWays}"));
            }
            catch (CredentialReadException ex)
            {
                throw new InvalidOperationException($"{ex.Message} {otherWays}", ex);
            }
        }

        var authType = requested ?? (hasSavedLogin ? AuthenticationTypes.SqlServer : AuthenticationTypes.Windows);

        if (authType == AuthenticationTypes.SqlServer && !hasSavedLogin)
        {
            Console.Error.WriteLine($"No credential found for {server}. Run: planview credential add {server} --user <username>");
            Environment.ExitCode = 1;
            throw new InvalidOperationException("No credentials configured");
        }

        /* Interactive Entra auth goes through the Windows WAM broker, which needs a parent window handle to
           own its account picker (issue #425). A CLI has no window to give it, so the connection would fail
           deep inside MSAL with "0xwindow_handle_required" — a message that tells the user nothing about
           what to do. Say it here instead, up front, and name the modes that actually work headless.

           Deliberately not silently substituting another auth mode: picking a different identity than the
           one the operator asked for is worse than refusing. Whether the CLI should grow device-code flow is
           the open question on #425, not something to guess at from here. */
        if (authType == AuthenticationTypes.EntraMFA && !EntraInteractiveAuth.IsSupported)
        {
            Console.Error.WriteLine(
                "Interactive Microsoft Entra MFA (--auth entra) needs a desktop window for the Windows " +
                "account picker, so it cannot run from the CLI.");
            Console.Error.WriteLine(
                "Use the Studio app for interactive sign-in, or a non-interactive identity here: " +
                "--auth sql with a stored credential, or a service principal / managed identity.");
            Environment.ExitCode = 1;
            throw new InvalidOperationException("Interactive Entra authentication is not available headless");
        }

        return new ServerConnection
        {
            Id = server,
            ServerName = server,
            DisplayName = server,
            AuthenticationType = authType,
            TrustServerCertificate = trustCert,
            /* Keep encryption mandatory regardless of --trust-cert, as ConnectionHelper does for a
               direct login. --trust-cert only skips certificate validation (for self-signed certs);
               it must not also make encryption optional and let queries and results cross in plaintext. */
            EncryptMode = "Mandatory"
        };
    }

    /// <summary>
    /// Fetches server metadata for analysis (Rule 38 server context). Non-fatal:
    /// returns null if the fetch fails so analysis can continue without it.
    /// </summary>
    public static async Task<ServerMetadata?> FetchServerMetadataAsync(string connectionString)
    {
        try
        {
            return await ServerMetadataService.FetchServerMetadataAsync(connectionString);
        }
        catch
        {
            // Non-fatal: analysis continues without server context.
            return null;
        }
    }
}
