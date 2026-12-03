using System.Buffers.Binary;
using System.Text;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

internal static class GeminiLiveCueStartAlignment
{
    private const long MinimumRemainingMicroseconds = 100_000;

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

    public static void Refine(IReadOnlyList<SubtitleCue> cues, Func<string, IReadOnlyList<AsrWord>?> alignSource)
    {
        var transcript = string.Join(' ', cues.Select(cue => cue.Text));
        var words = alignSource(transcript);
        if (words is null || words.Count == 0) return;

        // The aligner uses different word boundaries for languages such as Japanese.
        // Match the text by character so a cue can use its first word in the aligned stream.
        var offsets = new Dictionary<int, long>();
        var alignedText = new StringBuilder();
        foreach (var word in words)
        {
            var key = AlignmentText(word.Text);
            if (key.Length == 0) continue;
            offsets.Add(alignedText.Length, word.StartMicroseconds);
            alignedText.Append(key);
        }
        if (!string.Equals(AlignmentText(transcript), alignedText.ToString(), StringComparison.Ordinal)) return;

        var position = 0;
        foreach (var cue in cues)
        {
            var length = AlignmentText(cue.Text).Length;
            if (length > 0 && offsets.TryGetValue(position, out var start) &&
                start > cue.StartMicroseconds && start <= cue.EndMicroseconds - MinimumRemainingMicroseconds)
                cue.StartMicroseconds = start;
            position += length;
        }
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
