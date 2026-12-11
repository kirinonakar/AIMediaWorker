namespace AIMediaWorker.Asr;

/// <summary>Serializes native calls and drains both the owner and queued waiters before closing.</summary>
internal sealed class NativeSessionGate
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _users;
    private Task? _closeTask;

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closeTask is not null, this);
            _users++;
        }
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                if (_closeTask is null) return;
            }
            _gate.Release();
            throw new ObjectDisposedException(nameof(NativeSessionGate));
        }
        catch
        {
            Leave();
            throw;
        }
    }

    public void Release()
    {
        _gate.Release();
        Leave();
    }

    private void Leave()
    {
        lock (_sync)
        {
            if (--_users == 0 && _closeTask is not null) _drained.TrySetResult();
        }
    }

    public Task CloseAsync(Action close)
    {
        lock (_sync)
        {
            if (_closeTask is not null) return _closeTask;
            if (_users == 0) _drained.TrySetResult();
            // Native model destruction can be slow even when no inference is running.
            return _closeTask = Task.Run(async () =>
            {
                await _drained.Task.ConfigureAwait(false);
                try { close(); }
                finally { _gate.Dispose(); }
            });
        }
    }
}
