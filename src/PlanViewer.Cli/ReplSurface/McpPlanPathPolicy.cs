using Repl.Mcp;

namespace PlanViewer.Cli.ReplSurface;

internal static class McpPlanPathPolicy
{
    internal const string RefusedMessage = "Plan path is outside the allowed roots or does not exist.";

    private static readonly TimeSpan DefaultRootsTimeout = TimeSpan.FromSeconds(5);

    public static async ValueTask<McpAuthorizedPlanFile> OpenAsync(
        string path,
        IMcpClientRoots clientRoots,
        CancellationToken cancellationToken,
        TimeSpan? rootsTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(clientRoots);

        var timeout = rootsTimeout ?? DefaultRootsTimeout;
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(rootsTimeout), "The client-roots timeout must be positive.");
        var roots = await GetEffectiveRootsAsync(clientRoots, timeout, cancellationToken).ConfigureAwait(false);
        var candidates = Path.IsPathFullyQualified(path)
            ? [path]
            : roots.Select(root => Path.Combine(root.Spellings[0], path));

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string lexicalPath;
            try
            {
                lexicalPath = Path.GetFullPath(candidate);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException)
            {
                continue;
            }

            // Never probe an absolute pathname until lexical containment has been established.
            // This check only refuses early. The opened handle's path decides, below.
            if (!roots.Any(root => root.Spellings.Any(spelling => IsWithinRoot(lexicalPath, spelling))) ||
                (OperatingSystem.IsWindows() && ContainsWindowsAlternateDataStream(lexicalPath)) ||
                !Path.GetExtension(lexicalPath).Equals(".sqlplan", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FileStream? stream = null;
            try
            {
                stream = new FileStream(
                    lexicalPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var openedPath = OpenedFilePathResolver.GetFinalPath(stream);
                if ((OperatingSystem.IsWindows() && ContainsWindowsAlternateDataStream(openedPath)) ||
                    !Path.GetExtension(openedPath).Equals(".sqlplan", StringComparison.OrdinalIgnoreCase) ||
                    !roots.Any(root => IsWithinRoot(openedPath, root.FinalPath)))
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                return new McpAuthorizedPlanFile(stream, Path.GetFileName(openedPath));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (stream is not null)
                    await stream.DisposeAsync().ConfigureAwait(false);
            }
        }

        throw new UnauthorizedAccessException(RefusedMessage);
    }

    private static async ValueTask<IReadOnlyList<PlanRoot>> GetEffectiveRootsAsync(
        IMcpClientRoots clientRoots,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!clientRoots.IsSupported && !clientRoots.HasSoftRoots)
            return [ResolveRoot(Directory.GetCurrentDirectory())];

        IReadOnlyList<McpClientRoot> advertisedRoots;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            advertisedRoots = await clientRoots.GetAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Not UnauthorizedAccessException: no path was looked at, so the caller must not be told
            // that this one was refused.
            throw new TimeoutException("Timed out waiting for the MCP client to list its roots.", exception);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // No path was looked at here either.
            throw new McpClientRootsUnavailableException(exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var roots = advertisedRoots
            .Where(root => root.Uri.IsAbsoluteUri && root.Uri.IsFile)
            .Select(root => TryResolveRoot(root.Uri))
            .OfType<PlanRoot>()
            .ToList();
        if (roots.Count == 0)
            throw new UnauthorizedAccessException("The client did not advertise a usable file root.");
        return roots;
    }

    private static PlanRoot? TryResolveRoot(Uri uri)
    {
        if (HasEncodedParentSegment(uri.OriginalString))
            return null;

        try
        {
            return ResolveRoot(GetAdvertisedPath(uri.LocalPath, OperatingSystem.IsWindows()));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Uri compresses "%2E%2E" and "..%2F" as it parses, so such a root would name a folder above the
    // one it spells. A folder name can hold neither, so the root is not used.
    private static bool HasEncodedParentSegment(string uri) =>
        uri.Split('/', '\\').Any(segment =>
        {
            var decoded = Uri.UnescapeDataString(segment);
            return decoded != segment && decoded.Split('/', '\\').Contains("..");
        });

    // Some clients send the drive colon encoded (file:///c%3A/...). Uri decodes it but then keeps the
    // slash in front of the drive letter. LocalPath is already decoded, so nothing is decoded again.
    internal static string GetAdvertisedPath(string localPath, bool isWindows) =>
        isWindows && localPath is ['/', var drive, ':', '/', ..] && char.IsAsciiLetter(drive)
            ? localPath[1..]
            : localPath;

    private static PlanRoot ResolveRoot(string path)
    {
        var advertised = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && IsWindowsDevicePath(advertised))
            throw new IOException("A device path cannot be a root.");
        if (!Directory.Exists(advertised))
            throw new DirectoryNotFoundException("Root directory does not exist.");

        var finalPath = OpenedFilePathResolver.GetDirectoryFinalPath(advertised);
        return new PlanRoot(finalPath, GetRootSpellings(advertised, finalPath));
    }

    // The ways a requested path may spell a root, the advertised one first. A root behind a link can
    // also be named by where the link goes, but never by a UNC path the client did not advertise: a
    // mapped drive's final path is such a share.
    internal static IReadOnlyList<string> GetRootSpellings(string advertised, string finalPath) =>
        finalPath.StartsWith(@"\\", StringComparison.Ordinal) ||
        finalPath.Equals(advertised, StringComparison.Ordinal)
            ? [advertised]
            : [advertised, finalPath];

    private static bool IsWindowsDevicePath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal);

    private static bool IsWithinRoot(string candidate, string root)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        var rootPrefix = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootPrefix, PathComparisonKind);
    }

    internal static bool ContainsWindowsAlternateDataStream(string path)
    {
        var start = path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' ? 2 : 0;
        return path.AsSpan(start).Contains(':');
    }

    private static StringComparison PathComparisonKind =>
        GetPathComparisonForPlatform(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    // Windows and default macOS volumes are case-insensitive. Linux remains ordinal;
    // case-sensitive Windows/macOS configurations are outside this pilot's scope.
    internal static StringComparison GetPathComparisonForPlatform(bool isWindows, bool isMacOS) =>
        isWindows || isMacOS
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
}

/// <summary>
/// The client did not give its roots, so nothing is opened. Its own type, so that the answer does not
/// say the path was refused.
/// </summary>
internal sealed class McpClientRootsUnavailableException(Exception innerException)
    : Exception("Could not read the MCP client's roots.", innerException);

/// <summary>
/// One root: the kernel's path for the folder, which an opened file must be inside, and the ways a
/// request may spell it, which only decide whether a path is opened at all.
/// </summary>
internal sealed record PlanRoot(string FinalPath, IReadOnlyList<string> Spellings);

internal sealed class McpAuthorizedPlanFile(FileStream stream, string label) : IAsyncDisposable
{
    public FileStream Stream { get; } = stream;
    public string Label { get; } = label;

    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}
