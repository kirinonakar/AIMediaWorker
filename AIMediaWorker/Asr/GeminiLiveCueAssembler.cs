using System.Text;
using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// Pairs Gemini Live transcriptions and aligns the completed cues to the source audio.
/// </summary>
public sealed class GeminiLiveCueAssembler
{
    private readonly List<string> _source = [];
    private readonly StringBuilder _translation = new();
    private readonly List<(SubtitleCue Cue, long? Start, long? End, bool HasAlignedStart)> _completed = [];
    private readonly List<int> _sourceCueIndices = [];
    private readonly List<(long Start, long End)> _voiceRegions = [];
    private string _interim = string.Empty;
    private long? _interimStart;
    private long? _interimEnd;
    private long? _sourceStart;
    private long? _sourceEnd;
    private long? _activityStart;
    private bool _translationFinished;

    public void AddInput(GeminiLiveTranscription transcription)
    {
        var text = Normalize(transcription.Text);
        if (text.Length == 0) return;
        if (transcription.IsInterim)
        {
            _interim = text;
            _interimStart = transcription.StartMicroseconds ?? _interimStart;
            _interimEnd = transcription.EndMicroseconds ?? _interimEnd;
            return;
        }
        IncludeSourceOffsets(transcription.StartMicroseconds ?? _interimStart, transcription.EndMicroseconds ?? _interimEnd);
        _interim = string.Empty;
        _interimStart = null;
        _interimEnd = null;
        _source.Add(text);
    }

    public void AddOutput(GeminiLiveTranscription transcription)
    {
        var text = Normalize(transcription.Text);
        if (text.Length > 0) AppendWithSpacing(_translation, text);
        _translationFinished |= transcription.Finished;
    }

    public void SetVoiceActivity(bool isStart, long audioOffsetMicroseconds)
    {
        if (isStart)
        {
            _activityStart = audioOffsetMicroseconds;
        }
        else
        {
            if (_activityStart is { } start && audioOffsetMicroseconds > start &&
                (_voiceRegions.Count == 0 || start >= _voiceRegions[^1].End))
                _voiceRegions.Add((start, audioOffsetMicroseconds));
            _activityStart = null;
        }
    }

    /// <summary>True when the turn has source text to pair with its translation.</summary>
    public bool HasSource => _source.Count > 0 || _interim.Length > 0;

    /// <summary>
    /// True when the buffered translation has reached a sentence boundary or a
    /// usable length. Live translation streams continuously, so this lets the
    /// caller publish a cue without waiting for turnComplete.
    /// </summary>
    public bool ShouldFlush()
    {
        if (!HasSource || _translation.Length == 0) return false;
        if (_translationFinished || _translation.Length >= 60) return true;
        return _translation[^1] is '。' or '．' or '.' or '！' or '!' or '？' or '?' or '…';
    }

    /// <summary>Buffers one cue so late speech boundaries can still be used for its timing.</summary>
    public void CompleteTurn()
    {
        var source = Join(_source.Append(_interim));
        IncludeSourceOffsets(_interimStart, _interimEnd);
        var start = _sourceStart;
        var end = _sourceEnd;
        _source.Clear();
        _interim = string.Empty;
        _interimStart = null;
        _interimEnd = null;
        _sourceStart = null;
        _sourceEnd = null;

        var translation = _translation.ToString();
        _translation.Clear();
        _translationFinished = false;
        var hasOriginal = source.Length > 0;
        if (source.Length == 0)
        {
            // The translate model can emit only the translated transcript; keep the
            // segment usable instead of dropping it.
            if (translation.Length == 0) return;
            source = translation;
            translation = string.Empty;
        }

        var cue = new SubtitleCue
        {
            Text = source,
            TranslatedText = translation.Length > 0 ? translation : null,
            Source = SubtitleCueSource.AutomaticSpeechRecognition
        };
        if (hasOriginal) _sourceCueIndices.Add(_completed.Count);
        _completed.Add((cue, start, end, false));
    }

    public IReadOnlyList<SubtitleCue> FinishChunk(
        long durationMicroseconds, IReadOnlyList<(long Start, long End)> speechRegions,
        Func<string, IReadOnlyList<AsrWord>?>? alignSource = null)
    {
        CompleteTurn();
        if (alignSource is not null && _sourceCueIndices.Count > 0)
            FillMissingCueOffsets(durationMicroseconds, alignSource);
        SpeechRegionTiming.Align(_completed, _voiceRegions, speechRegions, durationMicroseconds);
        var cues = _completed.Select(item => item.Cue).ToArray();
        _completed.Clear();
        _sourceCueIndices.Clear();
        _voiceRegions.Clear();
        _activityStart = null;
        return cues;
    }

    private void FillMissingCueOffsets(long duration, Func<string, IReadOnlyList<AsrWord>?> alignSource)
    {
        var originals = _sourceCueIndices.Select(index => _completed[index]).ToArray();
        if (originals.All(item => item.Start >= 0 && item.End > item.Start && item.End <= duration)) return;

        var offsets = GeminiLiveCueAlignment.FindCueOffsets(originals.Select(item => item.Cue).ToArray(), alignSource);
        for (var index = 0; index < offsets.Length; index++)
        {
            if (offsets[index] is not { } aligned || aligned.End > duration) continue;
            var (cue, start, end, _) = originals[index];
            if (start < 0 || start >= duration) start = null;
            if (end <= 0 || end > duration) end = null;
            var useAlignedStart = start is null && (end is null || aligned.Start < end);
            if (useAlignedStart) start = aligned.Start;
            if (end is null && (start is null || aligned.End > start)) end = aligned.End;
            _completed[_sourceCueIndices[index]] = (cue, start, end, useAlignedStart);
        }
    }

    private void IncludeSourceOffsets(long? start, long? end)
    {
        if (start is { } left && (_sourceStart is null || left < _sourceStart)) _sourceStart = left;
        if (end is { } right && (_sourceEnd is null || right > _sourceEnd)) _sourceEnd = right;
    }

    private static string Join(IEnumerable<string> values)
    {
        var builder = new StringBuilder();
        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (builder.Length > 0 && !IsNoSpaceBoundary(builder[^1], value[0])) builder.Append(' ');
            builder.Append(value);
        }
        return builder.ToString().Trim();
    }

    private static void AppendWithSpacing(StringBuilder builder, string text)
    {
        if (text.Length == 0) return;
        if (builder.Length > 0 && !IsNoSpaceBoundary(builder[^1], text[0]) && !char.IsPunctuation(text[0]))
            builder.Append(' ');
        builder.Append(text);
    }

    private static bool IsNoSpaceBoundary(char previous, char next) =>
        previous is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' ||
        next is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff';

    private static string Normalize(string text) =>
        string.Join(' ', text.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
