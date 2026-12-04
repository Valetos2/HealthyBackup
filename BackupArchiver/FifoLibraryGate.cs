namespace BackupArchiver;

/// <summary>Process-local FIFO lease; the queue lock is never held during native work.
/// A lease is acquired and released on the same synchronous worker thread.</summary>
internal sealed class FifoLibraryGate
{
    private readonly object _gate = new();
    private readonly LinkedList<object> _queue = new();
    private int _owner;

    internal IDisposable Acquire(CancellationToken token, Action? waiting = null)
    {
        token.ThrowIfCancellationRequested();
        int thread = Environment.CurrentManagedThreadId;
        LinkedListNode<object> node;
        bool queued;
        lock (_gate)
        {
            if (_owner == thread) throw new InvalidOperationException("Nested library lease.");
            node = _queue.AddLast(new object());
            queued = _owner != 0 || _queue.First != node;
        }
        try
        {
            // Notification is outside the bookkeeping lock (may post to UI).
            if (queued) waiting?.Invoke();
            lock (_gate)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (_owner == 0 && _queue.First == node)
                    {
                        var lease = new Lease(this, thread);
                        _queue.Remove(node);
                        _owner = thread;
                        return lease;
                    }
                    Monitor.Wait(_gate, 100);
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (node.List is not null)
                {
                    _queue.Remove(node);
                    Monitor.PulseAll(_gate);
                }
            }
        }
    }

    internal void RequireHeld()
    {
        lock (_gate)
            if (_owner != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("7-Zip requires a library lease.");
    }

    private sealed class Lease(FifoLibraryGate gate, int thread) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            lock (gate._gate)
            {
                if (_disposed) return;
                if (Environment.CurrentManagedThreadId != thread || gate._owner != thread)
                    throw new InvalidOperationException("Library lease must be released by its owner.");
                _disposed = true;
                gate._owner = 0;
                Monitor.PulseAll(gate._gate);
            }
        }
    }
}
