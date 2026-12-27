using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Mcp;

/// <summary>
/// Application catalog shared by the desktop UI and MCP tools.
/// </summary>
/// <remarks>
/// The MCP Query Store tool opens a plan session for each plan it fetches, and nobody else frees
/// them. The catalog therefore remembers which sessions the MCP tools created (<see cref="MarkMcpOwned"/>)
/// so a later MCP call can evict the oldest of them to make room (<see cref="EvictOldestMcpOwned"/>).
/// A session the desktop registered for one of its own tabs is never in that set, so an MCP call
/// never evicts it.
/// </remarks>
public sealed class PlanSessionManager : IPlanCatalog
{
    /// <summary>How many evicted session ids are remembered so a later call can be told what happened.</summary>
    internal const int MaxRememberedEvictions = 256;

    public static PlanSessionManager Instance { get; } = new();

    private readonly ConcurrentDictionary<string, PlanSession> _sessions = new();

    /* Guards the fields below. It is never held while calling into PlanOperations, because the
       budget lock is taken there first and then calls Unregister, which takes this one: the lock
       order is always budget, then ownership. */
    private readonly object _ownershipLock = new();
    private readonly Dictionary<string, (long Sequence, long Call)> _mcpOwned = new(StringComparer.Ordinal);
    private readonly Queue<string> _evictedOrder = new();
    private readonly HashSet<string> _evicted = new(StringComparer.Ordinal);
    private long _nextOwnershipSequence;

    public void Register(PlanSession session) =>
        _sessions[session.SessionId] = session;

    public bool TryRegister(PlanSession session) =>
        _sessions.TryAdd(session.SessionId, session);

    public bool Unregister(string sessionId)
    {
        lock (_ownershipLock)
            _mcpOwned.Remove(sessionId);
        return _sessions.TryRemove(sessionId, out _);
    }

    public PlanSession? GetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) ? session : null;

    /// <summary>
    /// Records that an MCP tool created this session, so MCP may evict it later.
    /// <paramref name="call"/> is what <see cref="BeginMcpCall"/> gave the call that opened it.
    /// </summary>
    internal void MarkMcpOwned(string sessionId, long call)
    {
        lock (_ownershipLock)
            _mcpOwned[sessionId] = (++_nextOwnershipSequence, call);
    }

    /// <summary>
    /// Marks the start of an MCP call and returns its eviction ceiling: the next ownership sequence
    /// number, which no other call and no session gets. The call may close only sessions numbered at or
    /// below it, so every session opened after the call began, by the call itself or by one running
    /// beside it, is out of its reach.
    /// </summary>
    internal long BeginMcpCall()
    {
        lock (_ownershipLock)
            return ++_nextOwnershipSequence;
    }

    /// <summary>
    /// The ids of the sessions that other MCP calls have opened since the call with this ceiling began.
    /// </summary>
    internal IReadOnlyList<string> GetMcpSessionsOpenedBeside(long call)
    {
        lock (_ownershipLock)
        {
            return _mcpOwned
                .Where(entry => entry.Value.Sequence > call && entry.Value.Call != call)
                .Select(entry => entry.Key)
                .ToList();
        }
    }

    /// <summary>
    /// The ids of the MCP-owned sessions numbered at or below <paramref name="evictionCeiling"/>, oldest first.
    /// </summary>
    internal IReadOnlyList<string> GetEvictableMcpSessions(long evictionCeiling)
    {
        lock (_ownershipLock)
        {
            return _mcpOwned
                .Where(entry => entry.Value.Sequence <= evictionCeiling)
                .OrderBy(entry => entry.Value.Sequence)
                .Select(entry => entry.Key)
                .ToList();
        }
    }

    /// <summary>
    /// Closes the oldest session an MCP tool created and returns its id, or null when there is none to
    /// close. Only sessions numbered at or below <paramref name="evictionCeiling"/> (see
    /// <see cref="BeginMcpCall"/>) are chosen, so sessions opened after the call began and sessions the
    /// desktop registered are never closed. The close goes through <paramref name="operations"/> so the
    /// retained-bytes budget is returned with the session.
    /// </summary>
    internal string? EvictOldestMcpOwned(PlanOperations operations, long evictionCeiling)
    {
        ArgumentNullException.ThrowIfNull(operations);
        while (true)
        {
            string? candidate;
            lock (_ownershipLock)
            {
                candidate = _mcpOwned
                    .Where(entry => entry.Value.Sequence <= evictionCeiling)
                    .OrderBy(entry => entry.Value.Sequence)
                    .Select(entry => entry.Key)
                    .FirstOrDefault();
            }

            if (candidate is null)
                return null;

            if (operations.Close(candidate))
            {
                RememberEvicted(candidate);
                return candidate;
            }

            /* Already gone from the catalog by another path: forget it and look at the next. */
            lock (_ownershipLock)
                _mcpOwned.Remove(candidate);
        }
    }

    /// <summary>True when an MCP call closed this session to make room for a newer one.</summary>
    internal bool WasEvicted(string sessionId)
    {
        lock (_ownershipLock)
            return _evicted.Contains(sessionId);
    }

    private void RememberEvicted(string sessionId)
    {
        lock (_ownershipLock)
        {
            if (!_evicted.Add(sessionId))
                return;
            _evictedOrder.Enqueue(sessionId);
            while (_evictedOrder.Count > MaxRememberedEvictions)
                _evicted.Remove(_evictedOrder.Dequeue());
        }
    }

    public int SessionCount => _sessions.Count;

    public IReadOnlyList<PlanSessionSummary> GetAllSessions()
    {
        var sessions = _sessions.Values.ToList();
        var labels = ReadLabels(sessions);
        var databases = ReadDatabases(sessions);
        return sessions.Select((session, index) => new PlanSessionSummary
        {
            SessionId = session.SessionId,
            Label = labels[index],
            Source = session.Source,
            Server = session.ConnectionInfo,
            Database = databases[index],
            StatementCount = session.StatementCount,
            WarningCount = session.WarningCount,
            CriticalWarningCount = session.CriticalWarningCount,
            MissingIndexCount = session.MissingIndexCount,
            HasActualStats = session.HasActualStats
        }).ToList();
    }

    /// <summary>
    /// The database of each session. The first call reads each plan's XML for it, once: side by side,
    /// because 20 plans of 5 MB take over 2 seconds one after another, but at most 4 at a time,
    /// because each one is a whole XML document in memory while it is read.
    /// </summary>
    private static List<string?> ReadDatabases(List<PlanSession> sessions)
    {
        try
        {
            return sessions.AsParallel().AsOrdered()
                .WithDegreeOfParallelism(Math.Min(Environment.ProcessorCount, 4))
                .Select(session => session.ListedDatabase)
                .ToList();
        }
        catch (AggregateException ex)
        {
            /* The error itself, as reading one plan after another would give it */
            ExceptionDispatchInfo.Capture(ex.Flatten().InnerExceptions[0]).Throw();
            throw;
        }
    }

    /// <summary>
    /// The sessions' names, all read in one visit to the UI thread so that a call waits for it once at
    /// most. A UI thread that does not answer gives the names last read.
    /// </summary>
    internal static IReadOnlyList<string> ReadLabels(IReadOnlyList<PlanSession> sessions)
    {
        /* Only a plan in one of the app's tabs has a name to read there. */
        if (sessions.All(session => session.LabelSource is null))
            return sessions.Select(session => session.Label).ToList();

        return UiThreadRead.TryRead(() => sessions.Select(session => session.Label).ToList(), out var labels)
            ? labels
            : sessions.Select(session => session.KeptLabel).ToList();
    }
}
