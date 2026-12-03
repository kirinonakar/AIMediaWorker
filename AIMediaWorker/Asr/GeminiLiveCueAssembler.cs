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
        if (source.Length == 0) return null;

        long start = 0, end = 0;
        var timed = segments.Where(segment => segment.Start > 0 || segment.End > 0).ToArray();
        if (timed.Length > 0)
        {
            start = timed.Min(segment => segment.Start);
            end = timed.Max(segment => segment.End);
        }
        // Live transcription offsets can be omitted; voice activity offsets and a
        // sequential fallback keep the cue usable instead of dropping it.
        if (start <= 0) start = interimStart > 0 ? interimStart : activityStart > 0 ? activityStart : _fallbackCursor;
        if (end <= start && activityEnd > start) end = activityEnd;
        if (end <= start) end = start + Math.Max(1_000_000L, source.Length * 80_000L);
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
