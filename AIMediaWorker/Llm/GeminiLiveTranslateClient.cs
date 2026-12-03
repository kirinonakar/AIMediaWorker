using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;

namespace AIMediaWorker.Llm;

/// <summary>One transcription chunk returned by a Gemini Live session.</summary>
public sealed record GeminiLiveTranscription(
    string Text, bool IsInterim, long StartMicroseconds = 0, long EndMicroseconds = 0, bool Finished = false);

/// <summary>A speech activity boundary reported with its audio offset.</summary>
public sealed record GeminiLiveVoiceActivity(bool IsStart, long AudioOffsetMicroseconds);

/// <summary>
/// Streams 16 kHz mono PCM16 audio to the Gemini Live API. With Gemini 4 Live
/// Translate the same session returns the recognized source speech (input
/// transcription) and the translated transcript (output transcription), so live
/// captions need neither the local ASR model nor a separate text translation.
/// </summary>
public sealed class GeminiLiveTranslateClient : IAsyncDisposable
{
    public const string DefaultModel = "gemini-4-live-translate";
    private const string Endpoint = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _receiveCancellation = new();
    private readonly TaskCompletionSource _setupCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _receiveTask;

    public event EventHandler<GeminiLiveTranscription>? InputTranscriptionReceived;
    public event EventHandler<GeminiLiveTranscription>? OutputTranscriptionReceived;
    public event EventHandler<GeminiLiveVoiceActivity>? VoiceActivityReceived;
    public event EventHandler? TurnCompleted;
    public event EventHandler<Exception>? Failed;
    public event EventHandler<string?>? Disconnected;

    public bool IsOpen => _socket.State == WebSocketState.Open;

    public async Task ConnectAsync(
        string apiKey,
        string model,
        string targetLanguageCode,
        string? sourceLanguageCode = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var uri = new Uri($"{Endpoint}?key={Uri.EscapeDataString(apiKey)}");
        try
        {
            await _socket.ConnectAsync(uri, cancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Gemini Live did not respond to the connection request.");
        }
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCancellation.Token), CancellationToken.None);
        await SendSetupAsync(model, targetLanguageCode, sourceLanguageCode, cancellationToken).ConfigureAwait(false);
        // Audio sent before setupComplete can be dropped, so wait for the ack.
        try { await _setupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { throw new InvalidOperationException("Gemini Live did not acknowledge the session setup."); }
    }

