using System.Buffers.Binary;
using System.Text;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

internal static class GeminiLiveCueAlignment
{
    public static IReadOnlyList<AsrWord>? AlignSource(string transcript, ReadOnlySpan<byte> pcm, long duration,
        string? runtimeDirectory, CancellationToken cancellationToken, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(runtimeDirectory) ||
            !File.Exists(Path.Combine(runtimeDirectory, "crispasr.dll"))) return null;
        var alignerPath = Path.Combine(AsrRuntimePaths.GetModelsDirectory(runtimeDirectory), AsrRuntimePaths.AlignerModelFileName);
        if (!File.Exists(alignerPath)) return null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CrispAsrNative.EnsureLoaded(runtimeDirectory);
            var samples = new float[pcm.Length / sizeof(short)];
            for (var index = 0; index < samples.Length; index++)
                samples[index] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(index * sizeof(short))..]) / 32768f;
            var words = CrispAsrNative.AlignWords(alignerPath, transcript, samples, Math.Min(4, Environment.ProcessorCount));
            cancellationToken.ThrowIfCancellationRequested();
            return AsrTimestampMapper.MapWords(words, 0, 0, duration);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            log?.Invoke(exception.Message);
            return null;
        }
    }

    public static (long Start, long End)?[] FindCueOffsets(
        IReadOnlyList<SubtitleCue> cues, Func<string, IReadOnlyList<AsrWord>?> alignSource)
    {
        var transcript = string.Join(' ', cues.Select(cue => cue.Text));
        var words = alignSource(transcript);
        var offsets = new (long Start, long End)?[cues.Count];
        if (words is null || words.Count == 0) return offsets;

        // The aligner uses different word boundaries for languages such as Japanese.
        // Match cue boundaries by character position in the aligned stream.
        var starts = new Dictionary<int, long>();
        var ends = new Dictionary<int, long>();
        var alignedText = new StringBuilder();
        foreach (var word in words)
        {
            var key = AlignmentText(word.Text);
            if (key.Length == 0) continue;
            starts.Add(alignedText.Length, word.StartMicroseconds);
            alignedText.Append(key);
            ends.Add(alignedText.Length, word.EndMicroseconds);
        }
        if (!string.Equals(AlignmentText(transcript), alignedText.ToString(), StringComparison.Ordinal)) return offsets;

        var position = 0;
        for (var index = 0; index < cues.Count; index++)
        {
            var next = position + AlignmentText(cues[index].Text).Length;
            if (next > position && starts.TryGetValue(position, out var start) &&
                ends.TryGetValue(next, out var end) && start >= 0 && end > start)
                offsets[index] = (start, end);
            position = next;
        }
        return offsets;
    }

    private static string AlignmentText(string text)
    {
        var normalized = new StringBuilder();
        foreach (var character in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(character)) normalized.Append(Rune.ToLowerInvariant(character));
        }
        return normalized.ToString();
    }
}
