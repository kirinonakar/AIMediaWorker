using System.Collections.ObjectModel;

namespace AIMediaWorker.Subtitle;

public sealed class SubtitleTrack
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "Default";
    public string? Language { get; set; }
    public string Format { get; set; } = "srt";
    public string? NativeHeader { get; set; }
    public ObservableCollection<SubtitleCue> Cues { get; } = [];

    // FindActiveCue binary-searches the collection even while ASR is running.
    internal void InsertChronologically(SubtitleCue cue)
    {
        var index = Cues.Count;
        while (index > 0 && Cues[index - 1].StartMicroseconds > cue.StartMicroseconds) index--;
        Cues.Insert(index, cue);
    }
}
