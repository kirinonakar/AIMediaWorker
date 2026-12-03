using System.Text;
using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// Turns Gemini Live transcription events into subtitle cues. Live translation
/// reports the source speech and the translated speech as separate streams for
/// every turn, so a cue is complete when the server finishes that turn.
/// </summary>
public sealed class GeminiLiveCueAssembler
{
    private readonly List<(string Text, long Start, long End)> _source = [];
    private readonly StringBuilder _translation = new();
    private readonly List<SubtitleCue> _completed = [];
    private string _interim = string.Empty;
    private long _interimStart;
    private long _activityStart = -1;
    private long _activityEnd = -1;
    private long _fallbackCursor;
    private readonly SpeechRegionCursor? _regions;

    public GeminiLiveCueAssembler(
        IReadOnlyList<(long StartMicroseconds, long EndMicroseconds)>? speechRegions = null)
    {
        if (speechRegions is { Count: > 0 }) _regions = new SpeechRegionCursor(speechRegions);
    }

    public void AddInput(GeminiLiveTranscription transcription)
    {
        var text = Normalize(transcription.Text);
        if (text.Length == 0) return;
        if (transcription.IsInterim)
        {
            _interim = text;
            if (transcription.StartMicroseconds > 0) _interimStart = transcription.StartMicroseconds;
            return;
        }
        _interim = string.Empty;
        _interimStart = 0;
        _source.Add((text, transcription.StartMicroseconds, transcription.EndMicroseconds));
    }

    public void AddOutput(GeminiLiveTranscription transcription)
    {
        var text = Normalize(transcription.Text);
        if (text.Length > 0) AppendWithSpacing(_translation, text);
    }

    public void SetVoiceActivity(bool isStart, long audioOffsetMicroseconds)
    {
        if (isStart)
        {
            _activityStart = Math.Max(0, audioOffsetMicroseconds);
            _activityEnd = -1;
        }
        else
        {
            _activityEnd = Math.Max(0, audioOffsetMicroseconds);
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
        var text = _translation.ToString().TrimEnd();
        if (text.Length == 0) return false;
        if (text.Length >= 60) return true;
        return text[^1] is '。' or '．' or '.' or '！' or '!' or '？' or '?' or '…';
    }

    /// <summary>Completes the current turn and returns its cue when it has text.</summary>
    public SubtitleCue? CompleteTurn()
    {
        var segments = _source.ToArray();
        var interim = _interim;
        var interimStart = _interimStart;
        var activityStart = _activityStart;
        var activityEnd = _activityEnd;
        _source.Clear();
        _interim = string.Empty;
        _interimStart = 0;
        _activityStart = -1;
        _activityEnd = -1;

        var source = Join(segments.Select(segment => segment.Text).Append(interim));
        var translation = Normalize(_translation.ToString());
        _translation.Clear();
        if (source.Length == 0)
        {
            // The translate model can emit only the translated transcript; keep the
            // segment usable instead of dropping it.
            if (translation.Length == 0) return null;
            source = translation;
            translation = string.Empty;
        }

        long start = 0, end = 0;
        var timed = segments.Where(segment => segment.Start > 0 || segment.End > 0).ToArray();
        if (timed.Length > 0)
        {
            start = timed.Min(segment => segment.Start);
            end = timed.Max(segment => segment.End);
        }
        // Live transcription offsets can be omitted; voice activity offsets and the
        // detected speech regions keep cues aligned to the audio instead of the
        // chunk start.
        if (start <= 0) start = interimStart > 0 ? interimStart : activityStart > 0 ? activityStart : 0;
        if (end <= start && activityEnd > start) end = activityEnd;
        if (start <= 0 && _regions is not null)
        {
            (start, end) = _regions.Next(EstimateDuration(source));
        }
        else
        {
            if (start <= 0) start = _fallbackCursor;
            if (end <= start) end = start + EstimateDuration(source);
        }
        _fallbackCursor = end + 200_000L;

        var cue = new SubtitleCue
        {
            StartMicroseconds = Math.Max(0, start),
            EndMicroseconds = Math.Max(start + 1, end),
            Text = source,
            TranslatedText = translation.Length > 0 ? translation : null,
            Source = SubtitleCueSource.AutomaticSpeechRecognition
        };
        _completed.Add(cue);
        return cue;
    }

    /// <summary>Returns the cues completed since the previous call.</summary>
    public IReadOnlyList<SubtitleCue> TakeCompleted()
    {
        if (_completed.Count == 0) return [];
        var cues = _completed.ToArray();
        _completed.Clear();
        return cues;
    }

    private static long EstimateDuration(string text) =>
        Math.Max(800_000L, text.Length * 100_000L);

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
