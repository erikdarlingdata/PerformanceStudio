using System.Runtime.CompilerServices;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>A plan that is over the whole retained-bytes budget by itself, so closing sessions cannot help.</summary>
internal sealed class PlanTooLargeException(string message) : InvalidOperationException(message);

internal sealed class PlanResourceBudget
{
    internal const long DefaultMaxEstimatedRetainedBytes = 64L * 1024 * 1024;

    private static readonly ConditionalWeakTable<IPlanCatalog, PlanResourceBudget> Budgets = new();

    private readonly IPlanCatalog _catalog;
    private readonly object _syncRoot = new();
    private readonly SemaphoreSlim _openSlots = new(PlanOperations.DefaultMaxConcurrentOpens);
    private readonly SemaphoreSlim _querySlots = new(PlanOperations.DefaultMaxConcurrentQueries);
    private readonly Dictionary<string, long> _retainedEstimateBySession = new(StringComparer.OrdinalIgnoreCase);
    private long _reservedAndRetainedEstimate;

    private PlanResourceBudget(IPlanCatalog catalog)
    {
        _catalog = catalog;
    }

    internal static PlanResourceBudget ForCatalog(IPlanCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return Budgets.GetValue(catalog, static value => new PlanResourceBudget(value));
    }

    internal async Task<IDisposable> AcquireOpenSlotAsync(CancellationToken cancellationToken)
    {
        await _openSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SemaphoreLease(_openSlots);
    }

    internal IDisposable AcquireQuerySlot(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_querySlots.Wait(0, cancellationToken))
        {
            throw new InvalidOperationException(
                $"The concurrent plan-query limit of {PlanOperations.DefaultMaxConcurrentQueries} has been reached. Retry after an active query completes.");
        }

