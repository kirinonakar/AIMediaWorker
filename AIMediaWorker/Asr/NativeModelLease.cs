namespace AIMediaWorker.Asr;

/// <summary>
/// Share weights for identical runtime/model/device choices. Each pipeline keeps its own
/// NativeSessionGate to drain pending calls before releasing its lease.
/// </summary>
internal sealed class NativeModelLease : IDisposable
{
    private sealed class Entry(nint handle, Action<nint> close)
    {
        public readonly nint Handle = handle;
        public readonly Action<nint> Close = close;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private static readonly Dictionary<string, Entry> Models = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _key;
    private readonly Entry _entry;
    private bool _disposed;

    private NativeModelLease(string key, Entry entry)
    {
        _key = key;
        _entry = entry;
    }

    internal static NativeModelLease Acquire(string kind, string modelPath, Func<nint> open, Action<nint> close)
    {
        // CrispAsrNative.EnsureLoaded permits just one runtime per process.
        var key = kind + ":" + Path.GetFullPath(modelPath);
        lock (Models)
        {
            if (!Models.TryGetValue(key, out var entry))
            {
                entry = new Entry(open(), close);
                Models.Add(key, entry);
            }
            entry.Users++;
            return new NativeModelLease(key, entry);
        }
    }

    internal async Task<T> RunAsync<T>(Func<nint, T> work, CancellationToken token)
    {
        await _entry.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var result = await Task.Run(() => work(_entry.Handle), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { _entry.Gate.Release(); }
    }

    public void Dispose()
    {
        lock (Models)
        {
            if (_disposed) return;
            _disposed = true;
            if (--_entry.Users > 0) return;
            Models.Remove(_key);
            _entry.Close(_entry.Handle);
            _entry.Gate.Dispose();
        }
    }
}
