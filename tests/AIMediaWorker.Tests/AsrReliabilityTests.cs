using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using AIMediaWorker.Asr;
using AIMediaWorker.Llm;
using AIMediaWorker.Playback;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Tests;

public sealed class AsrReliabilityTests
{
    [Fact]
    public async Task ClosedWebSocketCannotAcknowledgeAudio()
    {
        await using var client = new GeminiLiveTranslateClient();
        await Assert.ThrowsAsync<WebSocketException>(() => client.SendAudioAsync(new byte[2]));
        await Assert.ThrowsAsync<WebSocketException>(() => client.SendAudioStreamEndAsync());
    }

    private sealed class Session(int index, List<(int Index, byte[] Audio)> sent) : IGeminiPlaybackSession
    {
        public bool IsOpen { get; private set; } = true;
        public event EventHandler<GeminiLiveTranscription>? InputTranscriptionReceived;
        public event EventHandler<GeminiLiveTranscription>? OutputTranscriptionReceived;
        public event EventHandler<GeminiLiveVoiceActivity>? VoiceActivityReceived { add { } remove { } }
        public event EventHandler? TurnCompleted { add { } remove { } }
        public event EventHandler<Exception>? Failed { add { } remove { } }
        public event EventHandler<string?>? Disconnected { add { } remove { } }
        public Task ConnectAsync(string key, string model, string target, string? source, CancellationToken token) =>
            Task.CompletedTask;

        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken token)
        {
            sent.Add((index, pcm.ToArray()));
            if (sent.Count == 1) return Task.CompletedTask;
            if (index == 1)
            {
                InputTranscriptionReceived?.Invoke(this, new("One", false, 0, 100_000));
                OutputTranscriptionReceived?.Invoke(this, new("하나.", false));
            }
            if (index == 2)
            {
                IsOpen = false;
                return Task.CompletedTask;
            }
            throw new IOException("dropped");
        }

