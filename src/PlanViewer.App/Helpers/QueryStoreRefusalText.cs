namespace PlanViewer.App.Helpers;

/// <summary>What the grid and the session say when a database's Query Store cannot be read.</summary>
internal static class QueryStoreRefusalText
{
    /// <param name="database">Null where the message is about the session's own database.</param>
    /// <param name="state">Null or empty when the server sent no state, and then none is named.</param>
    internal static string For(string? database, string? state, bool readOnlyReplica)
    {
        var found = string.IsNullOrEmpty(state) ? "" : $" ({state})";
        if (readOnlyReplica)
            return (database is null ? "Read-only replica" : $"{database} is a read-only replica")
                + $" with no Query Store data{found}";

        return database is null
            ? $"Query Store not enabled{found}"
            : $"Query Store not enabled on {database}{found}";
    }
}