    public async Task SendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken cancellationToken = default)
    {
        if (pcm16.IsEmpty || _socket.State != WebSocketState.Open) return;
        var message = new JsonObject
        {
            ["realtimeInput"] = new JsonObject
            {
                ["audio"] = new JsonObject
                {
                    ["mimeType"] = "audio/pcm;rate=16000",
                    ["data"] = Convert.ToBase64String(pcm16.Span)
                }
            }
        };
        var payload = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_socket.State != WebSocketState.Open) return;
            await SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
    }

    /// <summary>Flushes buffered audio so the final utterance is transcribed.</summary>
    public async Task SendAudioStreamEndAsync(CancellationToken cancellationToken = default)
    {
        if (_socket.State != WebSocketState.Open) return;
        var payload = Encoding.UTF8.GetBytes("{\"realtimeInput\":{\"audioStreamEnd\":true}}");
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_socket.State != WebSocketState.Open) return;
            await SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _receiveCancellation.Cancel();
        if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException) { }
        }
        if (_receiveTask is not null)
        {
            try { await _receiveTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await DisconnectAsync().ConfigureAwait(false); } catch (Exception) { }
        _receiveCancellation.Dispose();
        _sendGate.Dispose();
        _socket.Dispose();
    }

    internal static JsonObject CreateSetupMessage(string model, string targetLanguageCode, string? sourceLanguageCode)
    {
        var inputTranscription = new JsonObject();
        if (!string.IsNullOrWhiteSpace(sourceLanguageCode))
            inputTranscription["languageCodes"] = new JsonArray(sourceLanguageCode);
        return new JsonObject
        {
            ["setup"] = new JsonObject
            {
                ["model"] = $"models/{(string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim())}",
                ["inputAudioTranscription"] = inputTranscription,
                ["outputAudioTranscription"] = new JsonObject(),
                ["generationConfig"] = new JsonObject
                {
                    // Only audio is accepted as input; the generated audio itself
                    // is discarded and its transcript is shown as the translation.
                    ["responseModalities"] = new JsonArray("AUDIO"),
                    ["translationConfig"] = new JsonObject
                    {
                        ["targetLanguageCode"] = string.IsNullOrWhiteSpace(targetLanguageCode) ? "en" : targetLanguageCode,
                        ["echoTargetLanguage"] = true
                    }
                },
                // Live translation is used for whole films as well as live audio;
                // sliding-window compression keeps long sessions below the token limit.
                ["contextWindowCompression"] = new JsonObject { ["slidingWindow"] = new JsonObject() }
            }
        };
    }

    private async Task SendSetupAsync(string model, string targetLanguageCode, string? sourceLanguageCode, CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(CreateSetupMessage(model, targetLanguageCode, sourceLanguageCode).ToJsonString());
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
    }

    private async Task SendPayloadAsync(byte[] payload, CancellationToken cancellationToken)
    {
        // A stalled Live socket must surface as an error instead of looking frozen.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await _socket.SendAsync(payload, WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Gemini Live stopped accepting audio.");
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        string? closeReason = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    closeReason = string.IsNullOrWhiteSpace(_socket.CloseStatusDescription) ? null : _socket.CloseStatusDescription;
                    break;
                }
                // Server frames normally arrive as binary UTF-8 JSON.
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                HandleServerMessage(json);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { Failed?.Invoke(this, exception); }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
                _setupCompleted.TrySetCanceled(cancellationToken);
            else
                _setupCompleted.TrySetException(new InvalidOperationException(
                    closeReason ?? "The Gemini Live session closed before setup completed."));
            Disconnected?.Invoke(this, closeReason);
        }
    }

    private void HandleServerMessage(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return; }

        if (root?["setupComplete"] is not null)
        {
            _setupCompleted.TrySetResult();
            return;
        }
        if (root?["voiceActivity"] is JsonObject activity)
        {
            var isStart = string.Equals(ReadText(activity["type"]), "ACTIVITY_START", StringComparison.OrdinalIgnoreCase);
            VoiceActivityReceived?.Invoke(this, new GeminiLiveVoiceActivity(isStart, ReadOffset(activity["audioOffset"])));
            return;
        }
        if (root?["serverContent"] is not JsonObject content) return;

        if (content["interimInputTranscription"] is JsonObject interimNode &&
            ReadText(interimNode["text"]) is { Length: > 0 } interim)
            InputTranscriptionReceived?.Invoke(this, new GeminiLiveTranscription(
                interim, true, ReadOffset(interimNode["startOffset"]), ReadOffset(interimNode["endOffset"]),
                ReadFinished(interimNode)));
        if (content["inputTranscription"] is JsonObject inputNode &&
            ReadText(inputNode["text"]) is { Length: > 0 } input)
            InputTranscriptionReceived?.Invoke(this, new GeminiLiveTranscription(
                input, false, ReadOffset(inputNode["startOffset"]), ReadOffset(inputNode["endOffset"]),
                ReadFinished(inputNode)));
        if (content["outputTranscription"] is JsonObject outputNode &&
            ReadText(outputNode["text"]) is { Length: > 0 } output)
            OutputTranscriptionReceived?.Invoke(this, new GeminiLiveTranscription(
                output, false, ReadOffset(outputNode["startOffset"]), ReadOffset(outputNode["endOffset"]),
                ReadFinished(outputNode)));
        if (content["turnComplete"] is JsonValue turnComplete &&
            turnComplete.TryGetValue<bool>(out var completed) && completed)
            TurnCompleted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Parses a protobuf JSON duration such as "1.5s" into microseconds.</summary>
    internal static long ParseDurationMicroseconds(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return 0;
        if (text.EndsWith('s')) text = text[..^1];
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
               double.IsFinite(seconds) && seconds > 0
            ? (long)Math.Round(seconds * 1_000_000d)
            : 0;
    }

    private static long ReadOffset(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return ParseDurationMicroseconds(text);
            if (value.TryGetValue<double>(out var seconds))
                return seconds > 0 ? (long)Math.Round(seconds * 1_000_000d) : 0;
        }
        if (node is JsonObject duration)
            return ReadInteger(duration["seconds"]) * 1_000_000L + ReadInteger(duration["nanos"]) / 1_000L;
        return 0;
    }

    private static long ReadInteger(JsonNode? node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue<long>(out var number)) return number;
        return value.TryGetValue<string>(out var text) && long.TryParse(text, out number) ? number : 0;
    }

    private static bool ReadFinished(JsonObject node) =>
        node["finished"] is JsonValue value && value.TryGetValue<bool>(out var finished) && finished;

    private static string? ReadText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
