using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIMediaWorker.Llm.Providers;

public sealed class GoogleProvider : ILlmProvider, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly string _apiKey;

    public GoogleProvider(string apiKey, HttpClient? httpClient = null)
    {
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? throw new ArgumentException("A Google API key is required.", nameof(apiKey)) : apiKey;
        _httpClient = httpClient ?? new HttpClient { BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/"), Timeout = TimeSpan.FromMinutes(5) };
        if (_httpClient.BaseAddress is null) _httpClient.BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/");
        _ownsClient = httpClient is null;
    }

    public string Id => "Google";
    public string DisplayName => "Google Gemini";
    public LlmProviderCapabilities Capabilities { get; } = new(true, true, true, true, true, true);

    public async Task<IReadOnlyList<LlmModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"models?key={Uri.EscapeDataString(_apiKey)}");
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var root = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken).ConfigureAwait(false);
        return root?["models"]?.AsArray().Select(item => item?["name"]?.GetValue<string>()).Where(name => name?.StartsWith("models/") == true).Select(name => new LlmModel(name![7..], itemDisplay(name))).ToArray() ?? [];
        static string itemDisplay(string name) => name[7..];
    }

    public async Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, LlmGenerationOptions options, CancellationToken cancellationToken = default)
    {
        var body = CreateGenerationBody(model, systemPrompt, userPrompt, options);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(_apiKey)}") { Content = JsonContent.Create(body, options: LlmJson.Options) };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var root = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken).ConfigureAwait(false);
        var text = JoinResponseText(root);
        return text.Length > 0 ? text : throw new LlmProviderException(Id, "Google Gemini returned no generated text.");
    }

    public async Task<string> GenerateWithImageAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        ReadOnlyMemory<byte> imageBytes,
        string imageMediaType,
        LlmGenerationOptions options,
        CancellationToken cancellationToken = default)
    {
        if (imageBytes.IsEmpty) throw new ArgumentException("Image data is required.", nameof(imageBytes));
        var body = CreateGenerationBody(model, systemPrompt, userPrompt, options);
        body["contents"]![0]!["parts"] = new JsonArray(
            new JsonObject { ["text"] = userPrompt },
            new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = imageMediaType,
                    ["data"] = Convert.ToBase64String(imageBytes.Span)
                }
            });
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(_apiKey)}")
        { Content = JsonContent.Create(body, options: LlmJson.Options) };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var root = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken).ConfigureAwait(false);
        var text = JoinResponseText(root);
        return text.Length > 0 ? text : throw new LlmProviderException(Id, "Google Gemini returned no generated text.");
    }

    public async IAsyncEnumerable<string> GenerateStreamingAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        LlmGenerationOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = CreateGenerationBody(model, systemPrompt, userPrompt, options);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse&key={Uri.EscapeDataString(_apiKey)}")
        { Content = JsonContent.Create(body, options: LlmJson.Options) };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            JsonNode? root;
            try { root = JsonNode.Parse(line[5..].Trim()); }
            catch (JsonException) { continue; }
            var text = JoinResponseText(root);
            if (!string.IsNullOrEmpty(text)) yield return text;
        }
    }

    private static string JoinResponseText(JsonNode? root)
    {
        if (root?["candidates"]?[0]?["content"]?["parts"] is not JsonArray parts) return string.Empty;
        var builder = new StringBuilder();
        foreach (var part in parts)
        {
            // Thinking models can prepend thought parts, and Gemma may answer with an empty first part.
            if (part?["thought"] is JsonValue thought && thought.TryGetValue<bool>(out var isThought) && isThought) continue;
            if (part?["text"]?.GetValue<string>() is { } partText) builder.Append(partText);
        }
        return builder.ToString();
    }

    public Settings.ThinkingLevel ResolveThinkingLevel(string model, Settings.ThinkingLevel level)
    {
        // Default leaves the level choice to the server.
        if (level == Settings.ThinkingLevel.Default) return level;
        if (model.Contains("gemini-2.5", StringComparison.OrdinalIgnoreCase))
        {
            // Gemini 2.5 uses budgets: Pro keeps a large server default when the config is omitted, and the
            // 8,192 medium budget already needs the high-level output allowance.
            if (model.Contains("pro", StringComparison.OrdinalIgnoreCase) && (level is Settings.ThinkingLevel.Off or Settings.ThinkingLevel.Minimal))
                return Settings.ThinkingLevel.High;
            return level == Settings.ThinkingLevel.Medium ? Settings.ThinkingLevel.High : level;
        }
        if (NearestSupportedLevel(model, level) is not { } nearest) return level;
        return nearest switch
        {
            0 => Settings.ThinkingLevel.Minimal,
            1 => Settings.ThinkingLevel.Low,
            2 => Settings.ThinkingLevel.Medium,
            3 => Settings.ThinkingLevel.High,
            _ => Settings.ThinkingLevel.XHigh
        };
    }

    private static JsonObject CreateGenerationBody(string model, string systemPrompt, string userPrompt, LlmGenerationOptions options)
    {
        var generation = new JsonObject();
        if (options.Temperature is { } temperature) generation["temperature"] = temperature;
        if (options.MaximumOutputTokens is { } maximum) generation["maxOutputTokens"] = maximum;
        if (options.StructuredOutput) generation["responseMimeType"] = "application/json";
        if (CreateThinkingConfig(model, options.ThinkingLevel) is { } thinking) generation["thinkingConfig"] = thinking;
        return new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = systemPrompt }) },
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = userPrompt }) }),
            ["generationConfig"] = generation
        };
    }

    public void Dispose() { if (_ownsClient) _httpClient.Dispose(); }

    // Thinking levels ordered from least to most reasoning.
    private static readonly string[] ThinkingLadder = ["minimal", "low", "medium", "high", "xhigh"];

    private static JsonObject? CreateThinkingConfig(string model, Settings.ThinkingLevel level)
    {
        if (level == Settings.ThinkingLevel.Default) return null;
        if (model.Contains("gemma", StringComparison.OrdinalIgnoreCase))
        {
            // Gemma toggles thinking only: "minimal" disables it and "high" enables it. Gemma 3 has no thinking mode.
            if (!IsGemma4(model)) return null;
            return new JsonObject { ["thinkingLevel"] = ClosestThinkingLevel(model, level) };
        }
        if (model.Contains("gemini-2.5", StringComparison.OrdinalIgnoreCase))
        {
            // Gemini 2.5 Pro cannot disable thinking, so Off and Minimal fall back to the server default.
            if ((level is Settings.ThinkingLevel.Off or Settings.ThinkingLevel.Minimal) && model.Contains("pro", StringComparison.OrdinalIgnoreCase)) return null;
            var budget = level switch
            {
                Settings.ThinkingLevel.Off or Settings.ThinkingLevel.Minimal => 0,
                Settings.ThinkingLevel.Low => 1024,
                Settings.ThinkingLevel.Medium => 8192,
                Settings.ThinkingLevel.High => 24576,
                Settings.ThinkingLevel.XHigh or Settings.ThinkingLevel.Max => model.Contains("pro", StringComparison.OrdinalIgnoreCase) ? 32768 : 24576,
                _ => -1
            };
            return new JsonObject { ["thinkingBudget"] = budget };
        }
        // Each model documents its own levels and rejects the rest, so never forward an unsupported value.
        var wireLevel = ClosestThinkingLevel(model, level);
        return wireLevel is null ? null : new JsonObject { ["thinkingLevel"] = wireLevel };
    }

    private static string? ClosestThinkingLevel(string model, Settings.ThinkingLevel level) =>
        NearestSupportedLevel(model, level) is { } nearest ? ThinkingLadder[nearest] : null;

    private static int? NearestSupportedLevel(string model, Settings.ThinkingLevel level)
    {
        var supported = SupportedThinkingLevels(model);
        if (supported.Length == 0) return null;
        var requested = level switch
        {
            Settings.ThinkingLevel.Off or Settings.ThinkingLevel.Minimal => 0,
            Settings.ThinkingLevel.Low => 1,
            Settings.ThinkingLevel.Medium => 2,
            Settings.ThinkingLevel.High => 3,
            _ => 4
        };
        var nearest = supported[0];
        foreach (var candidate in supported)
            if (Math.Abs(candidate - requested) <= Math.Abs(nearest - requested)) nearest = candidate;
        return nearest;
    }

    private static int[] SupportedThinkingLevels(string model)
    {
        var name = model.ToLowerInvariant();
        if (name.Contains("gemma")) return IsGemma4(name) ? [0, 3] : [];
        if (name.Contains("gemini-4"))
        {
            if (name.Contains("-carbon") || name.Contains("-argon")) return [1, 2, 3];
            if (name.Contains("-neon") || name.Contains("-hydrogen")) return [1, 2, 3, 4];
            // Unconfirmed Gemini 4 variants stay on low..high until their documented range is known.
            return [1, 2, 3];
        }
        if (name.Contains("nano-banana")) return [0, 2, 3];
        if (!name.Contains("gemini-3")) return [];
        if (name.Contains("flash-lite-image")) return [0, 3];
        if (name.Contains("-pro")) return name.Contains("3.1-pro") ? [1, 2, 3] : [1, 3];
        // Gemini 3.8 (and 3.7) Flash dropped "minimal"; every earlier Flash and Flash-Lite model accepts it.
        if (name.Contains("3.8-flash") || name.Contains("3.7-flash")) return [1, 2, 3];
        return [0, 1, 2, 3];
    }

    // Model ids sometimes use "gemma4" without the dash, so accept both spellings.
    private static bool IsGemma4(string model) =>
        model.Contains("gemma-4", StringComparison.OrdinalIgnoreCase) || model.Contains("gemma4", StringComparison.OrdinalIgnoreCase);

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try { response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false); }
        catch (HttpRequestException exception) { throw new LlmProviderException(Id, "Google Gemini could not be reached.", exception.StatusCode is null ? null : (int)exception.StatusCode, exception); }
        if (response.IsSuccessStatusCode) return response;
        var status = (int)response.StatusCode; response.Dispose(); throw new LlmProviderException(Id, $"Google Gemini returned HTTP {status}.", status);
    }
}
