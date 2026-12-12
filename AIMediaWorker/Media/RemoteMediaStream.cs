using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace AIMediaWorker.Media;

/// <summary>Expose one fixed, authenticated object to FFmpeg through a short-lived loopback URL.</summary>
internal sealed class RemoteMediaStream : IAsyncDisposable
{
    private readonly HttpClient _client;
    private readonly string _source;
    private readonly string _path = $"/{Guid.NewGuid():N}";
    private readonly long _size;
    private readonly TimeSpan _idle;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _workers;

    internal string Input { get; }

    private RemoteMediaStream(HttpClient client, string source, long size, TimeSpan idle)
    {
        _client = client;
        _source = source;
        _size = size;
        _idle = idle;
        _listener.Start(8);
        Input = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_path}";
        _workers = [ListenAsync(), ListenAsync(), ListenAsync(), ListenAsync()];
    }

    internal static async Task<RemoteMediaStream?> TryOpenAsync(string source, IReadOnlyDictionary<string, string> headers,
        string? proxy, int timeoutSeconds, CancellationToken token, HttpClientHandler? handler = null)
    {
        var client = RemoteMediaDownloadService.CreateClient(headers, proxy, handler);
        var idle = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 300));
        try
        {
            using var probe = new HttpRequestMessage(HttpMethod.Get, source);
            probe.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await RemoteMediaDownloadService.SendAsync(client, probe, idle, token).ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.BadRequest))
                response.EnsureSuccessStatusCode();
            if (response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
                return new RemoteMediaStream(client, source, range.Length.Value, idle);
            client.Dispose();
            return null;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task ListenAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var peer = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                await ServeAsync(peer.GetStream(), token).ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            // FFmpeg closes a connection whenever it seeks to a new offset.
            catch (Exception e) when (e is IOException or SocketException or HttpRequestException or
                OperationCanceledException or TimeoutException) { }
        }
    }

    private async Task ServeAsync(NetworkStream stream, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var bytes = new byte[8192];
        var used = 0;
        while (used < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(used), timeout.Token).ConfigureAwait(false);
            if (read == 0) return;
            used += read;
            if (bytes.AsSpan(0, used).EndsWith("\r\n\r\n"u8)) break;
        }
        if (used == bytes.Length) return;
        var lines = Encoding.ASCII.GetString(bytes, 0, used).Split("\r\n");
        if (lines[0] != $"GET {_path} HTTP/1.1" && lines[0] != $"GET {_path} HTTP/1.0") return;
        RangeItemHeaderValue? part = null;
        foreach (var line in lines)
        {
            if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
            if (part is not null || !RangeHeaderValue.TryParse(line[6..].Trim(), out var range) ||
                range.Unit != "bytes" || range.Ranges.Count != 1) return;
            part = range.Ranges.Single();
        }
        var first = part?.From ?? 0;
        var last = Math.Min(part?.To ?? _size - 1, _size - 1);
        if (part is { From: null } || first > last) return;
        using var request = new HttpRequestMessage(HttpMethod.Get, _source);
        request.Headers.Range = new RangeHeaderValue(first, last);
        using var response = await RemoteMediaDownloadService.SendAsync(_client, request, _idle, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentRange is not { Unit: "bytes" } actual ||
            actual.From != first || actual.To != last || actual.Length != _size) return;
        var status = part is null ? "200 OK" : $"206 Partial Content\r\nContent-Range: bytes {first}-{last}/{_size}";
        var head = $"HTTP/1.1 {status}\r\nAccept-Ranges: bytes\r\nContent-Length: {last - first + 1}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await RemoteMediaDownloadService.CopyAsync(body, stream, _idle, token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await Task.WhenAll(_workers).ConfigureAwait(false); }
        finally
        {
            _client.Dispose();
            _stop.Dispose();
        }
    }
}
