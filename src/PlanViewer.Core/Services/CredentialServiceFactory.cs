using PlanViewer.Core.Interfaces;

namespace PlanViewer.Core.Services;

public static class CredentialServiceFactory
{
    /// <summary>
    /// The store id the desktop app keeps its proxy login under. It is not a server, so
    /// <c>planview credential</c> does not list it or remove it.
    /// </summary>
    public const string ProxyCredentialId = "__proxy__";

    /// <summary>
    /// Whether <paramref name="serverId"/> is the reserved name of the proxy login, in any letter case:
    /// the Windows store takes __PROXY__ for the same entry.
    /// </summary>
    public static bool IsProxyId(string serverId) =>
        serverId.Equals(ProxyCredentialId, StringComparison.OrdinalIgnoreCase);

    private static ICredentialService? _testHostService;

    // One for the process: with no system store, a login saved through one Create() is read
    // back through another.
    private static readonly InMemoryCredentialService ProcessStore = new();

    /// <summary>
    /// Sends every credential read and write to one in-memory store for the test host.
    ///
    /// <para>Without this, a test that reaches any save path touching credentials operates on the
    /// developer's real Windows Credential Manager — reading their stored passwords, and deleting
    /// one outright if the code decides a blank field means "remove it". The settings JSON is
    /// already redirected for the same reason; this closes the other half, so test safety here is
    /// a property of the harness rather than of nobody having written that test yet.</para>
    ///
    /// <para>One shared instance, so a save and a later load inside a run agree with each other.
    /// Never called by the app: when it is not called, <see cref="Create"/> resolves by platform
    /// exactly as before.</para>
    /// </summary>
    /// <param name="store">A store to use instead, such as one that refuses a save.</param>
    internal static void UseInMemoryForTestHost(ICredentialService? store = null) =>
        _testHostService = store ?? new InMemoryCredentialService();

    public static ICredentialService Create()
    {
        return _testHostService ?? CreateForPlatform(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
    }

    /// <summary><see cref="Create"/> with the platform named, so any platform can test each choice.</summary>
    internal static ICredentialService CreateForPlatform(bool isWindows, bool isMacOS)
    {
        // CA1416: the underlying CredentialManager API declares "windows5.1.2600" (XP+);
        // .NET 10 won't run on anything below Windows 10, so OperatingSystem.IsWindows() is sufficient.
#pragma warning disable CA1416
        if (isWindows)
            return new WindowsCredentialService();
#pragma warning restore CA1416

        if (isMacOS)
            return new KeychainCredentialService();

        // Linux and other platforms: use in-memory storage (credentials not persisted across sessions)
        return ProcessStore;
    }
}
