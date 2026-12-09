namespace AIMediaWorker.Localization;

/// <summary>
/// Resolves user-facing text for code that is shared with AIMediaWorker.Core, which cannot
/// reference the WinUI resource stack. The app installs the resource-backed resolver at
/// startup; other hosts fall back to the English defaults below.
/// </summary>
public static class UserMessageSource
{
    private static readonly Dictionary<string, string> Fallbacks = new(StringComparer.Ordinal)
    {
        ["CrispAsrLiveRuntimeMissingMessage"] = "The CrispASR runtime (crispasr.dll) was not found. Install or upgrade CrispASR in Settings → ASR installation.",
        ["CrispAsrLiveModelMissingMessage"] = "The selected ASR model was not found. Install it in Settings → ASR installation.",
        ["CrispAsrLiveTranslationModelMissingMessage"] = "The Hy-MT3 translation model was not found. Install it in Settings → ASR installation."
    };

    /// <summary>Installed by the UI layer; returns null when the key has no resource.</summary>
    public static Func<string, string?>? Resolver { get; set; }

    public static string Get(string key)
    {
        try
        {
            if (Resolver?.Invoke(key) is { Length: > 0 } text) return text;
        }
        catch (Exception)
        {
            // Fall through to the built-in text when resources are unavailable.
        }
        return Fallbacks.TryGetValue(key, out var fallback) ? fallback : key;
    }
}
