using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace AIMediaWorker.Subtitle;

public sealed class SubtitleDocument : INotifyPropertyChanged
{
    private bool _isDirty;
    private string? _filePath;

    public SubtitleDocument()
    {
        Tracks.CollectionChanged += TracksChanged;
    }

    public ObservableCollection<SubtitleTrack> Tracks { get; } = [];
    public SubtitleTrack? ActiveTrack => Tracks.FirstOrDefault();
    public bool IsLoadedFromFile { get; internal set; }
    public bool HasCompletedFileSubtitles => IsLoadedFromFile && ActiveTrack is { Cues.Count: > 0 };
    public bool IsDirty { get => _isDirty; private set { if (_isDirty == value) return; _isDirty = value; PropertyChanged?.Invoke(this, new(nameof(IsDirty))); } }
    public string? FilePath { get => _filePath; set { if (_filePath == value) return; _filePath = value; PropertyChanged?.Invoke(this, new(nameof(FilePath))); } }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SubtitleTrack EnsureTrack(string format = "srt")
    {
        if (ActiveTrack is { } existing) return existing;
        var track = new SubtitleTrack { Format = format };
        Tracks.Add(track);
        return track;
    }

    public long Revision { get; private set; }
    private readonly HashSet<SubtitleTrack> _tracks = [];
    private readonly Dictionary<SubtitleCue, int> _subscriptions = [];
    private readonly List<long> _maxEnds = [];

    public SubtitleCue? FindActiveCue(long positionMicroseconds)
    {
        var cues = ActiveTrack?.Cues;
        if (cues is null || cues.Count == 0) return null;
        // Prefix maxima let us skip expired ranges without missing longer, overlapping cues.
        for (var i = _maxEnds.Count; i < cues.Count; i++)
            _maxEnds.Add(Math.Max(i == 0 ? 0 : _maxEnds[i - 1], cues[i].EndMicroseconds));
        var low = 0;
        var high = cues.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (cues[mid].StartMicroseconds <= positionMicroseconds) low = mid + 1;
            else high = mid;
        }
        for (var i = low - 1; i >= 0 && _maxEnds[i] > positionMicroseconds; i--)
            if (cues[i].EndMicroseconds > positionMicroseconds) return cues[i];
        return null;
    }

    public void Sort() => Sort(ActiveTrack);

    public static void Sort(SubtitleTrack? track)
    {
        if (track is null) return;
        var ordered = track.Cues.OrderBy(c => c.StartMicroseconds).ThenBy(c => c.EndMicroseconds).ToArray();
        if (track.Cues.SequenceEqual(ordered)) return;
        track.Cues.Clear();
        foreach (var cue in ordered) track.Cues.Add(cue);
    }

    public void MarkSaved(string? path = null)
    {
        if (path is not null) FilePath = path;
        IsDirty = false;
    }

    public void MarkDirty()
    {
        Revision++;
        IsDirty = true;
    }

    private void TracksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var track in _tracks) track.Cues.CollectionChanged -= CuesChanged;
        _tracks.Clear();
        foreach (var track in Tracks)
            if (_tracks.Add(track)) track.Cues.CollectionChanged += CuesChanged;
        ResetSubscriptions();
        MarkDirty();
        PropertyChanged?.Invoke(this, new(nameof(ActiveTrack)));
    }

    private void Subscribe(SubtitleCue cue)
    {
        if (!_subscriptions.TryAdd(cue, 1)) _subscriptions[cue]++;
        else cue.PropertyChanged += CueChanged;
    }

    private void ResetSubscriptions()
    {
        _maxEnds.Clear();
        foreach (var cue in _subscriptions.Keys) cue.PropertyChanged -= CueChanged;
        _subscriptions.Clear();
        foreach (var track in _tracks)
            foreach (var cue in track.Cues) Subscribe(cue);
    }

    private void CuesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset) ResetSubscriptions();
        else
        {
            if (e.Action != NotifyCollectionChangedAction.Add || e.NewStartingIndex < _maxEnds.Count)
                _maxEnds.Clear();
            if (e.OldItems is not null)
                foreach (SubtitleCue cue in e.OldItems)
                    if (--_subscriptions[cue] == 0)
                    {
                        _subscriptions.Remove(cue);
                        cue.PropertyChanged -= CueChanged;
                    }
            if (e.NewItems is not null)
                foreach (SubtitleCue cue in e.NewItems) Subscribe(cue);
        }
        MarkDirty();
    }

    private void CueChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SubtitleCue.StartMicroseconds) or nameof(SubtitleCue.EndMicroseconds))
            _maxEnds.Clear();
        MarkDirty();
    }
}
