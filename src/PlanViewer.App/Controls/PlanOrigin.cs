using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;

namespace PlanViewer.App.Controls;

/// <summary>
/// Where a plan came from (#819): the server connection, the credential service that connection
/// opened with, the database, and what was known about the server then. A plan tab keeps this, so
/// a later reconnect or database pick in the session does not move the plan. The connection and
/// its credential service travel together, so a login is never sent to another server.
/// <see cref="ServerFacts"/> is null when they had not been read.
/// </summary>
internal sealed record PlanOrigin(
    ServerConnection Connection,
    ICredentialService Credentials,
    string? Database,
    ServerMetadata? ServerFacts);

public partial class QueryStoreGridControl
{
    /// <summary>What was known about this grid's server when it opened. Set by the session.</summary>
    internal ServerMetadata? ServerFacts { get; set; }

    /// <summary>
    /// Where a plan picked now comes from: this grid's connection and its picker's database.
    /// </summary>
    internal PlanOrigin Origin => new(_serverConnection, _credentialService, _database, ServerFacts);
}

public partial class QueryStoreHistoryControl
{
    /// <summary>The origin of the grid this History was opened from, as it was then.</summary>
    internal PlanOrigin? Origin { get; set; }
}

public partial class PlanViewerControl
{
    /// <summary>When this app captured the plan, in local time. Null for a plan it did not capture.</summary>
    internal System.DateTime? CapturedAt { get; set; }

    /// <summary>
    /// Where this tab's plan came from. Null for a standalone tab, and in a session only for a
    /// plan opened while the session had no connection.
    /// </summary>
    internal PlanOrigin? Origin { get; set; }
}
