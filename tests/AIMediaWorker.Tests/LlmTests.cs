using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;
using AIMediaWorker.Llm.Providers;
using AIMediaWorker.Settings;
using System.Net;

namespace AIMediaWorker.Tests;

public sealed class LlmTests
{
    [Fact]
    public async Task VlmRecognitionSendsImageAndReturnsSourceWithTranslation()
    {
        var provider = new VisionFakeProvider("{\"sourceText\":\"Hello\",\"translation\":\"안녕하세요\"}");

        var result = await new LlmService(provider, "vision-model").RecognizeAndTranslateImageAsync(
            new byte[] { 1, 2, 3 },
            "Korean");

        Assert.Equal("Hello", result.SourceText);
        Assert.Equal("안녕하세요", result.Translation);
        Assert.Equal(new byte[] { 1, 2, 3 }, provider.ImageBytes);
        Assert.Contains("Korean", provider.UserPrompt);
    }

    [Fact]
    public async Task OpenAiCompatibleVisionRequestUsesImageDataUrl()
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}")
            };
        }));
        using var provider = new OllamaProvider(httpClient: http);

        await provider.GenerateWithImageAsync(
            "vision-model", "system", "read image", new byte[] { 1, 2, 3 }, "image/png", new LlmGenerationOptions());

        Assert.Contains("data:image/png;base64,AQID", body);
        Assert.Contains("image_url", body);
        Assert.Contains("read image", body);
    }

    [Fact]
    public async Task OpenCodeZenSendsOneStableSessionHeaderAcrossRequests()
    {
        var sessionIds = new List<string>();
        using var http = new HttpClient(new CaptureHandler(request =>
        {
            sessionIds.Add(request.Headers.GetValues("x-opencode-session").Single());
            var content = request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
                ? "{\"data\":[]}"
                : "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }));
        using var provider = new OpenCodeZenProvider(httpClient: http);

        await provider.GetModelsAsync();
        await provider.GenerateAsync("model", "system", "user", new LlmGenerationOptions());

        Assert.Equal(2, sessionIds.Count);
        Assert.All(sessionIds, sessionId => Assert.True(Guid.TryParse(sessionId, out _)));
        Assert.Equal(sessionIds[0], sessionIds[1]);
    }

    [Fact]
    public async Task GoogleVisionRequestUsesInlineImageData()
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"\",\"thought\":true},{\"text\":\"ok\"}]}}]}")
            };
        }));
        using var provider = new GoogleProvider("test-key", http);

        var text = await provider.GenerateWithImageAsync(
            "gemini-test", "system", "read image", new byte[] { 1, 2, 3 }, "image/png", new LlmGenerationOptions());

        Assert.Equal("ok", text);
        Assert.Contains("inlineData", body);
        Assert.Contains("\"mimeType\":\"image/png\"", body);
        Assert.Contains("\"data\":\"AQID\"", body);
    }

    [Theory]
    [InlineData("gemini-3-pro-preview", ThinkingLevel.Off, "low")]
    [InlineData("gemini-3-pro-preview", ThinkingLevel.Medium, "high")]
    [InlineData("gemini-3.1-pro-preview", ThinkingLevel.Off, "low")]
    [InlineData("gemini-3-flash-preview", ThinkingLevel.Off, "minimal")]
    [InlineData("gemini-3-flash-preview", ThinkingLevel.Minimal, "minimal")]
    [InlineData("gemini-3.1-pro-preview", ThinkingLevel.Medium, "medium")]
    [InlineData("gemini-3.1-flash-lite", ThinkingLevel.Minimal, "minimal")]
    [InlineData("gemini-3.6-flash", ThinkingLevel.Minimal, "minimal")]
    [InlineData("gemini-3.8-flash", ThinkingLevel.Minimal, "low")]
    [InlineData("gemini-4-hydrogen", ThinkingLevel.Max, "xhigh")]
    [InlineData("gemini-4-hydrogen", ThinkingLevel.XHigh, "xhigh")]
    [InlineData("gemini-4-hydrogen", ThinkingLevel.Off, "low")]
    [InlineData("gemini-4-carbon", ThinkingLevel.Max, "high")]
    [InlineData("gemini-4-carbon", ThinkingLevel.Minimal, "low")]
    [InlineData("gemini-4-neon", ThinkingLevel.XHigh, "xhigh")]
    [InlineData("gemini-4-flash", ThinkingLevel.XHigh, "high")]
    [InlineData("gemma-4-31b-it", ThinkingLevel.Off, "minimal")]
    [InlineData("gemma-4-31b-it", ThinkingLevel.Minimal, "minimal")]
    [InlineData("gemma4-31b-it", ThinkingLevel.Minimal, "minimal")]
    [InlineData("gemma-4-26b-a4b-it", ThinkingLevel.Low, "minimal")]
    [InlineData("gemma-4-31b-it", ThinkingLevel.High, "high")]
    public async Task GoogleMapsThinkingLevelToLevelsSupportedByModel(string model, ThinkingLevel level, string wireLevel)
    {
        using var document = await CaptureGoogleGenerationAsync(model, level);

        Assert.Equal(wireLevel, document.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
    }

    [Theory]
    [InlineData("gemma-3-27b-it", ThinkingLevel.High)]
    [InlineData("gemini-2.5-pro", ThinkingLevel.Off)]
    [InlineData("gemini-2.5-pro", ThinkingLevel.Minimal)]
    public async Task GoogleOmitsThinkingConfigForModelsWithoutSupport(string model, ThinkingLevel level)
    {
        using var document = await CaptureGoogleGenerationAsync(model, level);

        Assert.False(document.RootElement.GetProperty("generationConfig").TryGetProperty("thinkingConfig", out _));
    }

    [Fact]
    public async Task GoogleKeepsThinkingBudgetForGemini25()
    {
        using var off = await CaptureGoogleGenerationAsync("gemini-2.5-flash", ThinkingLevel.Off);
        using var minimal = await CaptureGoogleGenerationAsync("gemini-2.5-flash", ThinkingLevel.Minimal);
        using var high = await CaptureGoogleGenerationAsync("gemini-2.5-flash", ThinkingLevel.High);

        Assert.Equal(0, off.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32());
        Assert.Equal(0, minimal.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32());
        Assert.Equal(24576, high.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32());
    }

    [Fact]
    public async Task GoogleSkipsThoughtPartsWhenReadingGeneratedText()
    {
        using var http = new HttpClient(new CaptureHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"\",\"thought\":true},{\"text\":\"번역 결과\"}]}}]}")
        })));
        using var provider = new GoogleProvider("test-key", http);

        var text = await provider.GenerateAsync("gemma-4-31b-it", "system", "user", new LlmGenerationOptions(ThinkingLevel.Minimal));

        Assert.Equal("번역 결과", text);
    }

    [Fact]
    public async Task GoogleStreamingSkipsThoughtParts()
    {
        const string events = "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"생각\",\"thought\":true}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"번역\"}]}}]}\n\n";
        using var http = new HttpClient(new CaptureHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(events) })));
        using var provider = new GoogleProvider("test-key", http);
        var chunks = new List<string>();

        await foreach (var chunk in provider.GenerateStreamingAsync(
            "gemma-4-31b-it", "system", "user", new LlmGenerationOptions(ThinkingLevel.Minimal))) chunks.Add(chunk);

        Assert.Equal(["번역"], chunks);
    }

    private static async Task<System.Text.Json.JsonDocument> CaptureGoogleGenerationAsync(string model, ThinkingLevel level)
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]}}]}") };
        }));
        using var provider = new GoogleProvider("test-key", http);

        await provider.GenerateAsync(model, "system", "user", new LlmGenerationOptions(level));

        return System.Text.Json.JsonDocument.Parse(body!);
    }

    [Fact]
    public async Task TranslationMapsByIdWithoutChangingTimestamps()
    {
        var first = new SubtitleCue { StartMicroseconds = 1_000_000, EndMicroseconds = 2_000_000, Text = "One" };
        var second = new SubtitleCue { StartMicroseconds = 3_000_000, EndMicroseconds = 4_000_000, Text = "Two" };
        var provider = new FakeProvider(prompt => $"{{\"items\":[{{\"id\":\"{second.Id}\",\"text\":\"둘\"}},{{\"id\":\"{first.Id}\",\"text\":\"하나\"}}]}}");
        var service = new LlmService(provider, "fake");
        var result = await service.TranslateAsync([first, second], "Korean");
        Assert.Equal("하나", result[first.Id]);
        Assert.Equal("둘", result[second.Id]);
        Assert.Equal(1_000_000, first.StartMicroseconds);
        Assert.Equal(4_000_000, second.EndMicroseconds);
    }

    [Fact]
    public async Task TranslationRetriesWhenProviderReturnsInvalidJson()
    {
        var calls = 0;
        var cue = new SubtitleCue { StartMicroseconds = 0, EndMicroseconds = 1_000_000, Text = "Hello" };
        var provider = new FakeProvider(_ => ++calls == 1
            ? "This is not JSON"
            : $"{{\"items\":[{{\"id\":\"{cue.Id}\",\"text\":\"안녕하세요\"}}]}}");

        var translated = await new LlmService(provider, "fake").TranslateAsync([cue], "Korean");

        Assert.Equal(2, calls);
        Assert.Equal("안녕하세요", translated[cue.Id]);
    }

    [Fact]
    public async Task TranslationProcessesDynamicBatchesAndReportsEachCompletedBatch()
    {
        var calls = 0;
        var batchSizes = new List<int>();
        var completed = new List<int>();
        var provider = new FakeProvider(prompt =>
        {
            calls++;
            using var document = ParseTranslationPayload(prompt);
            var items = document.RootElement.GetProperty("targetItems").EnumerateArray().Select(item => new
            {
                Id = item.GetProperty("id").GetGuid(),
                Text = $"번역-{item.GetProperty("text").GetString()}"
            }).ToArray();
            batchSizes.Add(items.Length);
            return System.Text.Json.JsonSerializer.Serialize(new { items = items.Select(item => new { id = item.Id, text = item.Text }) });
        });
        var cues = Enumerable.Range(1, 18).Select(index => new SubtitleCue { StartMicroseconds = index * 1_000_000L, EndMicroseconds = (index + 1) * 1_000_000L, Text = $"cue-{index}" }).ToArray();
        var service = new LlmService(provider, "fake");

        var result = await service.TranslateAsync(cues, "Korean", batchCompleted: (batch, _) =>
        {
            completed.Add(batch.Completed);
            return Task.CompletedTask;
        });

        Assert.Equal(2, calls);
        Assert.Equal([10, 8], batchSizes);
        Assert.Equal([10, 18], completed);
        Assert.Equal(18, result.Count);
    }

    [Fact]
    public async Task TranslationUsesFutureContextAndRollsAcceptedTranslationsForward()
    {
        var payloads = new List<System.Text.Json.JsonElement>();
        var provider = new FakeProvider(prompt =>
        {
            using var document = ParseTranslationPayload(prompt);
            payloads.Add(document.RootElement.Clone());
            var items = document.RootElement.GetProperty("targetItems").EnumerateArray().Select(item => new
            {
                id = item.GetProperty("id").GetGuid(),
                text = $"번역-{item.GetProperty("text").GetString()}"
            }).ToArray();
            return System.Text.Json.JsonSerializer.Serialize(new { items });
        });
        var cues = Enumerable.Range(1, 16).Select(index => new SubtitleCue
        {
            StartMicroseconds = index * 1_000_000L,
            EndMicroseconds = index * 1_000_000L + 900_000,
            Text = $"cue-{index}"
        }).ToArray();

        await new LlmService(provider, "fake").TranslateAsync(cues, "Korean", contextCues: cues);

        Assert.Equal(2, payloads.Count);
        Assert.Empty(payloads[0].GetProperty("contextBefore").EnumerateArray());
        Assert.Equal(5, payloads[0].GetProperty("contextAfter").GetArrayLength());
        var rollingContext = payloads[1].GetProperty("contextBefore");
        Assert.Equal(5, rollingContext.GetArrayLength());
        Assert.Equal("cue-6", rollingContext[0].GetProperty("source").GetString());
        Assert.Equal("번역-cue-6", rollingContext[0].GetProperty("translation").GetString());
        Assert.Equal("번역-cue-10", rollingContext[4].GetProperty("translation").GetString());
        Assert.Empty(payloads[1].GetProperty("contextAfter").EnumerateArray());
    }

    [Fact]
    public async Task TranslationKeepsAContinuedSentenceInsideOneDynamicBatch()
    {
        var batchSizes = new List<int>();
        var cues = Enumerable.Range(1, 20).Select(index => new SubtitleCue
        {
            StartMicroseconds = index * 1_000_000L,
            EndMicroseconds = index * 1_000_000L + 900_000,
            Text = index switch
            {
                9 => "I don't think",
                10 => "we should be doing",
                11 => "this anymore.",
                _ => $"Sentence {index}."
            }
        }).ToArray();
        var provider = new FakeProvider(prompt =>
        {
            using var document = ParseTranslationPayload(prompt);
            var targets = document.RootElement.GetProperty("targetItems").EnumerateArray().ToArray();
            batchSizes.Add(targets.Length);
            var items = targets.Select(item => new
            {
                id = item.GetProperty("id").GetGuid(),
                text = item.GetProperty("text").GetString()
            });
            return System.Text.Json.JsonSerializer.Serialize(new { items });
        });

        await new LlmService(provider, "fake").TranslateAsync(cues, "Korean");

        Assert.Equal([11, 9], batchSizes);
    }

    [Fact]
    public async Task TranslationEndsADynamicBatchAtAThreeSecondSceneBreak()
    {
        var batchSizes = new List<int>();
        var cues = Enumerable.Range(1, 20).Select(index =>
        {
            var start = index * 1_000_000L + (index >= 9 ? 3_000_000L : 0);
            return new SubtitleCue
            {
                StartMicroseconds = start,
                EndMicroseconds = start + 900_000,
                Text = $"cue-{index}"
            };
        }).ToArray();
        var provider = new FakeProvider(prompt =>
        {
            using var document = ParseTranslationPayload(prompt);
            var targets = document.RootElement.GetProperty("targetItems").EnumerateArray().ToArray();
            batchSizes.Add(targets.Length);
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                items = targets.Select(item => new
                {
                    id = item.GetProperty("id").GetGuid(),
                    text = item.GetProperty("text").GetString()
                })
            });
        });

        await new LlmService(provider, "fake").TranslateAsync(cues, "Korean");

        Assert.Equal([8, 12], batchSizes);
    }

    [Fact]
    public async Task TranslationFallsBackToResponseOrderWhenCueIdsAreMissing()
    {
        var first = new SubtitleCue { StartMicroseconds = 0, EndMicroseconds = 1_000_000, Text = "おはよう" };
        var second = new SubtitleCue { StartMicroseconds = 1_000_000, EndMicroseconds = 2_000_000, Text = "元気？" };
        var provider = new FakeProvider(_ => "Here is the JSON:\n{\"items\":[{\"translation\":\"좋은 아침\"},{\"translation\":\"잘 지내？\"}]}\n");

        var translated = await new LlmService(provider, "fake").TranslateAsync([first, second], "Korean");

        Assert.Equal("좋은 아침", translated[first.Id]);
        Assert.Equal("잘 지내？", translated[second.Id]);
    }

    [Fact]
    public async Task TranslationKeepsUsableItemsWhenProviderOmitsOneCue()
    {
        var first = new SubtitleCue { StartMicroseconds = 0, EndMicroseconds = 1_000_000, Text = "One" };
        var second = new SubtitleCue { StartMicroseconds = 1_000_000, EndMicroseconds = 2_000_000, Text = "Two" };
        var provider = new FakeProvider(_ => $"{{\"items\":[{{\"id\":\"{second.Id}\",\"text\":\"둘\"}}]}}");

        var translated = await new LlmService(provider, "fake").TranslateAsync([first, second], "Korean");

        Assert.Single(translated);
        Assert.Equal("둘", translated[second.Id]);
    }

    [Fact]
    public async Task LiveTranslationSendsOnlyStableDeltaWithReadOnlyContext()
    {
        string? prompt = null;
        var provider = new FakeProvider(value =>
        {
            prompt = value;
            return "좋은 생각입니다";
        });

        var translated = await new LlmService(provider, "fake").TranslateLiveAsync(
            "a good idea",
            "I think this is",
            "이건",
            "Korean");

        Assert.Equal("좋은 생각입니다", translated);
        Assert.Contains("NEW_STABLE_TEXT:\na good idea", prompt, StringComparison.Ordinal);
        Assert.Contains("CONTEXT_BEFORE:\nI think this is", prompt, StringComparison.Ordinal);
        Assert.Contains("TRANSLATED_PREFIX:\n이건", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveTranslationSizesBudgetFromAppliedGemmaLevel()
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"번역\"}]}}]}\n\n")
            };
        }));
        using var provider = new GoogleProvider("test-key", http);

        var translated = await new LlmService(provider, "gemma-4-31b-it", ThinkingLevel.Medium)
            .TranslateLiveAsync("hello", "", "", "Korean");

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        Assert.Equal("번역", translated);
        Assert.Equal(8_192, document.RootElement.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
    }

    [Theory]
    [InlineData(ThinkingLevel.Default, 8_192)]
    [InlineData(ThinkingLevel.Off, 512)]
    [InlineData(ThinkingLevel.Minimal, 512)]
    [InlineData(ThinkingLevel.Low, 2_048)]
    [InlineData(ThinkingLevel.Medium, 4_096)]
    [InlineData(ThinkingLevel.High, 8_192)]
    [InlineData(ThinkingLevel.XHigh, 16_384)]
    [InlineData(ThinkingLevel.Max, 16_384)]
    public async Task LiveTranslationSizesOutputBudgetByAppliedLevel(ThinkingLevel level, int expected)
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"번역\"}}]}\n\n")
            };
        }));
        using var provider = new OllamaCloudProvider("test-key", http);

        await new LlmService(provider, "model", level).TranslateLiveAsync("hello", "", "", "Korean");

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        Assert.Equal(expected, document.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task LiveTranslationBudgetsGemini25ProServerDefaultReasoning()
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"번역\"}]}}]}\n\n")
            };
        }));
        using var provider = new GoogleProvider("test-key", http);

        await new LlmService(provider, "gemini-2.5-pro", ThinkingLevel.Off)
            .TranslateLiveAsync("hello", "", "", "Korean");

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        var generation = document.RootElement.GetProperty("generationConfig");
        Assert.False(generation.TryGetProperty("thinkingConfig", out _));
        Assert.Equal(8_192, generation.GetProperty("maxOutputTokens").GetInt32());
    }

    [Fact]
    public async Task OpenAiCompatibleProviderYieldsServerSentTranslationTokens()
    {
        const string events = "data: {\"choices\":[{\"delta\":{\"content\":\"좋은 \"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"생각\"}}]}\n\n" +
            "data: [DONE]\n\n";
        using var http = new HttpClient(new CaptureHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(events) })));
        using var provider = new OllamaProvider(httpClient: http);
        var chunks = new List<string>();

        Assert.True(provider.Capabilities.SupportsThinkingLevel);
        await foreach (var chunk in provider.GenerateStreamingAsync(
            "model", "system", "user", new LlmGenerationOptions())) chunks.Add(chunk);

        Assert.Equal(["좋은 ", "생각"], chunks);
    }

    [Fact]
    public async Task SummaryChunksLongTranscriptsAndRunsFinalPass()
    {
        var calls = 0;
        var provider = new FakeProvider(_ => $"summary {++calls}");
        var cues = Enumerable.Range(0, 30).Select(index => new SubtitleCue { StartMicroseconds = index * 1_000_000L, EndMicroseconds = (index + 1) * 1_000_000L, Text = new string('x', 100) }).ToArray();
        var service = new LlmService(provider, "fake");
        var result = await service.SummarizeAsync(cues, SummaryKind.Short, "Korean", chunkCharacters: 1000);
        Assert.True(calls >= 4);
        Assert.StartsWith("summary", result);
    }

    [Fact]
    public async Task DetailedSummaryRetriesWhenFinalOutputIsOnlyAHeading()
    {
        var calls = 0;
        var provider = new FakeProvider(_ => ++calls switch
        {
            1 => "중간 요약 본문입니다.",
            2 => "### 일본의 크리스마스 치킨 문화 요약",
            _ => "### 일본의 크리스마스 치킨 문화 요약\n\n일본에서 크리스마스에 치킨을 먹는 문화의 배경과 현재의 소비 형태를 설명합니다."
        });
        var cues = new[] { new SubtitleCue { StartMicroseconds = 0, EndMicroseconds = 1_000_000, Text = "Japan eats chicken at Christmas." } };

        var result = await new LlmService(provider, "fake").SummarizeAsync(cues, SummaryKind.Detailed, "Korean");

        Assert.Contains("현재의 소비 형태", result, StringComparison.Ordinal);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(ThinkingLevel.Off, false, "none")]
    [InlineData(ThinkingLevel.Minimal, true, "minimal")]
    [InlineData(ThinkingLevel.Max, true, "max")]
    public async Task UnslothDesktopMapsThinkingSettings(ThinkingLevel level, bool enabled, string effort)
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"완료\"}}]}") };
        }));
        using var provider = new UnslothProvider(httpClient: http);

        await provider.GenerateAsync("local-model", "정확하게 답하세요", "日本語を韓国語に翻訳", new LlmGenerationOptions(level));

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        var root = document.RootElement;
        Assert.True(provider.Capabilities.SupportsThinkingLevel);
        Assert.Equal(enabled, root.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(enabled, root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(effort, root.GetProperty("reasoning_effort").GetString());
        Assert.Contains("日本語を韓国語に翻訳", body);
        Assert.DoesNotContain("\\u65e5", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ThinkingLevel.Default, null)]
    [InlineData(ThinkingLevel.Minimal, "minimal")]
    [InlineData(ThinkingLevel.XHigh, "xhigh")]
    [InlineData(ThinkingLevel.Max, "max")]
    public async Task OpenAiCompatibleProviderForwardsThinkingLevelWithoutClamping(ThinkingLevel level, string? effort)
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"done\"}}]}") };
        }));
        using var provider = new OllamaCloudProvider("test-key", http);

        await provider.GenerateAsync("model", "system", "user", new LlmGenerationOptions(level));

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        if (effort is null) Assert.False(document.RootElement.TryGetProperty("reasoning_effort", out _));
        else Assert.Equal(effort, document.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Theory]
    [InlineData(ThinkingLevel.Off, "disabled", null)]
    [InlineData(ThinkingLevel.Max, null, "max")]
    public async Task OpenCodeGoDeepSeekUsesThinkingTypeToDisableReasoning(ThinkingLevel level, string? thinkingType, string? effort)
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"done\"}}]}") };
        }));
        using var provider = new OpenCodeGoProvider("test-key", http);

        await provider.GenerateAsync("deepseek-chat", "system", "user", new LlmGenerationOptions(level));

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        var root = document.RootElement;
        if (thinkingType is null) Assert.False(root.TryGetProperty("thinking", out _));
        else Assert.Equal(thinkingType, root.GetProperty("thinking").GetProperty("type").GetString());
        if (effort is null) Assert.False(root.TryGetProperty("reasoning_effort", out _));
        else Assert.Equal(effort, root.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task OllamaDisablesThinkingWithNativeThinkFlag()
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"done\"}}]}") };
        }));
        using var provider = new OllamaProvider(httpClient: http);

        await provider.GenerateAsync("qwen3:8b", "system", "user", new LlmGenerationOptions(ThinkingLevel.Off));

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        Assert.False(document.RootElement.GetProperty("think").GetBoolean());
        Assert.False(document.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Theory]
    [InlineData("gemma-4-31b-it")]
    [InlineData("gemma4-31b-it")]
    public async Task UnslothDisablesGemmaThinkingForMinimal(string model)
    {
        string? body = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"완료\"}}]}") };
        }));
        using var provider = new UnslothProvider(httpClient: http);

        await provider.GenerateAsync(model, "system", "user", new LlmGenerationOptions(ThinkingLevel.Minimal));

        using var document = System.Text.Json.JsonDocument.Parse(body!);
        Assert.False(document.RootElement.GetProperty("enable_thinking").GetBoolean());
        Assert.False(document.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.Equal("minimal", document.RootElement.GetProperty("reasoning_effort").GetString());
    }

    private static System.Text.Json.JsonDocument ParseTranslationPayload(string prompt)
    {
        const string marker = "Payload:\n";
        var start = prompt.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Translation prompt did not contain a payload.");
        return System.Text.Json.JsonDocument.Parse(prompt[(start + marker.Length)..]);
    }

    private sealed class FakeProvider(Func<string, string> generate) : ILlmProvider
    {
        public string Id => "fake";
        public string DisplayName => "Fake";
        public LlmProviderCapabilities Capabilities => new(false, false, false, false, true, true);
        public Task<IReadOnlyList<LlmModel>> GetModelsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LlmModel>>([]);
        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, LlmGenerationOptions options, CancellationToken cancellationToken = default) => Task.FromResult(generate(userPrompt));
    }

    private sealed class VisionFakeProvider(string response) : ILlmProvider
    {
        public string Id => "vision-fake";
        public string DisplayName => "Vision Fake";
        public LlmProviderCapabilities Capabilities => new(false, false, false, false, true, true);
        public byte[]? ImageBytes { get; private set; }
        public string? UserPrompt { get; private set; }
        public Task<IReadOnlyList<LlmModel>> GetModelsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LlmModel>>([]);
        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, LlmGenerationOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GenerateWithImageAsync(string model, string systemPrompt, string userPrompt, ReadOnlyMemory<byte> imageBytes, string imageMediaType, LlmGenerationOptions options, CancellationToken cancellationToken = default)
        {
            ImageBytes = imageBytes.ToArray();
            UserPrompt = userPrompt;
            return Task.FromResult(response);
        }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request);
    }
}
