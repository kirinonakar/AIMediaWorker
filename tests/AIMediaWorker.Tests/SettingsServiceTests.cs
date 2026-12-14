using System.Text.Json;
using AIMediaWorker.Settings;

namespace AIMediaWorker.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public async Task CaptionsAndVoiceInputDefaultToGeminiAndKeepSavedChoices()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var service = new SettingsService(Path.Combine(root.FullName, "settings.json"));
            var settings = await service.LoadAsync();
            Assert.Equal(LiveTranslateMode.GeminiTranscribeHyMt, settings.Llm.CaptionEngine);
            Assert.Equal(LiveTranslateMode.CrispAsrLiveTranslate, settings.Llm.MediaEngine);
            Assert.Equal(VoiceInputMode.GeminiLive, settings.Llm.VoiceInput);

            settings.Llm.VoiceInput = VoiceInputMode.LocalAsr;
            settings.Llm.CaptionEngine = LiveTranslateMode.CrispAsrLiveTranslate;
            await service.SaveAsync(settings);
            var saved = await service.LoadAsync();
            Assert.Equal(LiveTranslateMode.CrispAsrLiveTranslate, saved.Llm.CaptionEngine);
            Assert.Equal(VoiceInputMode.LocalAsr, saved.Llm.VoiceInput);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ConcurrentSavesAndStaleOptionsKeepLatestMenuState()
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "settings.json");
        try
        {
            var stale = new AppSettings();
            var current = new AppSettings();
            var saves = new List<Task>();
            for (var i = 0; i < 20; i++)
            {
                current.Window.IsRightPanelVisible = current.Window.IsBottomPanelVisible =
                    current.Window.IsStatusPanelVisible = current.Playback.ShowSubtitles = i % 2 == 0;
                current.Asr.GenerateSubtitles = current.Llm.TranslateSubtitles = i % 2 != 0;
                saves.Add(new SettingsService(path).SaveAsync(current));
            }
            stale.Asr.Language = "ja";
            saves.Add(new SettingsService(path).SaveOptionsAsync(stale));
            await Task.WhenAll(saves);
            var saved = await new SettingsService(path).LoadAsync();
            Assert.False(saved.Window.IsRightPanelVisible);
            Assert.False(saved.Window.IsBottomPanelVisible);
            Assert.False(saved.Window.IsStatusPanelVisible);
            Assert.False(saved.Playback.ShowSubtitles);
            Assert.True(saved.Asr.GenerateSubtitles);
            Assert.True(saved.Llm.TranslateSubtitles);
            Assert.Equal("ja", saved.Asr.Language);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task LoadKeepsCrispAsrRuntimeDirectoryInSyncWithWorkerFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIMediaWorker.Tests", Guid.NewGuid().ToString("N"));
        var worker = Path.Combine(root, "custom-asr");
        var path = Path.Combine(root, "settings.json");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(path, $"{{\"SchemaVersion\":7,\"Asr\":{{\"WorkerDirectory\":{JsonSerializer.Serialize(worker)}}}}}");
        try
        {
            var settings = await new SettingsService(path).LoadAsync();
            Assert.Equal(worker, settings.Asr.WorkerDirectory);
            Assert.Equal(Path.Combine(worker, "crispasr"), settings.Asr.CrispAsrRuntimeDirectory);
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(root, true);
        }
    }

}
