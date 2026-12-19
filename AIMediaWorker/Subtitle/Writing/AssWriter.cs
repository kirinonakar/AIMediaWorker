using System.Text;
using AIMediaWorker.Settings;

namespace AIMediaWorker.Subtitle.Writing;

public static class AssWriter
{
    private const string HeaderPrefix = "[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n";
    private const string EventsHeader = "\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n";

    public static string Write(SubtitleTrack track, string? fontFamily = null, SubtitleDisplayMode displayMode = SubtitleDisplayMode.Original)
    {
        ArgumentNullException.ThrowIfNull(track);
        return Write(track.Cues.Select(cue => new AssCueSnapshot(cue.Id, cue.StartMicroseconds, cue.EndMicroseconds, cue.GetDisplayText(displayMode), cue.Style, cue.Speaker, cue.AssFields)).ToArray(), track.NativeHeader, fontFamily);
    }

    public static string Write(SubtitleTrack track, SubtitleDisplayMode displayMode, string? fontFamily = null) =>
        Write(track, fontFamily, displayMode);

    public static string Write(IReadOnlyList<AssCueSnapshot> cues, string? nativeHeader, string? fontFamily = null)
    {
        ArgumentNullException.ThrowIfNull(cues);
        var lines = (nativeHeader ?? "").Replace("\r\n", "\n").Split('\n');
        var events = Array.FindIndex(lines, line => line.Trim().Equals("[Events]", StringComparison.OrdinalIgnoreCase));
        if (events < 0)
        {
            lines = CreateHeader(fontFamily).TrimEnd().Split('\n');
            events = Array.IndexOf(lines, "[Events]");
        }
        var end = events + 1;
        string[] format = ["Layer", "Start", "End", "Style", "Name", "MarginL", "MarginR", "MarginV", "Effect", "Text"];
        while (end < lines.Length && !lines[end].TrimStart().StartsWith('['))
        {
            if (lines[end].StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                format = lines[end][7..].Split(',', StringSplitOptions.TrimEntries);
            end++;
        }
        var columns = format.Select(key => key.ToUpperInvariant()).ToArray();
        var builder = new StringBuilder();
        for (var i = 0; i < end; i++) builder.AppendLine(lines[i]);
        foreach (var cue in cues.OrderBy(c => c.StartMicroseconds))
        {
            if (cue.StartMicroseconds < 0 || cue.EndMicroseconds <= cue.StartMicroseconds) throw new InvalidDataException("Invalid subtitle time range.");
            builder.Append("Dialogue: ");
            for (var i = 0; i < format.Length; i++)
            {
                if (i > 0) builder.Append(',');
                var key = columns[i];
                builder.Append(key switch
                {
                    "START" => SubtitleTime.FormatAss(cue.StartMicroseconds),
                    "END" => SubtitleTime.FormatAss(cue.EndMicroseconds),
                    "STYLE" => string.IsNullOrWhiteSpace(cue.Style) ? "Default" : cue.Style,
                    "NAME" => cue.Speaker ?? "",
                    "TEXT" => cue.Text.ReplaceLineEndings("\\N"),
                    _ => cue.AssFields?.GetValueOrDefault(format[i]) ?? (key switch
                    {
                        "LAYER" or "MARGINL" or "MARGINR" or "MARGINV" => "0",
                        "MARKED" => "Marked=0",
                        _ => ""
                    })
                });
            }
            builder.AppendLine();
        }
        for (var i = end; i < lines.Length; i++) builder.AppendLine(lines[i]);
        return builder.ToString();
    }

    private static string CreateHeader(string? fontFamily)
    {
        var font = string.IsNullOrWhiteSpace(fontFamily) ? SubtitleSettings.DefaultFontFamily : fontFamily.Trim();
        font = font.Replace(',', ' ').Replace('\r', ' ').Replace('\n', ' ');
        return $"{HeaderPrefix}Style: Default,{font},54,&H00FFFFFF,&H000000FF,&H00101010,&H80000000,0,0,0,0,100,100,0,0,1,2,1,2,60,60,45,1\n{EventsHeader}";
    }
}

public readonly record struct AssCueSnapshot(Guid Id, long StartMicroseconds, long EndMicroseconds, string Text, string? Style, string? Speaker, IReadOnlyDictionary<string, string>? AssFields = null);
