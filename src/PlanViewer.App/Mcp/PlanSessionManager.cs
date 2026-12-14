using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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

    /* Guards the three fields below. It is never held while calling into PlanOperations, because the
       budget lock is taken there first and then calls Unregister, which takes this one. */
    private readonly object _ownershipLock = new();
    private readonly Dictionary<string, long> _mcpOwned = new(StringComparer.Ordinal);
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

    /// <summary>Records that an MCP tool created this session, so MCP may evict it later.</summary>
    internal void MarkMcpOwned(string sessionId)
    {
        lock (_ownershipLock)
            _mcpOwned[sessionId] = ++_nextOwnershipSequence;
    }

    /// <summary>
    /// Closes the oldest session an MCP tool created and returns its id, or null when there is none to
    /// close. Sessions in <paramref name="keep"/> (the ones the current call has just opened) and
    /// sessions the desktop registered are never chosen. The close goes through
    /// <paramref name="operations"/> so the retained-bytes budget is returned with the session.
    /// </summary>
    internal string? EvictOldestMcpOwned(PlanOperations operations, ISet<string>? keep)
    {
        ArgumentNullException.ThrowIfNull(operations);
        while (true)
        {
            string? candidate;
            lock (_ownershipLock)
            {
                candidate = _mcpOwned
                    .Where(entry => keep is null || !keep.Contains(entry.Key))
                    .OrderBy(entry => entry.Value)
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

    public IReadOnlyList<PlanSessionSummary> GetAllSessions() =>
        _sessions.Values.Select(session => new PlanSessionSummary
        {
            SessionId = session.SessionId,
            Label = session.Label,
            Source = session.Source,
            StatementCount = session.StatementCount,
            WarningCount = session.WarningCount,
            CriticalWarningCount = session.CriticalWarningCount,
            MissingIndexCount = session.MissingIndexCount,
            HasActualStats = session.HasActualStats
        }).ToList();
}
