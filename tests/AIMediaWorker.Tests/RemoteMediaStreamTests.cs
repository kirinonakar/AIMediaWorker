using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AIMediaWorker.Asr;
using AIMediaWorker.Media;

namespace AIMediaWorker.Tests;

public sealed class RemoteMediaStreamTests
{
    private sealed class RangeServer(byte[] bytes, bool supported = true) : HttpClientHandler
    {
        public readonly ConcurrentQueue<(long From, long To)> Ranges = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://media.invalid/movie.wav", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer private", request.Headers.Authorization?.ToString());
            if (!supported) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            var range = Assert.Single(request.Headers.Range!.Ranges);
            var start = checked((int)range.From!.Value);
            var end = checked((int)range.To!.Value);
            Ranges.Enqueue((start, end));
            var content = new ByteArrayContent(bytes, start, end - start + 1);
            content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
        }
    }

    private static Task<RemoteMediaStream?> OpenAsync(RangeServer server) =>
        RemoteMediaStream.TryOpenAsync("https://media.invalid/movie.wav",
            new Dictionary<string, string> { ["Authorization"] = "Bearer private" }, null, 10, default, server);

    [Fact]
    public async Task OnlyRequestedRangeIsReadAndCallerCannotOverrideAuthorization()
    {
        var server = new RangeServer("abcdefghijklmnopqrstuvwxyz"u8.ToArray());
        await using var media = await OpenAsync(server);
        Assert.NotNull(media);
        Assert.DoesNotContain("private", media.Input);
        Assert.DoesNotContain("media.invalid", media.Input);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, media.Input);
        request.Headers.Range = new RangeHeaderValue(8, 11);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "ignored");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("ijkl", await response.Content.ReadAsStringAsync());
        Assert.Equal([(0L, 0L), (8L, 11L)], server.Ranges.ToArray());
    }

    [Fact]
    public async Task IgnoredProbeSignalsFileFallback()
    {
        await using var media = await OpenAsync(new RangeServer([1, 2], supported: false));
        Assert.Null(media);
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    [Fact]
    public async Task BodyIdleTimeoutIsDistinctFromUserCancellation()
    {
        using var input = new StalledStream();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            RemoteMediaDownloadService.CopyAsync(input, Stream.Null, TimeSpan.FromMilliseconds(40), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RemoteMediaDownloadService.CopyAsync(input, Stream.Null, TimeSpan.FromSeconds(1), new CancellationToken(true)));
    }

    [Fact]
    public async Task FfmpegCanSeekThroughAuthenticatedStream()
    {
        if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")))) return;

        // Two minutes of PCM inside a standard WAV. The last second contains the signal.
        const int dataLength = 120 * 32000;
        var bytes = new byte[44 + dataLength];
        using (var writer = new BinaryWriter(new MemoryStream(bytes), Encoding.ASCII))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + dataLength);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(16000);
            writer.Write(32000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(dataLength);
        }
        for (var i = bytes.Length - 32000; i < bytes.Length; i += 2) bytes[i + 1] = 64;
        var server = new RangeServer(bytes);
        await using var media = await OpenAsync(server);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var samples = new List<float>();
        await foreach (var chunk in AsrAudioDecoder.DecodeAsync("ffmpeg", media!.Input, 119_000_000, 16000, null, timeout.Token))
            samples.AddRange(chunk);
        Assert.Equal(16000, samples.Count);
        Assert.Equal(0.5f, samples[0]);
        Assert.Contains(server.Ranges, r => r.From > 3_000_000);
    }
}
