using System.Text.Json;

namespace AIMediaWorker.Subtitle;

/// <summary>One crash snapshot for the single editor window. Never writes to a subtitle path.</summary>
internal sealed class SubtitleRecovery(string directory)
{
    private readonly string _path = Path.Combine(directory, "subtitles.json");
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    private sealed record Track(Guid Id, string Name, string? Language, string Format, string? NativeHeader, SubtitleCue[] Cues);
    private sealed record Snapshot(int Version, DateTimeOffset SavedAt, Track[] Tracks);

    public async Task SaveAsync(SubtitleDocument document, Func<bool> stillCurrent)
    {
        // Copy mutable collections on the UI thread. Serialization and I/O run off-thread.
        var snapshot = new Snapshot(1, DateTimeOffset.Now, document.Tracks.Select(t =>
            new Track(t.Id, t.Name, t.Language, t.Format, t.NativeHeader, t.Cues.Select(c => c.Clone()).ToArray())).ToArray());
        var temporary = _path + ".tmp";
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(directory);
                using var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(stream, snapshot, Options);
                stream.Flush(true);
            });
            // A manual save or a switch of documents can complete during the write.
            if (stillCurrent()) File.Move(temporary, _path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<(SubtitleDocument Document, DateTimeOffset SavedAt)?> ReadAsync()
    {
        if (!File.Exists(_path)) return null;
        return await Task.Run(() =>
        {
            using var stream = File.OpenRead(_path);
            var snapshot = JsonSerializer.Deserialize<Snapshot>(stream, Options);
            if (snapshot is not { Version: 1, Tracks.Length: > 0 }) throw new InvalidDataException();
            var document = new SubtitleDocument { IsLoadedFromFile = true };
            foreach (var saved in snapshot.Tracks)
            {
                var track = new SubtitleTrack
                {
                    Id = saved.Id, Name = saved.Name, Language = saved.Language,
                    Format = saved.Format, NativeHeader = saved.NativeHeader
                };
                foreach (var cue in saved.Cues)
                {
                    cue.Validate();
                    track.Cues.Add(cue.Clone());
                }
                SubtitleDocument.Sort(track);
                document.Tracks.Add(track);
            }
            // Force Save As so recovery cannot overwrite the source.
            document.MarkDirty();
            return (document, snapshot.SavedAt);
        });
    }

    public void Clear()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    public void Quarantine()
    {
        if (File.Exists(_path)) File.Move(_path, _path + $".{Guid.NewGuid():N}.invalid");
    }
}
