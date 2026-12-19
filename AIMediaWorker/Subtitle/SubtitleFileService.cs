using AIMediaWorker.Subtitle.Parsing;
using AIMediaWorker.Subtitle.Writing;

namespace AIMediaWorker.Subtitle;

/// <summary>Owns subtitle text decoding, format parsing, serialization, and file I/O.</summary>
public sealed class SubtitleFileService
{
    public async Task<SubtitleDocument> LoadAsync(string path, string? encodingName, CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var document = DecodeAndParse(path, bytes, encodingName);
        // SAMI is import-only. Detach it so Save As chooses a supported output format.
        document.MarkSaved(Path.GetExtension(path).Equals(".smi", StringComparison.OrdinalIgnoreCase) ? null : path);
        return document;
    }

    public SubtitleDocument DecodeAndParse(string pathOrUri, byte[] bytes, string? encodingName)
    {
        var detectKorean = Path.GetExtension(pathOrUri).Equals(".smi", StringComparison.OrdinalIgnoreCase);
        var text = SubtitleTextDecoder.Decode(bytes, ResolveEncoding(encodingName), detectKorean);
        var document = Parse(pathOrUri, text);
        document.IsLoadedFromFile = true;
        return document;
    }

    public static SubtitleDocument Parse(string pathOrUri, string text) =>
        Path.GetExtension(pathOrUri).ToLowerInvariant() switch
        {
            ".srt" => SrtParser.Parse(text),
            ".vtt" => VttParser.Parse(text),
            ".ass" or ".ssa" => AssParser.Parse(text),
            ".smi" => SmiParser.Parse(text),
            _ => throw new InvalidDataException("Unsupported subtitle format.")
        };

    private static (string Text, SubtitleSaveResult Result) Render(
        SubtitleTrack track, string path, SubtitleDisplayMode displayMode, string fontFamily)
    {
        var targetFormat = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".vtt" => "vtt",
            ".ass" or ".ssa" => "ass",
            _ => "srt"
        };
        var text = targetFormat switch
        {
            "vtt" => VttWriter.Write(track, displayMode),
            "ass" => AssWriter.Write(track, fontFamily, displayMode),
            _ => SrtWriter.Write(track, displayMode)
        };
        var styleLoss = !track.Format.Equals(targetFormat, StringComparison.OrdinalIgnoreCase) &&
                        track.Cues.Any(cue => !string.IsNullOrWhiteSpace(cue.Style));
        return (text, new SubtitleSaveResult(targetFormat, styleLoss));
    }

    public async Task<SubtitleSaveResult> SaveAsync(SubtitleTrack track, string path, SubtitleDisplayMode displayMode,
        string fontFamily, string? encodingName, CancellationToken cancellationToken = default)
    {
        var output = Render(track, path, displayMode, fontFamily);
        await WriteFilesAsync(path, output.Text, null, null, encodingName, false, cancellationToken);
        return output.Result;
    }

    public static string GetMediaBaseName(string? mediaSource, string fallback)
    {
        if (string.IsNullOrWhiteSpace(mediaSource)) return fallback;
        var path = Uri.TryCreate(mediaSource, UriKind.Absolute, out var uri)
            ? uri.IsFile ? uri.LocalPath : Uri.UnescapeDataString(uri.AbsolutePath)
            : mediaSource;
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        foreach (var character in Path.GetInvalidFileNameChars()) name = name.Replace(character, '_');
        return name;
    }

    public static string? GetOriginalPath(SubtitleTrack track, string selectedPath) =>
        track.Cues.Any(cue => !string.IsNullOrWhiteSpace(cue.Text)) &&
        track.Cues.Any(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText))
            ? Path.ChangeExtension(selectedPath, ".original" + Path.GetExtension(selectedPath))
            : null;

    public async Task<SubtitleDocumentSaveResult> SaveDocumentAsync(
        SubtitleTrack track, string selectedPath, string? mediaSource, SubtitleDisplayMode displayMode,
        string fontFamily, string? encodingName, CancellationToken cancellationToken = default,
        bool overwriteOriginal = false)
    {
        // Media names are picker suggestions only. Render both streams before yielding.
        var originalPath = GetOriginalPath(track, selectedPath);
        var primary = Render(track, selectedPath, originalPath is null ? displayMode : SubtitleDisplayMode.Translation, fontFamily);
        var original = originalPath is null ? null : Render(track, originalPath, SubtitleDisplayMode.Original, fontFamily).Text;
        await WriteFilesAsync(selectedPath, primary.Text, originalPath, original, encodingName, overwriteOriginal, cancellationToken);
        return new(selectedPath, originalPath, primary.Result.TargetFormat, primary.Result.HasStyleLoss);
    }

    private static async Task WriteFilesAsync(string path, string text, string? companion, string? original,
        string? encodingName, bool overwriteOriginal, CancellationToken token)
    {
        var encoding = ResolveEncoding(encodingName);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        var second = temp + ".original";
        var backup = temp + ".bak";
        var replaced = false;
        try
        {
            await File.WriteAllTextAsync(temp, text, encoding, token).ConfigureAwait(false);
            if (companion is not null)
                await File.WriteAllTextAsync(second, original!, encoding, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (companion is not null)
            {
                if (overwriteOriginal && File.Exists(companion))
                {
                    File.Replace(second, companion, backup);
                    replaced = true;
                }
                else File.Move(second, companion);
            }
            try { File.Move(temp, path, overwrite: true); }
            catch
            {
                if (replaced) File.Move(backup, companion!, overwrite: true);
                else if (companion is not null) File.Delete(companion);
                throw;
            }
            if (replaced) File.Delete(backup);
        }
        finally
        {
            File.Delete(temp);
            File.Delete(second);
        }
    }

    public static System.Text.Encoding ResolveEncoding(string? encodingName)
    {
        var name = string.IsNullOrWhiteSpace(encodingName) ? "utf-8" : encodingName.Trim();
        return name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || name.Equals("utf8", StringComparison.OrdinalIgnoreCase)
            ? new System.Text.UTF8Encoding(false, true)
            : System.Text.Encoding.GetEncoding(name, System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback);
    }
}

public sealed record SubtitleSaveResult(string TargetFormat, bool HasStyleLoss);
public sealed record SubtitleDocumentSaveResult(
    string PrimaryPath, string? OriginalPath, string TargetFormat, bool HasStyleLoss);