        public Task SendAudioStreamEndAsync(CancellationToken token) => throw new IOException("flush");
        public Task DisconnectAsync(CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ReconnectReplaysOnlyUncommittedPcmAndStopsAfterFiveRetries()
    {
        static async IAsyncEnumerable<float[]> Audio()
        {
            await Task.Yield();
            yield return Enumerable.Repeat(0.25f, 1600).Concat(Enumerable.Repeat(0.5f, 1600)).ToArray();
        }
        var sessions = 0;
        var sent = new List<(int Index, byte[] Audio)>();
        var controller = new GeminiLivePlaybackCaptionController(() => new Session(++sessions, sent),
            (_, _) => Audio(), (_, _) => Task.CompletedTask);
        var options = new GeminiLivePlaybackOptions("", "", null, 0, "", "", "ko", "en", () => 0,
            () => PlaybackState.Playing);
        var cues = new List<SubtitleCue>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var update in controller.RunAsync(options, timeout.Token))
                if (update.IsFinal) cues.Add(update.Cue);
        });
        Assert.Equal(6, sessions);
        Assert.Equal(100_000, Assert.Single(cues).EndMicroseconds);
        Assert.Equal(7, sent.Count);
        Assert.NotEqual(sent[0].Audio, sent[1].Audio);
        Assert.All(sent.Skip(2), item => Assert.Equal(sent[1].Audio, item.Audio));
        Assert.False(controller.ReachedEnd);
    }

    [Fact]
    public void PlaybackLeadTracksMeasuredFirstOutputAndRejectsStaleOffsets()
    {
        var timing = new GeminiPlaybackTiming();
        timing.Reset(600_000);
        timing.Sent(100_000, 0);
        timing.Output(100_000, Stopwatch.Frequency * 2);
        Assert.InRange(timing.Lead, 987_499, 987_501);
        var previous = timing.Lead;
        timing.Output(100_000, Stopwatch.Frequency * 5);
        timing.NewSession();
        timing.Output(100_000, Stopwatch.Frequency * 3);
        Assert.Equal(previous, timing.Lead);
        for (var i = 1; i <= 100; i++)
        {
            timing.Sent(i * 100_000, 0);
            timing.Output(i * 100_000, Stopwatch.Frequency * 7);
        }
        Assert.InRange(timing.Lead, 2_999_990, 3_000_000);
    }

    [Fact]
    public void VadChoosesGapAndKeepsContinuousAudioForEnergyFallback()
    {
        Assert.Equal(70_000, AsrWorkerClient.FindSpeechGap([(0, 68000), (72000, 80000)], 80000));
        Assert.Null(AsrWorkerClient.FindSpeechGap([(0, 80000)], 80000));
    }

    [Fact]
    public void ContextIsBoundedAndResetsAtSceneBreakAndRewind()
    {
        var state = new HyMtSubtitleContext();
        string? Advance(int time) => state.Advance(new SubtitleCue
        {
            StartMicroseconds = time * 1_000_000, EndMicroseconds = (time + 1) * 1_000_000, Text = $"line{time}"
        });
        Assert.Null(Advance(0));
        Advance(1);
        Advance(2);
        Advance(3);
        Assert.Equal("line1\nline2\nline3", Advance(4));
        Assert.Null(Advance(25));
        Assert.Null(Advance(2));
    }

    [Fact]
    public async Task SharedModelSerializesOwnersAndSurvivesOneOwnerClosing()
    {
        var opened = 0;
        var closed = 0;
        NativeModelLease Open() => NativeModelLease.Acquire("test", "fake.gguf", () => ++opened, _ => closed++);
        using var first = Open();
        using var second = Open();
        using var release = new ManualResetEventSlim();
        var running = first.RunAsync(_ => release.Wait(TimeSpan.FromSeconds(3)), default);
        using var cancel = new CancellationTokenSource();
        var queued = second.RunAsync(_ => 42, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        release.Set();
        Assert.True(await running);
        first.Dispose();
        Assert.Equal(0, closed);
        Assert.Equal(1, await second.RunAsync(handle => (int)handle, default));
        second.Dispose();
        Assert.Equal(1, opened);
        Assert.Equal(1, closed);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(send(request));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallerResumesPartialOrRestartsWhenRangeIgnored(bool supported)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "test.bin");
            byte[] bytes = [1, 2, 3, 4];
            var file = new VerifiedDownload("https://example.invalid/test", bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)));
            var calls = 0;
            using var http = new HttpClient(new Handler(request =>
            {
                if (++calls == 1)
                {
                    var shortBody = new ByteArrayContent(bytes[..2]);
                    shortBody.Headers.ContentLength = 4;
                    return new(HttpStatusCode.OK) { Content = shortBody };
                }
                Assert.Equal("bytes=2-", request.Headers.Range?.ToString());
                if (!supported) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                var body = new ByteArrayContent(bytes[2..]);
                body.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, 4);
                return new(HttpStatusCode.PartialContent) { Content = body };
            }));
            Task Download() => file.FetchAsync(http, path, "test", "test", 0, 1, null, default);
            await Assert.ThrowsAsync<EndOfStreamException>(Download);
            Assert.False(File.Exists(path));
            await Download();
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDigestOrGgufValidationLeavesOriginalIntact(bool wrongDigest)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "model.gguf");
            File.WriteAllText(path, "original");
            var bytes = "html error page"u8.ToArray();
            var file = new VerifiedDownload("https://example.invalid/test", bytes.Length,
                wrongDigest ? new string('a', 64) : Convert.ToHexString(SHA256.HashData(bytes)), "qwen3asr");
            using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
            await Assert.ThrowsAsync<InvalidDataException>(() => file.FetchAsync(http, path, "test", "test", 0, 1, null, default));
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task MismatchedRangeCannotAppendToPartialOrReplaceDestination()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "model");
            var file = new VerifiedDownload("https://example.invalid/model", 4, new string('a', 64));
            var partial = path + "." + file.Sha256[..16] + ".download";
            File.WriteAllText(path, "original");
            File.WriteAllBytes(partial, [1, 2]);
            using var http = new HttpClient(new Handler(_ =>
            {
                var body = new ByteArrayContent([3, 4]);
                body.Headers.ContentRange = new ContentRangeHeaderValue(0, 1, 4);
                return new(HttpStatusCode.PartialContent) { Content = body };
            }));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                file.FetchAsync(http, path, "test", "test", 0, 1, null, default));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(partial));
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ReplayIsBoundedAndPreservesFailedTailOnRepeatedDisconnect()
    {
        var history = Enumerable.Repeat((byte)1, 4 * 32_000).ToList();
        var pending = new List<byte> { 3, 4 };
        var position = GeminiLivePlaybackCaptionController.RestoreUnfinalizedAudio(history, pending, 4_000_000, 0);
        Assert.Equal(1_000_000, position);
        Assert.Equal(96_002, pending.Count);
        Assert.Equal(position, GeminiLivePlaybackCaptionController.RestoreUnfinalizedAudio(history, pending, position, 0));
        Assert.Equal(96_002, pending.Count);
        Assert.Equal(new byte[] { 3, 4 }, pending.TakeLast(2));
    }

    [Fact]
    public void RuntimeSwapRollsBackAndRefusesDamagedPendingRuntime()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var runtime = root.CreateSubdirectory("crispasr").FullName;
            var dll = Path.Combine(runtime, "crispasr.dll");
            File.WriteAllText(dll, "original");
            Assert.ThrowsAny<IOException>(() => AsrInstallationService.ReplaceDirectory(Path.Combine(root.FullName, "absent"), runtime));
            var staged = root.CreateSubdirectory("crispasr-staging");
            File.WriteAllText(Path.Combine(staged.FullName, "crispasr.dll"), "bad");
            Assert.False(AsrInstallationService.TryApplyPendingCrispAsr(root.FullName));
            Assert.False(AsrInstallationService.HasPendingCrispAsr(root.FullName));
            Assert.Equal("original", File.ReadAllText(dll));
        }
        finally { root.Delete(true); }
    }
}
