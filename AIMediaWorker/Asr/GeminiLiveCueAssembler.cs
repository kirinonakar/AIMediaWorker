using System.Text;
using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// Pairs Gemini Live transcriptions and aligns the completed cues to the source audio.
/// </summary>
public sealed class GeminiLiveCueAssembler(string? sourceLanguageCode = null, string? targetLanguageCode = null)
{
    private readonly List<GeminiLiveTranscription> _source = [];
    private readonly List<GeminiLiveTranscription> _translation = [];
    private readonly List<(SubtitleCue Cue, long? Start, long? End, bool HasAlignedStart)> _completed = [];
    private readonly List<int> _sourceCueIndices = [];
    private readonly List<(long Start, long End)> _voiceRegions = [];
    private GeminiLiveTranscription? _interim;
    private long? _interimStart;
    private long? _interimEnd;
    private long? _sourceStart;
    private long? _sourceEnd;
    private long? _activityStart;
    private bool _translationFinished;

    internal long? CurrentSourceStart => _sourceStart ?? _interimStart ?? _activityStart;
    internal long? LatestSourceEnd => _interimEnd ?? _sourceEnd ?? (_voiceRegions.Count > 0 ? _voiceRegions[^1].End : null);

    public void AddInput(GeminiLiveTranscription transcription)
    {
        if (string.IsNullOrWhiteSpace(transcription.Text))
        {
            if (!transcription.IsInterim && transcription.Text.Length > 0 && _source.Count > 0)
                _source.Add(transcription);
            return;
        }
        if (transcription.IsInterim)
        {
            _interim = transcription;
            _interimStart = transcription.StartMicroseconds ?? _interimStart;
            _interimEnd = transcription.EndMicroseconds ?? _interimEnd;
            return;
        }
        IncludeSourceOffsets(transcription.StartMicroseconds ?? _interimStart, transcription.EndMicroseconds ?? _interimEnd);
        _interim = null;
        _interimStart = null;
        _interimEnd = null;
        _source.Add(transcription);
    }