        return new SemaphoreLease(_querySlots);
    }

    internal enum RegisterOutcome
    {
        Registered,
        Duplicate,
        SessionLimit
    }

    internal bool TryRegister(
        PlanSession session,
        int maxSessions,
        RetainedEstimateReservation reservation)
    {
        var outcome = TryRegisterOutcome(session, maxSessions, reservation);
        if (outcome == RegisterOutcome.SessionLimit)
            throw SessionLimitReached(maxSessions);
        return outcome == RegisterOutcome.Registered;
    }

    /// <summary>
    /// Registers the session unless the catalog is full or already holds the id. A full catalog is
    /// reported as an outcome, not an exception, so a caller that can free a slot can tell it apart
    /// from every other failure.
    /// </summary>
    internal RegisterOutcome TryRegisterOutcome(
        PlanSession session,
        int maxSessions,
        RetainedEstimateReservation reservation)
    {
        lock (_syncRoot)
        {
            if (_catalog.GetAllSessions().Count >= maxSessions)
                return RegisterOutcome.SessionLimit;

            if (!_catalog.TryRegister(session))
                return RegisterOutcome.Duplicate;

            try
            {
                CommitUnderLock(reservation, session.SessionId);
                return RegisterOutcome.Registered;
            }
            catch
            {
                _catalog.Unregister(session.SessionId);
                throw;
            }
        }
    }

    private static InvalidOperationException SessionLimitReached(int maxSessions) =>
        new($"The plan session limit of {maxSessions} has been reached. Close a session before opening another plan.");

    internal void EnsureSessionCapacity(int maxSessions)
    {
        lock (_syncRoot)
        {
            if (_catalog.GetAllSessions().Count >= maxSessions)
                throw SessionLimitReached(maxSessions);
        }
    }

    internal bool TryUnregister(string sessionId)
    {
        lock (_syncRoot)
        {
            if (!_catalog.Unregister(sessionId))
                return false;
            if (_retainedEstimateBySession.Remove(sessionId, out var bytes))
                _reservedAndRetainedEstimate -= bytes;
            return true;
        }
    }

    /// <summary>The bytes reserved for opens in flight plus the bytes held by registered sessions.</summary>
    internal long ReservedAndRetainedEstimate
    {
        get
        {
            lock (_syncRoot)
                return _reservedAndRetainedEstimate;
        }
    }

    /// <summary>
    /// True when closing every one of <paramref name="sessionIds"/> that is still registered would leave
    /// room for one more plan of <paramref name="estimate"/> bytes: a free session slot and a fitting
    /// retained-bytes estimate. Reads both under the budget lock, so a caller can refuse before it
    /// closes anything that closing could not help.
    /// </summary>
    internal bool CanMakeRoomByClosing(IEnumerable<string> sessionIds, long estimate, int maxSessions)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        lock (_syncRoot)
        {
            var closable = 0;
            long closableBytes = 0;
            foreach (var sessionId in sessionIds)
            {
                if (_catalog.GetSession(sessionId) is null)
                    continue;
                closable++;
                if (_retainedEstimateBySession.TryGetValue(sessionId, out var bytes))
                    closableBytes += bytes;
            }

            return _catalog.GetAllSessions().Count - closable < maxSessions &&
                _reservedAndRetainedEstimate - closableBytes + estimate <= DefaultMaxEstimatedRetainedBytes;
        }
    }

    internal RetainedEstimateReservation ReserveRetainedEstimate(long bytes) =>
        TryReserveRetainedEstimate(bytes) ?? throw BudgetExceeded(bytes);

    private static InvalidOperationException BudgetExceeded(long bytes)
    {
        const long mebibyte = 1024 * 1024;
        const long limit = DefaultMaxEstimatedRetainedBytes / mebibyte;
        // A plan that is over the whole budget by itself cannot be helped by closing sessions.
        return bytes > DefaultMaxEstimatedRetainedBytes
            ? new PlanTooLargeException(
                $"This plan is too large to open: its retained-analysis estimate of {(bytes + mebibyte - 1) / mebibyte} MiB is over the {limit} MiB budget. Closing other sessions will not help.")
            : new InvalidOperationException(
                $"Opening this plan would exceed the aggregate {limit} MiB retained-analysis estimate budget. Close a session before opening another plan.");
    }

    /// <summary>Reserves the bytes, or returns null when the budget has no room for them now.</summary>
    internal RetainedEstimateReservation? TryReserveRetainedEstimate(long bytes)
    {
        if (bytes < 0)
            throw new ArgumentOutOfRangeException(nameof(bytes));

        lock (_syncRoot)
        {
            if (bytes > DefaultMaxEstimatedRetainedBytes - _reservedAndRetainedEstimate)
                return null;

            _reservedAndRetainedEstimate += bytes;
            return new RetainedEstimateReservation(this, bytes);
        }
    }

    private void CommitUnderLock(RetainedEstimateReservation reservation, string sessionId)
    {
        if (!ReferenceEquals(reservation.Owner, this))
            throw new InvalidOperationException("The retained-byte reservation belongs to another plan catalog.");
        if (!_retainedEstimateBySession.TryAdd(sessionId, reservation.Bytes))
            throw new InvalidOperationException($"A retained-byte reservation already exists for session {sessionId}.");
        reservation.MarkCommitted();
    }

    private void ReleaseReservation(long bytes)
    {
        lock (_syncRoot)
            _reservedAndRetainedEstimate -= bytes;
    }

    internal sealed class RetainedEstimateReservation : IDisposable
    {
        private PlanResourceBudget? _owner;
        private bool _committed;

        internal RetainedEstimateReservation(PlanResourceBudget owner, long bytes)
        {
            _owner = owner;
            Bytes = bytes;
        }

        internal PlanResourceBudget? Owner => _owner;
        internal long Bytes { get; }
        internal void MarkCommitted() => _committed = true;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is not null && !_committed)
                owner.ReleaseReservation(Bytes);
        }
    }

    private sealed class SemaphoreLease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
