using AIMediaWorker.Subtitle;
using AIMediaWorker.Subtitle.Parsing;
using AIMediaWorker.Subtitle.Writing;

namespace AIMediaWorker.Tests;

public sealed class SubtitleIntegrityTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("aimw-integrity-");
    private string Target => Path.Combine(_folder.FullName, "chosen.srt");
    private string Original => Path.Combine(_folder.FullName, "chosen.original.srt");
    private const string Sample = """
        [Events]
        Format: Layer, Start, End, Style, Name, MarginV, MarginL, MarginR, Effect, Text
        Dialogue: 3,0:00:01.00,0:00:04.00,Sign,A,0012,0034,0056,Banner,Hello, world
        [Fonts]
        fontname: example.ttf
        """;

    public void Dispose() => _folder.Delete(true);

    private static SubtitleTrack Bilingual()
    {
        var track = AssParser.Parse(Sample).ActiveTrack!;
        track.Cues[0].TranslatedText = "안녕하세요";
        return track;
    }

    [Fact]
    public async Task CompanionConflictDoesNotTouchEitherFileUntilConfirmed()
    {
        File.WriteAllText(Target, "existing");
        File.WriteAllText(Original, "existing original");
        var files = new SubtitleFileService();
        await Assert.ThrowsAsync<IOException>(() => files.SaveDocumentAsync(Bilingual(), Target,
            "movie.mp4", SubtitleDisplayMode.Original, "Arial", null));
        Assert.Equal("existing", File.ReadAllText(Target));
        Assert.Equal("existing original", File.ReadAllText(Original));
        await files.SaveDocumentAsync(Bilingual(), Target, "movie.mp4", SubtitleDisplayMode.Original,
            "Arial", null, overwriteOriginal: true);
        Assert.Contains("안녕하세요", File.ReadAllText(Target));
        Assert.Contains("Hello, world", File.ReadAllText(Original));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Fact]
    public async Task FailureToCommitTranslationRollsBackOriginal()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(Original, "prior");
        var error = await Record.ExceptionAsync(() => new SubtitleFileService().SaveDocumentAsync(Bilingual(),
            Target, null, SubtitleDisplayMode.Original, "Arial", null, overwriteOriginal: true));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal("prior", File.ReadAllText(Original));
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public async Task EncodingErrorKeepsExistingFiles()
    {
        File.WriteAllText(Target, "existing");
        await Assert.ThrowsAsync<System.Text.EncoderFallbackException>(() =>
            new SubtitleFileService().SaveDocumentAsync(Bilingual(), Target, null,
                SubtitleDisplayMode.Original, "Arial", "us-ascii"));
        Assert.Equal("existing", File.ReadAllText(Target));
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public void AssKeepsEventColumnsAndTrailingSections()
    {
        var track = AssParser.Parse(Sample).ActiveTrack!;
        track.Cues[0].Text = "Edited, text";
        var output = AssWriter.Write(track);
        Assert.Contains("Dialogue: 3,0:00:01.00,0:00:04.00,Sign,A,0012,0034,0056,Banner,Edited, text", output);
        Assert.Contains("fontname: example.ttf", output);
        Assert.Equal("Edited, text", Assert.Single(AssParser.Parse(output).ActiveTrack!.Cues).Text);
    }

    [Fact]
    public void ResetAndRemovalDetachEventsAfterRepeatedSorting()
    {
        var doc = new SubtitleDocument();
        var track = doc.EnsureTrack();
        var cue = new SubtitleCue { EndMicroseconds = 5 };
        track.Cues.Add(cue);
        for (var i = 1; i <= 4; i++)
        {
            track.Cues.Insert(0, new SubtitleCue { StartMicroseconds = i, EndMicroseconds = 10 });
            doc.Sort();
        }
        var revision = doc.Revision;
        cue.Style = "New";
        Assert.Equal(revision + 1, doc.Revision);
        track.Cues.Remove(cue);
        doc.MarkSaved();
        cue.Text = "removed";
        Assert.False(doc.IsDirty);
        doc.Tracks.Clear();
        doc.MarkSaved();
        track.Cues[0].Text = "detached";
        track.Cues.Clear();
        Assert.False(doc.IsDirty);
    }

    [Fact]
    public void OverlapUsesLatestActiveStartAndInvalidatesCachedEnds()
    {
        var doc = new SubtitleDocument();
        var cues = doc.EnsureTrack().Cues;
        foreach (var (start, end) in new[] { (0, 10), (1, 2), (3, 4) })
            cues.Add(new SubtitleCue { StartMicroseconds = start, EndMicroseconds = end });
        Assert.Same(cues[0], doc.FindActiveCue(5));
        Assert.Same(cues[2], doc.FindActiveCue(3));
        Assert.Same(cues[0], doc.FindActiveCue(4));
        Assert.Null(doc.FindActiveCue(10));
        cues[1].EndMicroseconds = 12;
        Assert.Same(cues[1], doc.FindActiveCue(11));
        cues.RemoveAt(1);
        Assert.Null(doc.FindActiveCue(11));
    }

    [Fact]
    public async Task RecoveryRestoresDetachedEditableBilingualDocumentAndSkipsStaleWrites()
    {
        var recovery = new SubtitleRecovery(_folder.FullName);
        var doc = new SubtitleDocument();
        doc.Tracks.Add(Bilingual());
        doc.MarkSaved(Target);
        var cue = doc.ActiveTrack!.Cues[0];
        cue.Text = "first";
        await recovery.SaveAsync(doc, () => true);
        cue.Text = "stale";
        await recovery.SaveAsync(doc, () => false);
        var saved = await recovery.ReadAsync();
        Assert.NotNull(saved);
        var restored = saved.Value.Document;
        Assert.True(restored.IsDirty);
        Assert.Null(restored.FilePath);
        var copy = Assert.Single(restored.ActiveTrack!.Cues);
        Assert.Equal(cue.Id, copy.Id);
        Assert.Equal("first", copy.Text);
        Assert.Equal(cue.TranslatedText, copy.TranslatedText);
        Assert.Contains("0012,0034,0056,Banner,first", AssWriter.Write(restored.ActiveTrack));
        restored.MarkSaved();
        copy.Text = "continued";
        Assert.True(restored.IsDirty);
        recovery.Clear();
        Assert.Null(await recovery.ReadAsync());
        Assert.Empty(_folder.GetFiles());
    }

    [Fact]
    public async Task RecoveryReplacesPriorSnapshotAndKeepsEmptyEditedTrack()
    {
        var recovery = new SubtitleRecovery(_folder.FullName);
        var doc = AssParser.Parse(Sample);
        await recovery.SaveAsync(doc, () => true);
        doc.ActiveTrack!.Cues.Clear();
        await recovery.SaveAsync(doc, () => true);
        var latest = await recovery.ReadAsync();
        Assert.NotNull(latest);
        Assert.Empty(latest.Value.Document.ActiveTrack!.Cues);
        Assert.True(latest.Value.Document.IsDirty);
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public async Task CancelledSaveLeavesPriorFilesIntact()
    {
        File.WriteAllText(Target, "translation");
        File.WriteAllText(Original, "source");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SubtitleFileService().SaveDocumentAsync(Bilingual(), Target, null, SubtitleDisplayMode.Original,
                "Arial", null, new CancellationToken(true), overwriteOriginal: true));
        Assert.Equal("translation", File.ReadAllText(Target));
        Assert.Equal("source", File.ReadAllText(Original));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Fact]
    public async Task UnreadableSnapshotIsRetainedSeparately()
    {
        var recovery = new SubtitleRecovery(_folder.FullName);
        File.WriteAllText(Path.Combine(_folder.FullName, "subtitles.json"), "{");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => recovery.ReadAsync());
        recovery.Quarantine();
        Assert.Null(await recovery.ReadAsync());
        Assert.Equal("{", File.ReadAllText(Assert.Single(_folder.GetFiles("*.invalid")).FullName));
    }
}
