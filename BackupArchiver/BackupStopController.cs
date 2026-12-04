using System.Threading;

namespace BackupArchiver;

/// <summary>Graceful stop is reversible until the next boundary is denied or shutdown starts.</summary>
internal sealed class BackupStopController
{
    private readonly object _gate = new();
    private bool _afterCurrent, _committed, _closed;
    private readonly bool _requireUiAcknowledgement;
    private BoundaryRequest? _pending;
    private sealed record BoundaryRequest(CopyProgress Next, CancellationToken Token,
        TaskCompletionSource<bool> Completion);

    public BackupStopController(bool requireUiAcknowledgement = false) =>
        _requireUiAcknowledgement = requireUiAcknowledgement;
    public bool AfterCurrentRequested { get { lock (_gate) return _afterCurrent; } }
    public bool CanToggle { get { lock (_gate) return !_committed && !_closed; } }
    public bool RequestAfterCurrent()
    {
        lock (_gate) { if (_committed || _closed) return false; _afterCurrent = true; return true; }
    }
    public bool TryCancelAfterCurrent()
    {
        lock (_gate) { if (_committed || _closed || !_afterCurrent) return false; _afterCurrent = false; return true; }
    }
    public bool CommitIfRequested()
    {
        lock (_gate) { if (!_afterCurrent) return false; _committed = true; return true; }
    }
    public bool Close()
    {
        lock (_gate) { _closed = true; if (_afterCurrent) _committed = true; return _afterCurrent; }
    }

    public bool TryBeginNextStage(CopyProgress next, CancellationToken token, IProgress<CopyProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        if (!_requireUiAcknowledgement)
        {
            lock (_gate)
            {
                if (_closed || _committed) return false;
                if (_afterCurrent) { _committed = true; return false; }
                progress?.Report(next);
                return true;
            }
        }
        // Even when stop is requested, allow queued UI input to cancel it until
        // the UI processes this boundary. Denial and cancellation are atomic.
        var request = new BoundaryRequest(next, token,
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.CompareExchange(ref _pending, request, null) is not null)
            throw new InvalidOperationException("A backup boundary is already pending.");
        try { return request.Completion.Task.WaitAsync(token).GetAwaiter().GetResult(); }
        finally { Interlocked.CompareExchange(ref _pending, null, request); }
    }

    public void ProcessPendingBoundary(Action<CopyProgress> showNext)
    {
        var request = Interlocked.Exchange(ref _pending, null);
        if (request is null) return;
        try
        {
            lock (_gate)
            {
                if (request.Token.IsCancellationRequested || _closed || _committed || _afterCurrent)
                {
                    if (_afterCurrent) _committed = true;
                    request.Completion.TrySetResult(false);
                    return;
                }
                showNext(request.Next);
                request.Completion.TrySetResult(true);
            }
        }
        catch (Exception ex) { request.Completion.TrySetException(ex); }
    }
}
