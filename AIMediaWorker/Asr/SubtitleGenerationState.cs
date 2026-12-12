namespace AIMediaWorker.Asr;

// Reaching EOF only completes the suffix beginning at the requested playhead.
internal sealed class SubtitleGenerationState
{
    private long? _completedFrom;

    public bool NeedsGeneration(long? position) => !_completedFrom.HasValue || position < _completedFrom;
    public void CompleteFrom(long position) => _completedFrom = position;
    public void Reset() => _completedFrom = null;
}
