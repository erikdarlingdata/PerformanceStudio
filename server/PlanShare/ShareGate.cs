namespace PlanShare;

/// <summary>
/// Limits how many share bodies are read and held in memory at once. A share body can be 10 MB, and
/// reading it costs about three times that (the raw bytes, the decoded text, and a re-encoded copy
/// when the bytes are not valid UTF-8). The per-client rate limit does not bound the total across
/// clients, and a body that fails validation is not charged to any budget, so on a 2 GB host a burst
/// of such bodies could use all of the memory. A caller that finds no free slot is refused at once
/// and does not wait.
/// </summary>
internal sealed class ShareGate
{
    private readonly SemaphoreSlim _slots;

    public ShareGate(int maxConcurrent)
    {
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    /// <summary>
    /// Takes a slot and returns the handle that gives it back when disposed, or returns null when
    /// every slot is taken.
    /// </summary>
    public IDisposable? TryEnter() => _slots.Wait(0) ? new Slot(_slots) : null;

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                slots.Release();
        }
    }
}