    public void AddOutput(GeminiLiveTranscription transcription)
    {
        if (transcription.Text.Length > 0) _translation.Add(transcription);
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
    public bool HasSource => _source.Count > 0 || _interim is not null;

    /// <summary>
    /// Buffered live text without consuming it, so the UI can show a hypothesis
    /// immediately and replace it when the Live API revises the segment.
    /// </summary>
    public (string Source, string Translation) PeekLiveText()
    {
        var source = JoinTranscription(_interim is { } interim ? _source.Append(interim) : _source,
            sourceLanguageCode, translated: false);
        var translation = JoinTranscription(_translation, targetLanguageCode, translated: true);
        return (source, translation);
    }

    /// <summary>
    /// True when the buffered translation has reached a sentence boundary or a
    /// usable length. Live translation streams continuously, so this lets the
    /// caller publish a cue without waiting for turnComplete.
    /// </summary>
    public bool ShouldFlush()
    {
        if (!HasSource || _translation.Count == 0) return false;
        var text = JoinTranscription(_translation, targetLanguageCode, translated: true);
        if (text.Length == 0) return false;
        if (_translationFinished || text.Length >= 60) return true;
        return text[^1] is '。' or '．' or '.' or '！' or '!' or '？' or '?' or '…';
    }

    /// <summary>
    /// True when a live turn is ready to publish, including a turn the translate
    /// model finished without producing text, so streamed speech is not dropped.
    /// </summary>
    public bool ShouldPublishLiveTurn() =>
        HasSource && (_translation.Count > 0 ? ShouldFlush() : _translationFinished);

    /// <summary>Buffers one cue so late speech boundaries can still be used for its timing.</summary>
    public void CompleteTurn()
    {
        var source = JoinTranscription(_interim is { } interim ? _source.Append(interim) : _source, sourceLanguageCode,
            translated: false);
        IncludeSourceOffsets(_interimStart, _interimEnd);
        var start = _sourceStart;
        var end = _sourceEnd;
        var translation = JoinTranscription(_translation, targetLanguageCode, translated: true);
        ResetTurn();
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

    /// <summary>
    /// Publishes the buffered turn as one live cue while a file is playing.
    /// Timing prefers the offsets reported with the transcriptions, then Live API
    /// voice activity, then the detected speech regions, and is clamped to the
    /// passed window so recorded cues stay ordered and non-overlapping. Times are
    /// relative to the Live session; the caller adds the session origin.
    /// </summary>
    public SubtitleCue? CompleteLiveTurn(long windowStartMicroseconds, long windowEndMicroseconds,
        IReadOnlyList<(long Start, long End)> speechRegions)
    {
        var source = JoinTranscription(_interim is { } interim ? _source.Append(interim) : _source, sourceLanguageCode,
            translated: false);
        IncludeSourceOffsets(_interimStart, _interimEnd);
        var reportedStart = _sourceStart;
        var reportedEnd = _sourceEnd;
        var translation = JoinTranscription(_translation, targetLanguageCode, translated: true);
        var voiceStart = _voiceRegions.Count > 0 ? _voiceRegions[0].Start : (long?)null;
        var voiceEnd = _voiceRegions.Count > 0 ? _voiceRegions[^1].End : (long?)null;
        ResetTurn();
        _voiceRegions.Clear();
        _activityStart = null;
        if (source.Length == 0)
        {
            if (translation.Length == 0) return null;
            source = translation;
            translation = string.Empty;
        }

        var windowStart = Math.Max(0, windowStartMicroseconds);
        var windowEnd = Math.Max(windowStart + 1, windowEndMicroseconds);
        var start = reportedStart is { } reported && reported >= windowStart && reported < windowEnd
            ? reported
            : voiceStart is { } voice && voice >= windowStart && voice < windowEnd ? voice : (long?)null;
        if (start is null)
        {
            foreach (var (regionStart, regionEnd) in speechRegions)
            {
                if (regionEnd <= windowStart) continue;
                start = Math.Max(regionStart, windowStart);
                break;
            }
        }
        start = Math.Clamp(start ?? windowStart, windowStart, windowEnd - 1);

        var end = reportedEnd is { } reportedEndCandidate && reportedEndCandidate > start && reportedEndCandidate <= windowEnd
            ? reportedEndCandidate
            : voiceEnd is { } voiceEndCandidate && voiceEndCandidate > start && voiceEndCandidate <= windowEnd
                ? voiceEndCandidate
                : (long?)null;
        if (end is null)
        {
            foreach (var (_, regionEnd) in speechRegions)
                if (regionEnd > start) end = regionEnd;
        }
        end = Math.Clamp(end ?? start.Value + EstimateDuration(source), start.Value + 1,
            Math.Max(windowEnd, start.Value + 1));

        return new SubtitleCue
        {
            StartMicroseconds = start.Value,
            EndMicroseconds = end.Value,
            Text = source,
            TranslatedText = translation.Length > 0 ? translation : null,
            Source = SubtitleCueSource.AutomaticSpeechRecognition
        };
    }

    private void ResetTurn()
    {
        _source.Clear();
        _interim = null;
        _interimStart = null;
        _interimEnd = null;
        _sourceStart = null;
        _sourceEnd = null;
        _translation.Clear();
        _translationFinished = false;
    }

    private static long EstimateDuration(string text) =>
        Math.Clamp(text.Length * 150_000L, 900_000L, 6_000_000L);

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

    private static string JoinTranscription(IEnumerable<GeminiLiveTranscription> fragments, string? languageCode,
        bool translated)
    {
        var parts = fragments.Select(fragment => fragment.Text);
        var raw = string.Concat(parts);
        var isJapanese = IsJapaneseLanguage(languageCode) || fragments.Any(fragment => IsJapaneseLanguage(fragment.LanguageCode)) ||
            (string.IsNullOrWhiteSpace(languageCode) && fragments.All(fragment => string.IsNullOrWhiteSpace(fragment.LanguageCode)) &&
                LiveCaptionDisplaySegmenter.IsJapaneseText(null, raw));
        // Packet boundaries can occur inside imported words such as "OpenAI".
        if (isJapanese) return SubtitleTextFlow.CollapseJapaneseWhitespace(raw);

        var builder = new StringBuilder(raw.Length);
        foreach (var part in parts)
        {
            var text = SubtitleTextFlow.CollapseWhitespace(part);
            if (text.Length == 0) continue;
            if (builder.Length > 0 && !SubtitleTextFlow.IsUnspaced(builder[^1]) && !SubtitleTextFlow.IsUnspaced(text[0]) &&
                (!translated || !char.IsPunctuation(text[0])))
                builder.Append(' ');
            builder.Append(text);
        }
        return builder.ToString();
    }

    private static bool IsJapaneseLanguage(string? languageCode) =>
        LiveTranslateLanguages.TryResolve(languageCode, out var code) && (code == "ja" || code.StartsWith("ja-", StringComparison.Ordinal));
}
